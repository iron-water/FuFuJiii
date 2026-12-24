import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/ai_policy/ai_policy_models.dart';
import 'package:mindful/features/ai_policy/ai_policy_transport.dart';

class FakeHeaders implements HttpHeaders {
  final values = <String, Object>{};
  @override
  void set(String name, Object value, {bool preserveHeaderCase = false}) {
    values[name] = value;
  }

  @override
  set contentType(ContentType? value) {
    if (value != null) values['content-type'] = value.toString();
  }

  @override
  dynamic noSuchMethod(Invocation invocation) => super.noSuchMethod(invocation);
}

class FakeResponse extends Stream<List<int>> implements HttpClientResponse {
  FakeResponse(this.statusCode, this.chunks, {this.contentLength = -1});
  @override
  final int statusCode;
  @override
  final int contentLength;
  final List<List<int>> chunks;
  @override
  StreamSubscription<List<int>> listen(void Function(List<int>)? onData,
          {Function? onError, void Function()? onDone, bool? cancelOnError}) =>
      Stream.fromIterable(chunks).listen(onData,
          onError: onError, onDone: onDone, cancelOnError: cancelOnError);
  @override
  dynamic noSuchMethod(Invocation invocation) => super.noSuchMethod(invocation);
}

class FakeRequest implements HttpClientRequest {
  FakeRequest(this.response);
  final FakeResponse response;
  Completer<HttpClientResponse>? gate;
  @override
  bool followRedirects = true;
  @override
  final FakeHeaders headers = FakeHeaders();
  final bytes = <int>[];
  @override
  void add(List<int> data) => bytes.addAll(data);
  @override
  Future<HttpClientResponse> close() async =>
      gate == null ? response : await gate!.future;
  @override
  dynamic noSuchMethod(Invocation invocation) => super.noSuchMethod(invocation);
}

class FakeClient implements HttpClient {
  FakeClient(this.request);
  final FakeRequest request;
  int posts = 0;
  bool closed = false;
  Uri? url;
  @override
  Duration? connectionTimeout;
  @override
  Future<HttpClientRequest> postUrl(Uri url) async {
    posts++;
    this.url = url;
    return request;
  }

  @override
  void close({bool force = false}) {
    closed = true;
  }

  @override
  dynamic noSuchMethod(Invocation invocation) => super.noSuchMethod(invocation);
}

void main() {
  const secret = 'transport-secret';
  const config = AiPolicyConfig(
      fullEndpointUrl: 'https://example.invalid/full/path', model: 'fake');
  Future<String> run(FakeClient client,
          {Duration timeout = const Duration(seconds: 30),
          AiPolicyCancellation? cancellation}) =>
      HttpAiPolicyTransport(clientFactory: () => client, timeout: timeout)
          .generate(
              config: config,
              apiKey: secret,
              body: {'model': 'fake'},
              cancellation: cancellation ?? AiPolicyCancellation());
  Matcher errorCode(String code) => isA<AiPolicyException>()
      .having((error) => error.code, 'code', code)
      .having(
          (error) => error.toString(), 'safe message', isNot(contains(secret)));

  test('posts exact URL and bearer JSON; disables redirects and closes client',
      () async {
    final content = '{"schemaVersion":1}';
    final response = utf8.encode(jsonEncode({
      'choices': [
        {
          'message': {'content': content}
        }
      ]
    }));
    final client = FakeClient(FakeRequest(FakeResponse(200, [response])));
    expect(await run(client), content);
    expect(client.url.toString(), config.fullEndpointUrl);
    expect(client.posts, 1);
    expect(client.request.followRedirects, false);
    expect(client.request.headers.values[HttpHeaders.authorizationHeader],
        'Bearer $secret');
    expect(jsonDecode(utf8.decode(client.request.bytes)), {'model': 'fake'});
    expect(client.closed, true);
  });
  test('redirect rejected without followup; non2xx server body never exposed',
      () async {
    for (final code in [301, 302, 307, 308, 401, 500]) {
      final client =
          FakeClient(FakeRequest(FakeResponse(code, [utf8.encode(secret)])));
      await expectLater(run(client),
          throwsA(errorCode(code < 400 ? 'redirect_refused' : 'http_error')));
      expect(client.posts, 1);
      expect(client.request.followRedirects, false);
      expect(client.closed, true);
    }
  });
  test('reject declared and streamed responses larger than 256KiB', () async {
    for (final response in [
      FakeResponse(200, [],
          contentLength: HttpAiPolicyTransport.maxResponseBytes + 1),
      FakeResponse(
          200, [List.filled(128 * 1024, 32), List.filled(128 * 1024 + 1, 32)]),
    ]) {
      final client = FakeClient(FakeRequest(response));
      await expectLater(run(client), throwsA(errorCode('response_too_large')));
      expect(client.closed, true);
    }
  });
  test('timeout closes client and never exposes transport exception', () async {
    final request = FakeRequest(FakeResponse(200, []))
      ..gate = Completer<HttpClientResponse>();
    final client = FakeClient(request);
    await expectLater(run(client, timeout: const Duration(milliseconds: 5)),
        throwsA(errorCode('timeout')));
    expect(client.closed, true);
    request.gate!.completeError(StateError(secret));
    await Future<void>.delayed(Duration.zero);
  });
  test('cancellation closes active client and pre-cancel never opens socket',
      () async {
    final token = AiPolicyCancellation();
    final request = FakeRequest(FakeResponse(200, []))
      ..gate = Completer<HttpClientResponse>();
    final client = FakeClient(request);
    final future = run(client, cancellation: token);
    await Future<void>.delayed(Duration.zero);
    token.cancel();
    expect(client.closed, true);
    request.gate!.completeError(StateError(secret));
    await expectLater(future, throwsA(errorCode('cancelled')));
    final other = FakeClient(FakeRequest(FakeResponse(200, [])));
    await expectLater(
        run(other, cancellation: token), throwsA(errorCode('cancelled')));
    expect(other.posts, 0);
  });
  test('malformed envelope, wrong content type and truncated response are safe',
      () async {
    for (final raw in [
      secret,
      '[]',
      '{}',
      '{"choices":[]}',
      '{"choices":[{"message":{"content":[]}}]}',
      '{"choices":[{"message":{"content":"{}"},"finish_reason":"length"}]}'
    ]) {
      final client =
          FakeClient(FakeRequest(FakeResponse(200, [utf8.encode(raw)])));
      await expectLater(
          run(client),
          throwsA(isA<AiPolicyException>().having((error) => error.message,
              'safe message', isNot(contains(secret)))));
    }
  });
}
