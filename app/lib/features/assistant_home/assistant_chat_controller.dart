import 'dart:async';

import 'package:flutter/foundation.dart';
import 'package:mindful/features/ai_policy/ai_policy_models.dart';
import 'package:mindful/features/ai_policy/ai_policy_transport.dart';
import 'package:mindful/features/supervision/supervision_api.dart';

import 'assistant_home_controller.dart' show AssistantUsageSample;

/// Who said a message. [step] marks a tool/execution receipt rendered as code.
enum AssistantChatRole { user, assistant, system, step }

class AssistantChatMessage {
  const AssistantChatMessage({
    required this.role,
    required this.text,
    required this.at,
  });
  final AssistantChatRole role;
  final String text;
  final DateTime at;
}

/// Result of one send attempt. Never throws; the caller renders [error].
class AssistantChatSendResult {
  const AssistantChatSendResult({this.ok = false, this.error});
  final bool ok;
  final String? error;
}

/// Multi-turn conversation state for the assistant tab.
///
/// Deliberately narrow:
/// - the API key lives only in this object and never reaches disk;
/// - the endpoint/model come from [AiPolicyConfig] loaded by the caller;
/// - every send is explicit, cancellable and generation-guarded, so a slow
///   reply can never overwrite a newer conversation state;
/// - failures keep the user's text in the transcript so it is never lost.
class AssistantChatController extends ChangeNotifier {
  AssistantChatController({
    required AiPolicyTransport transport,
    AiPolicyConfigSupplier? config,
  })  : _transport = transport,
        _config = config ?? (() async => const AiPolicyConfig());

  static const maxMessages = 200;
  static const maxInputChars = 4000;
  static const maxSystemContextRules = 20;

  /// How many prior turns (user + assistant) to replay to the model.
  ///
  /// Multi-turn only works if earlier turns are actually sent. The bound keeps
  /// the request small enough for long conversations while preserving enough
  /// context for follow-ups like "改成 30 分钟".
  static const maxContextTurns = 20;

  final AiPolicyTransport _transport;
  final AiPolicyConfigSupplier _config;

  final List<AssistantChatMessage> _messages = <AssistantChatMessage>[];
  List<AssistantChatMessage> get messages =>
      List<AssistantChatMessage>.unmodifiable(_messages);

  bool _sending = false;
  bool get sending => _sending;

  bool _disposed = false;
  int _generation = 0;
  AiPolicyCancellation? _cancellation;

  String? _lastError;
  String? get lastError => _lastError;

  /// Configured endpoint/model, or empty strings before the first load.
  AiPolicyConfig _loaded = const AiPolicyConfig();
  AiPolicyConfig get config => _loaded;
  bool _configLoaded = false;
  bool get configLoaded => _configLoaded;

  bool get configured =>
      _loaded.fullEndpointUrl.trim().isNotEmpty &&
      _loaded.model.trim().isNotEmpty;

  /// Loads the persisted endpoint/model. Secrets are never persisted.
  Future<void> loadConfig() async {
    try {
      final next = await _config();
      if (_disposed) return;
      _loaded = next;
      _configLoaded = true;
      _lastError = null;
    } on AiPolicyException catch (e) {
      if (_disposed) return;
      _loaded = const AiPolicyConfig();
      _configLoaded = true;
      _lastError = e.message;
    } catch (_) {
      if (_disposed) return;
      _configLoaded = true;
      _lastError = '无法读取 AI 配置，请重新打开页面。';
    }
    notifyListeners();
  }

  void clearError() {
    if (_lastError == null) return;
    _lastError = null;
    notifyListeners();
  }

  void clearConversation() {
    _cancellation?.cancel();
    _cancellation = null;
    _generation++;
    _sending = false;
    _messages.clear();
    _lastError = null;
    notifyListeners();
  }

  void cancelSend() {
    if (!_sending) return;
    _cancellation?.cancel();
    _cancellation = null;
    _generation++;
    _sending = false;
    _messages.add(AssistantChatMessage(
        role: AssistantChatRole.system, text: '已取消本次请求。', at: DateTime.now()));
    _trim();
    notifyListeners();
  }

  /// Sends [text] and appends the assistant reply. Returns a concrete result so
  /// the UI can keep the typed text when the request fails.
  Future<AssistantChatSendResult> send({
    required String text,
    required String apiKey,
    SupervisionSnapshot? snapshot,
    AssistantUsageSample? usage,
  }) async {
    if (_disposed) return const AssistantChatSendResult(error: '页面已关闭');
    final trimmed = text.trim();
    if (trimmed.isEmpty) {
      return const AssistantChatSendResult(error: '先输入内容');
    }
    if (trimmed.length > maxInputChars) {
      return const AssistantChatSendResult(error: '消息过长，请缩短后再发送');
    }
    if (_sending) return const AssistantChatSendResult(error: '正在发送，请稍候');
    if (!configured) {
      return const AssistantChatSendResult(error: '尚未配置 AI 端点与模型');
    }
    if (apiKey.trim().isEmpty) {
      return const AssistantChatSendResult(error: '请输入本次会话的 API 密钥');
    }

    final generation = ++_generation;
    final cancellation = AiPolicyCancellation();
    _cancellation = cancellation;
    _sending = true;
    _lastError = null;
    _messages.add(AssistantChatMessage(
        role: AssistantChatRole.user, text: trimmed, at: DateTime.now()));
    _trim();
    notifyListeners();

    try {
      final reply = await _transport.generate(
        config: _loaded,
        apiKey: apiKey,
        body: _requestBody(trimmed, snapshot, usage),
        cancellation: cancellation,
      );
      if (_disposed || generation != _generation || cancellation.cancelled) {
        return const AssistantChatSendResult(error: '请求已过期');
      }
      _messages.add(AssistantChatMessage(
          role: AssistantChatRole.assistant, text: reply, at: DateTime.now()));
      _trim();
      return const AssistantChatSendResult(ok: true);
    } on AiPolicyException catch (e) {
      if (_disposed || generation != _generation) {
        return const AssistantChatSendResult(error: '请求已过期');
      }
      _lastError = e.message;
      _messages.add(AssistantChatMessage(
          role: AssistantChatRole.system, text: e.message, at: DateTime.now()));
      _trim();
      return AssistantChatSendResult(error: e.message);
    } catch (_) {
      if (_disposed || generation != _generation) {
        return const AssistantChatSendResult(error: '请求已过期');
      }
      const message = '请求失败，请检查网络或端点后重试。';
      _lastError = message;
      _messages.add(AssistantChatMessage(
          role: AssistantChatRole.system, text: message, at: DateTime.now()));
      _trim();
      return const AssistantChatSendResult(error: message);
    } finally {
      if (!_disposed && generation == _generation) {
        _sending = false;
        _cancellation = null;
        notifyListeners();
      }
    }
  }

  Map<String, Object> _requestBody(String userText,
      SupervisionSnapshot? snapshot, AssistantUsageSample? usage) {
    final now = DateTime.now();
    final tz = now.timeZoneOffset.inMinutes;
    final facts = <String, Object>{
      'nowMs': now.millisecondsSinceEpoch,
      'timezoneOffsetMinutes': tz,
    };
    if (snapshot != null) {
      final rules = snapshot.rules.take(maxSystemContextRules).map((rule) => {
            'kind': rule.kind,
            'startsAtMs': rule.startsAtMs,
            'endsAtMs': rule.endsAtMs,
            'enabled': rule.enabled,
          });
      facts['supervisionEnabled'] = snapshot.enabled;
      facts['serviceRunning'] = snapshot.serviceRunning;
      facts['rules'] = rules.toList(growable: false);
      // Bounded, countable facts so the built-in prompts ("今天用了多久"、
      // "最近的提醒有什么") can be answered from data instead of guessed.
      facts['recentReminderCount'] = snapshot.events.length;
      facts['observationCount'] = snapshot.observations.length;
    }
    if (usage != null) {
      facts['screenTimeSeconds'] = usage.seconds;
      facts['screenTimeAppCount'] = usage.appCount;
    }
    return <String, Object>{
      'model': _loaded.model.trim(),
      'messages': <Map<String, String>>[
        {
          'role': 'system',
          'content': '你是机主的本地助手。不要声称能看到屏幕内容或应用正文；'
              '只能引用随请求给出的结构化事实。不确定时直接说明不知道。'
              '不要承诺已经执行了任何操作，除非看到对应的工具回执。',
        },
        {
          'role': 'system',
          'content': '结构化事实：${_jsonLike(facts)}',
        },
        ..._historyForRequest(),
        {
          'role': 'user',
          'content': userText,
        },
      ],
    };
  }

  /// Prior user/assistant turns, newest last, bounded by [maxContextTurns].
  ///
  /// System and step rows are transport/UI artefacts and are never replayed:
  /// system rows would duplicate the fixed instructions, and step rows describe
  /// tool receipts that the model did not actually produce this turn.
  List<Map<String, String>> _historyForRequest() {
    final turns = <Map<String, String>>[];
    // The current user message has already been appended to _messages before
    // the request is built, so skip the final entry.
    final history = _messages.length > 1
        ? _messages.sublist(0, _messages.length - 1)
        : const <AssistantChatMessage>[];
    for (final message in history) {
      final role = switch (message.role) {
        AssistantChatRole.user => 'user',
        AssistantChatRole.assistant => 'assistant',
        _ => null,
      };
      if (role == null) continue;
      final text = message.text.trim();
      if (text.isEmpty) continue;
      turns.add({'role': role, 'content': text});
    }
    if (turns.length > maxContextTurns) {
      return turns.sublist(turns.length - maxContextTurns);
    }
    return turns;
  }

  /// Stable, key-sorted JSON so tests can assert on exact request shape
  /// without importing dart:convert into the widget layer.
  static String _jsonLike(Object? value) {
    if (value == null) return 'null';
    if (value is String) {
      final escaped = value
          .replaceAll(r'\', r'\\')
          .replaceAll('"', r'\"')
          .replaceAll('\n', r'\n');
      return '"$escaped"';
    }
    if (value is num || value is bool) return '$value';
    if (value is Iterable) {
      return '[${value.map(_jsonLike).join(',')}]';
    }
    if (value is Map) {
      final keys = value.keys.map((k) => '$k').toList()..sort();
      return '{${keys.map((k) => '"$k":${_jsonLike(value[k])}').join(',')}}';
    }
    return 'null';
  }

  void _trim() {
    if (_messages.length <= maxMessages) return;
    _messages.removeRange(0, _messages.length - maxMessages);
  }

  @override
  void dispose() {
    _disposed = true;
    _cancellation?.cancel();
    _cancellation = null;
    super.dispose();
  }
}

typedef AiPolicyConfigSupplier = Future<AiPolicyConfig> Function();
