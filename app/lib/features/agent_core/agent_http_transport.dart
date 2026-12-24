import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:mindful/features/ai_policy/ai_policy_models.dart';

import 'agent_conversation.dart';

/// OpenAI-compatible transport for the single local Agent.
///
/// Supports both a plain JSON response and server-sent events. The key is
/// supplied per request and never stored here. Redirects are refused so the
/// Authorization header cannot be forwarded elsewhere. [cancel] aborts the
/// active request instead of letting it run to the timeout.
class HttpAgentModelTransport implements AgentStreamingTransport {
  HttpAgentModelTransport({
    required this.config,
    required this.apiKey,
    HttpClient Function()? clientFactory,
    this.timeout = const Duration(seconds: 120),
  })  : _clientFactory = clientFactory ?? HttpClient.new,
        assert(apiKey.trim().isNotEmpty);

  static const maxRequestBytes = 512 * 1024;
  static const maxResponseBytes = 1024 * 1024;

  final AiPolicyConfig config;
  final String apiKey;
  final Duration timeout;
  final HttpClient Function() _clientFactory;

  HttpClient? _activeClient;
  bool _cancelled = false;

  @override
  Future<Object?> complete(Map<String, Object?> request) =>
      _perform(request, stream: false, onDelta: null);

  @override
  Future<Object?> completeStreaming(
    Map<String, Object?> request, {
    void Function(String delta)? onDelta,
  }) =>
      _perform(request, stream: true, onDelta: onDelta);

  @override
  void cancel() {
    _cancelled = true;
    _activeClient?.close(force: true);
  }

  Future<Object?> _perform(
    Map<String, Object?> request, {
    required bool stream,
    required void Function(String delta)? onDelta,
  }) async {
    _validateKey(apiKey);
    final endpoint = config.validatedEndpoint();
    final encoded = utf8.encode(jsonEncode(request));
    if (encoded.length > maxRequestBytes) {
      throw const AgentConversationException(
          'request_too_large', 'Agent 请求超过大小限制。');
    }

    _cancelled = false;
    HttpClient? client;
    try {
      final active = _clientFactory();
      client = active;
      _activeClient = active;
      active.connectionTimeout = timeout;
      return await (() async {
        final outbound = await active.postUrl(endpoint);
        outbound.followRedirects = false;
        outbound.headers.set(HttpHeaders.authorizationHeader, 'Bearer $apiKey');
        outbound.headers.contentType = ContentType.json;
        outbound.add(encoded);
        final response = await outbound.close();
        if (response.statusCode >= 300 && response.statusCode < 400) {
          throw const AgentConversationException(
              'redirect_refused', 'Agent 端点返回重定向，已拒绝转发密钥。');
        }
        if (response.statusCode < 200 || response.statusCode >= 300) {
          throw const AgentConversationException(
              'http_error', 'Agent 端点拒绝了请求。');
        }
        if (response.contentLength > maxResponseBytes) {
          throw const AgentConversationException(
              'response_too_large', 'Agent 响应超过大小限制。');
        }

        final isEventStream =
            response.headers.contentType?.mimeType == 'text/event-stream';
        if (stream && isEventStream) {
          return await _readEventStream(response, onDelta);
        }

        final bytes = await _readBounded(response);
        final decoded = jsonDecode(utf8.decode(bytes));
        if (decoded is! Map) {
          throw const AgentConversationException(
              'invalid_response', 'Agent 响应不是 JSON 对象。');
        }
        // Providers may ignore `stream:true` and return one JSON body. Emit
        // its text once so the UI still shows a reply.
        if (stream && onDelta != null) {
          final text = _contentOf(decoded);
          if (text.isNotEmpty) onDelta(text);
        }
        return decoded;
      })()
          .timeout(timeout);
    } on AgentConversationException {
      rethrow;
    } on TimeoutException {
      if (_cancelled) {
        throw const AgentConversationException('cancelled', '机主停止了生成。');
      }
      throw const AgentConversationException('timeout', 'Agent 请求超时。');
    } catch (_) {
      if (_cancelled) {
        throw const AgentConversationException('cancelled', '机主停止了生成。');
      }
      throw const AgentConversationException(
          'transport_error', 'Agent 请求失败，请检查网络和端点。');
    } finally {
      if (identical(_activeClient, client)) _activeClient = null;
      client?.close(force: true);
    }
  }

  Future<Object?> _readEventStream(
    HttpClientResponse response,
    void Function(String delta)? onDelta,
  ) async {
    final lines =
        response.transform(utf8.decoder).transform(const LineSplitter());
    return parseAgentEventStream(
      lines,
      onDelta: onDelta,
      isCancelled: () => _cancelled,
    );
  }

  Future<List<int>> _readBounded(HttpClientResponse response) async {
    final bytes = <int>[];
    await for (final chunk in response) {
      if (bytes.length + chunk.length > maxResponseBytes) {
        throw const AgentConversationException(
            'response_too_large', 'Agent 响应超过大小限制。');
      }
      bytes.addAll(chunk);
    }
    return bytes;
  }

  static String _contentOf(Object? response) {
    if (response is Map &&
        response['choices'] is List &&
        (response['choices'] as List).isNotEmpty) {
      final choice = (response['choices'] as List).first;
      if (choice is Map && choice['message'] is Map) {
        final content = (choice['message'] as Map)['content'];
        if (content is String) return content;
      }
    }
    return '';
  }

  static void _validateKey(String value) {
    if (value.trim().isEmpty || value.contains('\r') || value.contains('\n')) {
      throw const AgentConversationException('missing_key', '请输入本次会话的 API 密钥。');
    }
  }
}

/// Parses OpenAI-compatible server-sent events into the same response shape as
/// a non-streaming call, emitting text deltas as they arrive.
///
/// Exposed for tests: it does not touch the network and treats malformed
/// frames as non-fatal, matching how providers emit keep-alive comments.
Future<Object?> parseAgentEventStream(
  Stream<String> lines, {
  void Function(String delta)? onDelta,
  bool Function()? isCancelled,
}) async {
  final content = StringBuffer();
  final calls = <int, _StreamToolCall>{};
  String? finishReason;

  await for (final line in lines) {
    if (isCancelled?.call() == true) {
      throw const AgentConversationException('cancelled', '机主停止了生成。');
    }
    if (!line.startsWith('data:')) continue;
    final payload = line.substring(5).trim();
    if (payload.isEmpty) continue;
    if (payload == '[DONE]') break;

    Object? decoded;
    try {
      decoded = jsonDecode(payload);
    } catch (_) {
      continue;
    }
    if (decoded is! Map) continue;
    final choices = decoded['choices'];
    if (choices is! List || choices.isEmpty) continue;
    final choice = choices.first;
    if (choice is! Map) continue;
    final reason = choice['finish_reason'];
    if (reason is String && reason.isNotEmpty) finishReason = reason;
    final delta = choice['delta'];
    if (delta is! Map) continue;

    final text = delta['content'];
    if (text is String && text.isNotEmpty) {
      content.write(text);
      onDelta?.call(text);
    }

    final toolDeltas = delta['tool_calls'];
    if (toolDeltas is List) {
      for (final raw in toolDeltas) {
        if (raw is! Map) continue;
        final index = raw['index'] is int ? raw['index'] as int : 0;
        final entry = calls.putIfAbsent(index, _StreamToolCall.new);
        final id = raw['id'];
        if (id is String && id.isNotEmpty) entry.id = id;
        final function = raw['function'];
        if (function is Map) {
          final name = function['name'];
          if (name is String && name.isNotEmpty) entry.name = name;
          final arguments = function['arguments'];
          if (arguments is String) entry.arguments.write(arguments);
        }
      }
    }
  }

  final message = <String, Object?>{
    'content': content.isEmpty ? null : content.toString(),
    if (calls.isNotEmpty)
      'tool_calls': [
        for (final index in calls.keys.toList()..sort())
          {
            'id': calls[index]!.id ?? 'stream-call-$index',
            'type': 'function',
            'function': {
              'name': calls[index]!.name ?? '',
              'arguments': calls[index]!.arguments.toString(),
            },
          }
      ],
  };
  return {
    'choices': [
      {
        'message': message,
        if (finishReason != null) 'finish_reason': finishReason,
      }
    ],
  };
}

class _StreamToolCall {
  String? id;
  String? name;
  final StringBuffer arguments = StringBuffer();
}
