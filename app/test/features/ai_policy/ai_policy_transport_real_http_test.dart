import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/ai_policy/ai_policy_models.dart';
import 'package:mindful/features/ai_policy/ai_policy_transport.dart';

/// R8-TRANSPORT: real dart:io HttpClient over a local loopback HttpServer.
/// The existing ai_policy_transport_test.dart exercises a FakeClient and never
/// proves actual wire framing; these tests bind 127.0.0.1 and let the real
/// HttpClient speak HTTP, while the product still only accepts `https` config.
///
/// The clientFactory remaps `https://127.0.0.1:port` -> `http://127.0.0.1:port`
/// for the wire only. The wire here is plain HTTP: TLS handshake and
/// certificate validation are NOT exercised by these tests. The product-level
/// `validatedEndpoint()` HTTPS gate still runs (config stays `https://...`);
/// only the socket scheme is downgraded inside this file's client wrapper.

/// Wraps a real [HttpClient] so `postUrl` can retarget the local HTTP server
/// while every other behaviour (auth header, redirects flag, timeout) is the
/// real implementation. Records [close] calls so tests can assert the
/// product invoked `close(force: true)`.
class _LoopbackClient implements HttpClient {
  _LoopbackClient(this._delegate, this._port);
  final HttpClient _delegate;
  final int _port;
  final List<bool> closeForceCalls = [];

  @override
  Duration? get connectionTimeout => _delegate.connectionTimeout;
  @override
  set connectionTimeout(Duration? value) =>
      _delegate.connectionTimeout = value;

  @override
  Future<HttpClientRequest> postUrl(Uri url) => _delegate.postUrl(
        url.replace(scheme: 'http', host: '127.0.0.1', port: _port),
      );

  @override
  void close({bool force = false}) {
    closeForceCalls.add(force);
    _delegate.close(force: force);
  }

  @override
  dynamic noSuchMethod(Invocation invocation) => super.noSuchMethod(invocation);
}

class _RecordedRequest {
  String method = '';
  Uri uri = Uri();
  HttpHeaders headers = _NoHeaders();
  List<int> body = [];
}

class _NoHeaders implements HttpHeaders {
  @override
  dynamic noSuchMethod(Invocation invocation) => super.noSuchMethod(invocation);
}

void main() {
  const secret = 'r8-transport-secret';
  late HttpServer server;
  final hits = <_RecordedRequest>[];
  final createdClients = <_LoopbackClient>[];

  /// Handler supplied per test. Returns immediately via closure.
  Future<void> Function(HttpRequest)? handler;
  /// Completes when the server has accepted a request and finished reading
  /// its body — i.e. the client's POST is on the wire, not just scheduled.
  late Completer<void> requestReceived;

  setUp(() async {
    hits.clear();
    createdClients.clear();
    requestReceived = Completer<void>();
    server = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
    server.listen((request) async {
      final rec = _RecordedRequest()
        ..method = request.method
        ..uri = request.uri
        ..headers = request.headers;
      await for (final chunk in request) {
        rec.body.addAll(chunk);
      }
      hits.add(rec);
      if (!requestReceived.isCompleted) requestReceived.complete();
      if (handler != null) await handler!(request);
      await request.response.close();
    });
  });

  tearDown(() async {
    await server.close(force: true);
  });

  AiPolicyConfig config() => AiPolicyConfig(
        fullEndpointUrl: 'https://127.0.0.1:${server.port}/v1/chat/completions?x=1',
        model: 'fake-model',
      );

  HttpAiPolicyTransport transport({
    Duration timeout = const Duration(seconds: 30),
  }) =>
      HttpAiPolicyTransport(
        clientFactory: () {
          final c = _LoopbackClient(HttpClient(), server.port);
          createdClients.add(c);
          return c;
        },
        timeout: timeout,
      );

  Future<String> run(
          {Duration timeout = const Duration(seconds: 30),
          AiPolicyCancellation? cancellation,
          Map<String, Object>? body}) =>
      transport(timeout: timeout).generate(
        config: config(),
        apiKey: secret,
        body: body ?? {'model': 'fake-model', 'n': 1},
        cancellation: cancellation ?? AiPolicyCancellation(),
      );

  Matcher errorCode(String code) => isA<AiPolicyException>()
      .having((e) => e.code, 'code', code)
      .having((e) => e.toString(), 'safe message', isNot(contains(secret)));

  test('real POST sends exact path/query, JSON body and Bearer over the wire',
      () async {
    const content = '{"schemaVersion":1,"summary":"ok","rules":[]}';
    handler = (request) async {
      request.response
        ..statusCode = 200
        ..headers.contentType = ContentType.json
        ..write(jsonEncode({
          'choices': [
            {
              'message': {'content': content}
            }
          ]
        }));
    };
    final result = await run();
    expect(result, content);

    expect(hits, hasLength(1));
    final hit = hits.single;
    expect(hit.method, 'POST');
    expect(hit.uri.path, '/v1/chat/completions');
    expect(hit.uri.query, 'x=1');
    expect(
        hit.headers.value(HttpHeaders.authorizationHeader), 'Bearer $secret');
    expect(hit.headers.contentType?.mimeType, 'application/json');
    expect(jsonDecode(utf8.decode(hit.body)), {'model': 'fake-model', 'n': 1});
  });

  test('302 is not followed and the redirect target never receives a request',
      () async {
    var redirectTargetHits = 0;
    handler = (request) async {
      if (request.uri.path == '/redirected') {
        redirectTargetHits++;
      }
      request.response
        ..statusCode = 302
        ..headers.set('location', '/redirected');
    };
    await expectLater(run(), throwsA(errorCode('redirect_refused')));
    expect(hits, hasLength(1));
    expect(redirectTargetHits, 0);
  });

  test('401 error body and secret are never exposed in the exception',
      () async {
    handler = (request) async {
      request.response
        ..statusCode = 401
        ..write('server detail: key=$secret trace=abc');
    };
    await expectLater(
        run(),
        throwsA(isA<AiPolicyException>()
            .having((e) => e.code, 'code', 'http_error')
            .having((e) => e.toString(), 'safe message',
                allOf(
                  isNot(contains(secret)),
                  isNot(contains('server detail')),
                  isNot(contains('trace=abc')),
                ))));
    expect(hits, hasLength(1));
  });

  test('chunked 200 response exceeding 256KiB is rejected mid-stream',
      () async {
    handler = (request) async {
      request.response
        ..statusCode = 200
        ..headers.chunkedTransferEncoding = true
        ..headers.contentLength = -1;
      // Write more than maxResponseBytes across many chunks.
      final chunk = List<int>.filled(64 * 1024, 65);
      for (var i = 0; i < 6; i++) {
        request.response.add(chunk);
        await request.response.flush();
      }
    };
    await expectLater(run(), throwsA(errorCode('response_too_large')));
  });

  test('in-flight cancellation closes the connection and returns cancelled',
      () async {
    final release = Completer<void>();
    handler = (request) async {
      // Hold the response open until the test releases it in finally.
      await release.future;
    };
    final token = AiPolicyCancellation();
    final future = run(cancellation: token);
    try {
      // Handshake: wait until the server has actually received the full
      // request, not a fixed wall-clock delay.
      await requestReceived.future
          .timeout(const Duration(seconds: 5));
      expect(hits, hasLength(1));
      token.cancel();
      await expectLater(future, throwsA(errorCode('cancelled')));
      // Product must have force-closed the client on cancel.
      expect(createdClients.single.closeForceCalls, contains(true));
    } finally {
      release.complete();
    }
  });

  test('timeout while the server stalls yields timeout and closes client',
      () async {
    final release = Completer<void>();
    handler = (request) async {
      // Hold until the test releases; no fixed-duration timer.
      await release.future;
    };
    try {
      await expectLater(
        run(timeout: const Duration(milliseconds: 300)),
        throwsA(errorCode('timeout')),
      );
      // Product must have force-closed the client after the timeout.
      expect(createdClients.single.closeForceCalls, contains(true));
    } finally {
      release.complete();
    }
  });
}
