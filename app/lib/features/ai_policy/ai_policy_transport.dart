import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'ai_policy_models.dart';

class AiPolicyCancellation {
  bool _cancelled = false;
  final _listeners = <void Function()>[];
  bool get cancelled => _cancelled;
  void onCancel(void Function() listener) {
    if (_cancelled) {
      listener();
    } else {
      _listeners.add(listener);
    }
  }

  void cancel() {
    if (_cancelled) return;
    _cancelled = true;
    for (final listener in _listeners) {
      listener();
    }
    _listeners.clear();
  }
}

abstract class AiPolicyTransport {
  Future<String> generate(
      {required AiPolicyConfig config,
      required String apiKey,
      required Map<String, Object> body,
      required AiPolicyCancellation cancellation});
}

class HttpAiPolicyTransport implements AiPolicyTransport {
  HttpAiPolicyTransport(
      {HttpClient Function()? clientFactory,
      this.timeout = const Duration(seconds: 30)})
      : _clientFactory = clientFactory ?? HttpClient.new;
  final HttpClient Function() _clientFactory;
  final Duration timeout;
  static const maxResponseBytes = 256 * 1024;

  @override
  Future<String> generate(
      {required AiPolicyConfig config,
      required String apiKey,
      required Map<String, Object> body,
      required AiPolicyCancellation cancellation}) async {
    final endpoint = config.validatedEndpoint();
    if (apiKey.trim().isEmpty ||
        apiKey.contains('\r') ||
        apiKey.contains('\n')) {
      throw const AiPolicyException('missing_key', '请输入本次会话的 API 密钥。');
    }
    HttpClient? client;
    try {
      if (cancellation.cancelled) {
        throw const AiPolicyException('cancelled', '请求已取消。');
      }
      final activeClient = _clientFactory();
      client = activeClient;
      activeClient.connectionTimeout = timeout;
      cancellation.onCancel(() => activeClient.close(force: true));
      return await (() async {
        final request = await activeClient.postUrl(endpoint);
        if (cancellation.cancelled) {
          throw const AiPolicyException('cancelled', '请求已取消。');
        }
        request.followRedirects = false;
        request.headers.set(HttpHeaders.authorizationHeader, 'Bearer $apiKey');
        request.headers.contentType = ContentType.json;
        request.add(utf8.encode(jsonEncode(body)));
        final response = await request.close();
        if (cancellation.cancelled) {
          throw const AiPolicyException('cancelled', '请求已取消。');
        }
        if (response.statusCode >= 300 && response.statusCode < 400) {
          throw const AiPolicyException('redirect_refused', '端点返回重定向，已拒绝转发密钥。');
        }
        if (response.statusCode < 200 || response.statusCode >= 300) {
          throw const AiPolicyException('http_error', 'AI 端点拒绝请求，请检查配置和密钥。');
        }
        if (response.contentLength > maxResponseBytes) throw _tooLarge;
        final bytes = <int>[];
        await for (final chunk in response) {
          if (bytes.length + chunk.length > maxResponseBytes) throw _tooLarge;
          bytes.addAll(chunk);
        }
        final envelope = jsonDecode(utf8.decode(bytes));
        final choices = envelope is Map ? envelope['choices'] : null;
        final first =
            choices is List && choices.isNotEmpty ? choices.first : null;
        final message = first is Map ? first['message'] : null;
        final content = message is Map ? message['content'] : null;
        if (content is! String ||
            (first is Map && first['finish_reason'] == 'length')) {
          throw const AiPolicyException(
              'invalid_response', 'AI 响应格式错误或被截断，请重试。');
        }
        return content;
      })()
          .timeout(timeout);
    } on AiPolicyException {
      rethrow;
    } on TimeoutException {
      throw const AiPolicyException('timeout', 'AI 请求超过30秒，已停止。');
    } catch (_) {
      throw AiPolicyException(
          cancellation.cancelled ? 'cancelled' : 'request_failed',
          cancellation.cancelled ? '请求已取消。' : 'AI 请求失败，请检查网络和端点配置。');
    } finally {
      client?.close(force: true);
    }
  }

  static const _tooLarge =
      AiPolicyException('response_too_large', 'AI 响应超过256KiB，已拒绝。');
}
