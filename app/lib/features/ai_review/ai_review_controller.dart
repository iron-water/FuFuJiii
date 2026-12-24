import 'dart:async';
import 'dart:convert';

import 'package:flutter/foundation.dart';
import 'package:mindful/features/ai_policy/ai_policy_config_store.dart';
import 'package:mindful/features/ai_policy/ai_policy_context.dart';
import 'package:mindful/features/ai_policy/ai_policy_models.dart';
import 'package:mindful/features/ai_policy/ai_policy_transport.dart';
import 'package:mindful/features/supervision/supervision_api.dart';

import 'ai_review_models.dart';
import 'ai_review_request.dart';

typedef AiReviewUseSuggestion = FutureOr<void> Function(
    String nextGoal, Set<String> allowedPackages);

/// A page-owned session. It never writes rules, and never requests automatically.
class AiReviewController extends ChangeNotifier {
  AiReviewController({
    SupervisionApi? supervisionApi,
    AiPolicyTransport? transport,
    AiPolicyConfigStore? configStore,
    DateTime Function()? clock,
  })  : _supervision = supervisionApi ?? SupervisionApi(),
        _transport = transport ?? HttpAiPolicyTransport(),
        _store = configStore ?? FileAiPolicyConfigStore(),
        _clock = clock ?? DateTime.now {
    _previewTime = _clock();
  }

  final SupervisionApi _supervision;
  final AiPolicyTransport _transport;
  final AiPolicyConfigStore _store;
  final DateTime Function() _clock;
  late DateTime _previewTime;
  AiPolicyConfig _config = const AiPolicyConfig();
  AiPolicyConfig get config => _config;
  String _apiKey = '';
  String _goal = '';
  String get goal => _goal;
  Set<String> _allowedPackages = const {};
  Set<String> get allowedPackages => _allowedPackages;
  bool _includeLocalContext = false;
  bool get includeLocalContext => _includeLocalContext;
  SupervisionSnapshot? _snapshot;
  SupervisionSnapshot? get snapshot => _snapshot;
  AiReviewResult? _result;
  AiReviewResult? get result => _result;
  Set<String> _resultPackages = const {};
  Map<String, Object>? _preparedRequest;
  bool _suggestionUsed = false;
  bool get suggestionUsed => _suggestionUsed;
  Object? _active;
  bool _saving = false;
  bool get busy => _active != null || _saving;
  bool _initializing = true;
  bool get initializing => _initializing;
  bool _disposed = false;
  int _generation = 0;
  int _readRequest = 0;
  int _configRevision = 0;
  Future<void>? _initialization;
  AiPolicyCancellation? _cancellation;
  String? _error;
  String? get error => _error;
  String? _notice;
  String? get notice => _notice;

  Future<void> initialize() => _initialization ??= _initialize();

  Future<void> _initialize() async {
    final revision = _configRevision;
    try {
      final loaded = await _store.load();
      if (_disposed) return;
      if (revision == _configRevision) _config = loaded;
    } catch (_) {
      if (!_disposed) _error = '无法读取 AI 配置，请重新填写并保存。';
    }
    if (_disposed) return;
    await refreshSnapshot(clearError: false);
    if (_disposed) return;
    _initializing = false;
    _emit();
  }

  void updateConfig(AiPolicyConfig config, String apiKey) {
    if (_disposed ||
        (_config.fullEndpointUrl == config.fullEndpointUrl &&
            _config.model == config.model &&
            _apiKey == apiKey)) {
      return;
    }
    _configRevision++;
    _config = config;
    _apiKey = apiKey;
    _invalidate();
    _emit();
  }

  void updateInput(String goal, Set<String> allowedPackages) {
    final packages = Set<String>.unmodifiable(allowedPackages);
    if (_disposed || (_goal == goal && setEquals(_allowedPackages, packages))) {
      return;
    }
    _goal = goal;
    _allowedPackages = packages;
    _invalidate();
    _emit();
  }

  void setIncludeLocalContext(bool value) {
    if (_disposed || _includeLocalContext == value) return;
    _includeLocalContext = value;
    _invalidate();
    _notice = '发送范围已变化；仅点击分析才会发送。';
    _emit();
  }

  Future<void> saveConfig() async {
    if (_disposed || _initializing || busy) return;
    final config = _config;
    final generation = _generation;
    _saving = true;
    _error = null;
    _notice = null;
    _emit();
    try {
      if (!_current(generation)) return;
      config.validatedEndpoint();
      await _store.save(config);
      if (_current(generation)) _notice = '已保存端点和模型；密钥仅保留在本次页面。';
    } catch (error) {
      if (_current(generation)) _error = _safeError(error);
    } finally {
      _saving = false;
      _emit();
    }
  }

  Future<void> refreshSnapshot({bool clearError = true}) async {
    if (_disposed) return;
    if (clearError && !busy) _error = null;
    await _readSnapshot(_generation, invalidateOnChange: true);
  }

  Future<_SnapshotRead?> _readSnapshot(int generation,
      {required bool invalidateOnChange}) async {
    final read = ++_readRequest;
    try {
      final fresh = _freeze(await _supervision.getSnapshot());
      if (!_current(generation) || read != _readRequest) return null;
      final changed = _snapshot != null && !_sameRelevant(_snapshot!, fresh);
      _snapshot = fresh;
      if (changed && invalidateOnChange) {
        _invalidate();
        _error = '复盘已过时：规则或所选记录计数已变化，请重新分析。';
        _emit();
        return null;
      }
      _emit();
      return _current(generation) && read == _readRequest
          ? _SnapshotRead(read, fresh)
          : null;
    } catch (_) {
      if (!_current(generation) || read != _readRequest) return null;
      _invalidate();
      _snapshot = null;
      _error = '无法读取当前安排，复盘与采纳已停止，请刷新重试。';
      _emit();
      return null;
    }
  }

  String get sendingPreview {
    if (_preparedRequest != null) return jsonEncode(_preparedRequest);
    final snapshot = _snapshot;
    if (snapshot == null) return '尚未成功读取当前安排，不能发送分析请求。';
    try {
      return jsonEncode(buildAiReviewRequest(
          config: _config,
          goal: _goal,
          snapshot: snapshot,
          allowedPackages: _allowedPackages,
          now: _previewTime,
          includeLocalContext: _includeLocalContext));
    } catch (error) {
      return _safeError(error);
    }
  }

  Future<void> analyze() async {
    if (_disposed || _initializing || busy) return;
    _invalidate();
    final generation = _generation;
    final operation = Object();
    _active = operation;
    final config = _config;
    final apiKey = _apiKey;
    final goal = _goal;
    final allowed = _allowedPackages;
    final include = _includeLocalContext;
    final cancellation = AiPolicyCancellation();
    _cancellation = cancellation;
    _emit();
    try {
      if (!_owns(operation, generation)) return;
      config.validatedEndpoint();
      validateAiReviewInput(goal, allowed);
      if (apiKey.trim().isEmpty ||
          apiKey.contains('\r') ||
          apiKey.contains('\n')) {
        throw const AiPolicyException('missing_key', '请输入本次页面的 API 密钥。');
      }
      final before = await _readSnapshot(generation, invalidateOnChange: false);
      if (!_readCurrent(before, operation, generation)) {
        _supersededRead(operation, generation);
        return;
      }
      _previewTime = _clock();
      final request = buildAiReviewRequest(
          config: config,
          goal: goal,
          snapshot: before!.snapshot,
          allowedPackages: allowed,
          now: _previewTime,
          includeLocalContext: include);
      _preparedRequest = request;
      _emit();
      if (!_readCurrent(before, operation, generation)) {
        _supersededRead(operation, generation);
        return;
      }
      final raw = await _transport.generate(
          config: config,
          apiKey: apiKey,
          body: request,
          cancellation: cancellation);
      if (!_owns(operation, generation)) return;
      final parsed = AiReviewResult.parse(raw);
      final after = await _readSnapshot(generation, invalidateOnChange: true);
      if (!_readCurrent(after, operation, generation)) {
        _supersededRead(operation, generation);
        return;
      }
      if (!_sameRelevant(before.snapshot, after!.snapshot)) {
        _invalidate();
        _error = '复盘已过时：规则或所选记录计数已变化，请重新分析。';
        _emit();
        return;
      }
      _result = parsed;
      _resultPackages = Set.unmodifiable(allowed);
      _notice = '复盘与建议仅供你选择，尚未生成或写入规则。';
    } catch (error) {
      if (_owns(operation, generation)) _error = _safeError(error);
    } finally {
      if (identical(_active, operation)) {
        _active = null;
        _cancellation = null;
        _emit();
      }
    }
  }

  Future<bool> useSuggestion(int index, AiReviewUseSuggestion? callback) async {
    final result = _result;
    if (_disposed ||
        busy ||
        result == null ||
        _suggestionUsed ||
        index < 0 ||
        index >= result.suggestions.length) {
      return false;
    }
    if (callback == null) {
      _notice = '规则草案入口尚未接入，当前不能采纳建议。';
      _emit();
      return false;
    }
    final generation = _generation;
    final operation = Object();
    _active = operation;
    _error = null;
    _notice = null;
    final packages = _resultPackages;
    _emit();
    try {
      if (!_owns(operation, generation)) return false;
      final fresh = await _readSnapshot(generation, invalidateOnChange: true);
      if (!_readCurrent(fresh, operation, generation) ||
          !identical(_result, result)) {
        _supersededRead(operation, generation);
        return false;
      }
      _suggestionUsed = true;
      await callback(
          result.suggestions[index].nextGoal, Set.unmodifiable(packages));
      if (_owns(operation, generation)) {
        _notice = '已交给规则草案页面；仍需显式生成并确认，规则尚未写入。';
      }
      return true;
    } catch (_) {
      if (_owns(operation, generation)) {
        _suggestionUsed = false;
        _error = '无法打开规则草案页面，请核对后重试。';
      }
      return false;
    } finally {
      if (identical(_active, operation)) {
        _active = null;
        _emit();
      }
    }
  }

  void cancel() {
    if (_disposed) return;
    _invalidate();
    _notice = '已取消本次复盘；未写入规则。';
    _emit();
  }

  bool _current(int generation) => !_disposed && generation == _generation;
  bool _owns(Object operation, int generation) =>
      _current(generation) && identical(_active, operation);
  bool _readCurrent(_SnapshotRead? read, Object operation, int generation) =>
      read != null &&
      _owns(operation, generation) &&
      read.serial == _readRequest;
  void _supersededRead(Object operation, int generation) {
    if (_owns(operation, generation)) _error = '当前读取已被新的刷新替代，请重新分析。';
  }

  bool _sameRelevant(SupervisionSnapshot a, SupervisionSnapshot b) =>
      sameRules(a.rules, b.rules) &&
      (!_includeLocalContext ||
          jsonEncode(buildAiPolicyContextFacts(a, _allowedPackages)) ==
              jsonEncode(buildAiPolicyContextFacts(b, _allowedPackages)));

  void _invalidate() {
    ++_generation;
    ++_readRequest;
    _cancellation?.cancel();
    _cancellation = null;
    _active = null;
    _result = null;
    _resultPackages = const {};
    _preparedRequest = null;
    _suggestionUsed = false;
    _error = null;
    _notice = null;
    _previewTime = _clock();
  }

  void _emit() {
    if (!_disposed) notifyListeners();
  }

  static String _safeError(Object error) {
    if (error is AiPolicyException) {
      return switch (error.code) {
        'invalid_goal' => '请填写1到4000字符的目标与近期安排。',
        'invalid_packages' => '最多允许20个不同的合法应用包名；请检查包名格式。',
        'invalid_config' => '请填写 HTTPS 完整端点和模型；不能包含用户信息或片段。',
        'missing_key' => '请输入有效的本次页面 API 密钥。',
        'config_storage_error' => 'AI 配置保存或读取失败，请重试。',
        'invalid_review' => 'AI 返回的复盘不符合格式，请重新分析。',
        'redirect_refused' => '端点返回重定向，已拒绝转发密钥。',
        'http_error' => 'AI 端点拒绝请求，请检查配置和密钥。',
        'response_too_large' => 'AI 响应超过256KiB，已拒绝。',
        'invalid_response' => 'AI 响应格式错误或被截断，请重试。',
        'timeout' => 'AI 请求超时，已停止。',
        'cancelled' => '请求已取消。',
        _ => 'AI 请求失败，请检查网络和端点配置。',
      };
    }
    return '操作失败，请检查配置后重试。';
  }

  static SupervisionSnapshot _freeze(SupervisionSnapshot value) =>
      SupervisionSnapshot(
          schemaVersion: value.schemaVersion,
          enabled: value.enabled,
          rules: List.unmodifiable(value.rules),
          events: List.unmodifiable(value.events),
          usageAccess: value.usageAccess,
          notificationsAllowed: value.notificationsAllowed,
          serviceRunning: value.serviceRunning,
          lastObservedPackage: value.lastObservedPackage,
          lastObservedAtMs: value.lastObservedAtMs,
          ruleStates: List.unmodifiable(value.ruleStates),
          feedback: List.unmodifiable(value.feedback),
          observations: List.unmodifiable(value.observations),
          error: value.error);

  @override
  void dispose() {
    _disposed = true;
    ++_generation;
    ++_readRequest;
    _cancellation?.cancel();
    _cancellation = null;
    _active = null;
    _apiKey = '';
    _includeLocalContext = false;
    _result = null;
    _preparedRequest = null;
    _resultPackages = const {};
    super.dispose();
  }
}

class _SnapshotRead {
  const _SnapshotRead(this.serial, this.snapshot);
  final int serial;
  final SupervisionSnapshot snapshot;
}
