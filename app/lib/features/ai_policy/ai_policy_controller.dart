import 'dart:convert';

import 'package:flutter/foundation.dart';
import 'package:flutter/services.dart';
import 'package:mindful/features/supervision/supervision_api.dart';
import 'ai_policy_api.dart';
import 'ai_policy_config_store.dart';
import 'ai_policy_context.dart';
import 'ai_policy_models.dart';
import 'ai_policy_transport.dart';

/// A page-local session. Keys and drafts disappear when this owner is disposed.
class AiPolicyController extends ChangeNotifier {
  AiPolicyController(
      {SupervisionApi? supervisionApi,
      AiPolicyApi? api,
      AiPolicyTransport? transport,
      AiPolicyConfigStore? configStore,
      DateTime Function()? clock})
      : _supervision = supervisionApi ?? SupervisionApi(),
        _api = api ?? AiPolicyApi(),
        _transport = transport ?? HttpAiPolicyTransport(),
        _store = configStore ?? FileAiPolicyConfigStore(),
        _clock = clock ?? DateTime.now;
  final SupervisionApi _supervision;
  final AiPolicyApi _api;
  final AiPolicyTransport _transport;
  final AiPolicyConfigStore _store;
  final DateTime Function() _clock;
  AiPolicyConfig _config = const AiPolicyConfig();
  AiPolicyConfig get config => _config;
  String _apiKey = '';
  String _goal = '';
  Set<String> _allowedPackages = {};
  bool _includeLocalContext = false;
  bool get includeLocalContext => _includeLocalContext;
  SupervisionSnapshot? _snapshot;
  SupervisionSnapshot? get snapshot => _snapshot;
  AiPolicyDraft? _draft;
  AiPolicyDraft? get draft => _draft;
  List<SupervisionRule> _baseRules = const [];
  Map<String, Object>? _baseContextFacts;
  int _generation = 0;
  int _readRequest = 0;
  int _initialConfigGeneration = 0;
  bool _disposed = false;
  bool _busy = false;
  bool get busy => _busy;
  bool _initializing = true;
  bool get initializing => _initializing;
  String? _error;
  String? get error => _error;
  String? _notice;
  String? get notice => _notice;
  AiPolicyCancellation? _cancellation;
  String? _operationId;
  bool _commitAttempted = false;

  Future<void> initialize() async {
    final configGeneration = _initialConfigGeneration;
    try {
      final loaded = await _store.load();
      if (_disposed) return;
      if (_initialConfigGeneration == configGeneration) _config = loaded;
    } catch (_) {
      if (!_disposed) _error = '无法读取 AI 配置，请重新填写并保存。';
    }
    await refreshRules(clearError: false);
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
    _initialConfigGeneration++;
    _config = config;
    _apiKey = apiKey;
    _invalidate();
    _emit();
  }

  void updateInput(String goal, Set<String> allowedPackages) {
    if (_disposed ||
        (_goal == goal && setEquals(_allowedPackages, allowedPackages))) {
      return;
    }
    _goal = goal;
    _allowedPackages = Set.of(allowedPackages);
    _invalidate();
    _emit();
  }

  void setIncludeLocalContext(bool value) {
    if (_disposed || _includeLocalContext == value) return;
    _includeLocalContext = value;
    // UI disables this while busy; direct calls still cancel stale generations.
    final uncertainCommit = _commitAttempted;
    _invalidate();
    _notice = uncertainCommit
        ? '发送范围已变化；此前确认结果未核实，请到监督页刷新核对。'
        : '发送范围已变化，旧草案已失效；仅点击生成才发送。';
    _emit();
  }

  Future<void> saveConfig() async {
    if (_busy || _initializing || _disposed) return;
    final generation = _generation;
    _busy = true;
    _error = null;
    _notice = null;
    _emit();
    try {
      _config.validatedEndpoint();
      await _store.save(_config);
      if (!_disposed && generation == _generation) {
        _notice = '已保存端点和模型；密钥仅保留在本次页面会话。';
      }
    } catch (error) {
      if (!_disposed && generation == _generation) _error = _safeError(error);
    } finally {
      if (!_disposed) {
        _busy = false;
        _emit();
      }
    }
  }

  Future<void> refreshRules({bool clearError = true}) async {
    await _refreshRules(clearError: clearError);
  }

  Future<bool> _refreshRules({bool clearError = true}) async {
    if (_disposed || (_busy && _commitAttempted)) return false;
    final read = ++_readRequest;
    try {
      final fresh = await _supervision.getSnapshot();
      if (_disposed || read != _readRequest) return false;
      if (_snapshot != null && !sameRules(_snapshot!.rules, fresh.rules)) {
        _invalidate();
        _error = 'stale_draft：规则已变化，请重新生成。';
      } else if (_snapshot != null &&
          !_sameContext(_contextFacts(_snapshot!), _contextFacts(fresh))) {
        _invalidate();
        _error = 'stale_draft：本地保留记录摘要已变化，请重新生成。';
      } else if (clearError && !_busy) {
        _error = null;
      }
      _snapshot = fresh;
      _emit();
      return true;
    } catch (_) {
      if (_disposed || read != _readRequest) return false;
      // Unreadable rules must not leave an apparently confirmable draft.
      _invalidate();
      _snapshot = null;
      _error = '无法读取当前规则，生成和确认已禁用，请刷新重试。';
      _emit();
      return false;
    }
  }

  String get sendingPreview => jsonEncode({
        'goal': _goal,
        'allowedPackageNames': _allowedPackages.toList()..sort(),
        'baseRules': canonicalRules(_snapshot?.rules ?? []),
        if (_includeLocalContext && _snapshot != null)
          'retainedContextFacts': _contextFacts(_snapshot!),
      });

  Future<void> generate() async {
    if (_busy || _initializing || _disposed || _snapshot == null) return;
    _invalidate();
    final generation = _generation;
    _busy = true;
    _error = null;
    final cancellation = AiPolicyCancellation();
    _cancellation = cancellation;
    final base = List<SupervisionRule>.unmodifiable(_snapshot!.rules);
    final allowed = Set<String>.of(_allowedPackages);
    final contextFacts = _contextFacts(_snapshot!);
    _emit();
    try {
      if (!_current(generation)) return;
      _config.validatedEndpoint();
      if (_goal.trim().isEmpty) {
        throw const AiPolicyException('empty_goal', '请先填写目标。');
      }
      if (_apiKey.trim().isEmpty) {
        throw const AiPolicyException('missing_key', '请输入本次会话的 API 密钥。');
      }
      final content = await _transport.generate(
        config: _config,
        apiKey: _apiKey,
        body: buildAiPolicyRequest(
          config: _config,
          goal: _goal,
          allowedPackages: allowed,
          baseRules: base,
          now: _clock(),
          retainedContextFacts: contextFacts,
        ),
        cancellation: cancellation,
      );
      if (!_current(generation)) return;
      final parsed = AiPolicyDraft.parse(content, allowed);
      // Refresh even if no periodic poll ran while the request was in flight.
      final responseRead = _readRequest + 1;
      final refreshed = await _refreshRules(clearError: false);
      if (!_current(generation)) return;
      // A superseded read is not evidence that the response is still current.
      if (!refreshed || responseRead != _readRequest) {
        _error = '当前状态读取未完成，请刷新后重新生成。';
        return;
      }
      if (!sameRules(base, _snapshot!.rules) ||
          !_sameContext(contextFacts, _contextFacts(_snapshot!))) {
        _invalidate();
        _error = 'stale_draft：规则或本地保留记录摘要已变化，请重新生成。';
        return;
      }
      _draft = parsed;
      _baseRules = base;
      _baseContextFacts = contextFacts;
      _notice = '草案尚未写入；请逐条核对，确认后新增规则仍为停用。';
    } catch (error) {
      if (_current(generation)) _error = _safeError(error);
    } finally {
      if (!_disposed) {
        _busy = false;
        _cancellation = null;
        _emit();
      }
    }
  }

  void cancelDraft() {
    if (_disposed || (_busy && _commitAttempted)) return;
    final uncertainCommit = _commitAttempted;
    _invalidate();
    _notice = uncertainCommit ? '已取消草案；此前确认结果未核实，请到监督页刷新核对。' : '已取消草案，未写入规则。';
    _emit();
  }

  Future<void> confirmDraft() async {
    if (_busy || _disposed || _draft == null || _snapshot == null) return;
    final generation = _generation;
    final draft = _draft!;
    _busy = true;
    _error = null;
    _notice = null;
    _emit();
    try {
      // Retry an uncertain commit with exactly the same UUID and arguments.
      // The native idempotency journal decides whether it already succeeded.
      final freshBefore = await _supervision.getSnapshot();
      if (!_current(generation)) return;
      if (!_commitAttempted) {
        if (!sameRules(_baseRules, freshBefore.rules)) {
          _snapshot = freshBefore;
          _invalidate();
          _error = 'stale_draft：规则已变化，请重新生成。';
          return;
        }
        if (!_sameContext(_baseContextFacts, _contextFacts(freshBefore))) {
          _snapshot = freshBefore;
          _invalidate();
          _error = 'stale_draft：本地保留记录摘要已变化，请重新生成。';
          return;
        }
      }
      if (!_current(generation)) return;
      _operationId ??= createFeedbackOperationId();
      _commitAttempted = true;
      ++_readRequest; // A pre-write read cannot replace the returned snapshot.
      final fresh = await _api.commitDraft(
          operationId: _operationId!,
          baseRules: _baseRules,
          rules: draft.rules);
      if (!_current(generation)) return;
      _snapshot = fresh;
      _invalidate();
      _notice = '已新增 ${draft.rules.length} 条停用规则；可到监督页手动启用。';
    } catch (error) {
      if (_current(generation)) {
        _error = _safeError(error);
        if (error is PlatformException && error.code == 'stale_draft') {
          _invalidate();
        }
      }
    } finally {
      if (!_disposed) {
        _busy = false;
        _emit();
      }
    }
  }

  bool _current(int generation) => !_disposed && generation == _generation;
  Map<String, Object>? _contextFacts(SupervisionSnapshot snapshot) =>
      _includeLocalContext
          ? buildAiPolicyContextFacts(snapshot, _allowedPackages)
          : null;

  bool _sameContext(Map<String, Object>? a, Map<String, Object>? b) =>
      jsonEncode(a) == jsonEncode(b);

  void _invalidate() {
    ++_generation;
    _cancellation?.cancel();
    _draft = null;
    _baseRules = const [];
    _baseContextFacts = null;
    _operationId = null;
    _commitAttempted = false;
    _notice = null;
  }

  void _emit() {
    if (!_disposed) notifyListeners();
  }

  static String _safeError(Object error) {
    if (error is AiPolicyException) return error.message;
    if (error is MissingPluginException ||
        (error is PlatformException &&
            {'not_implemented', 'unimplemented'}.contains(error.code))) {
      return '当前版本不支持原子确认，请更新应用；草案未按普通保存提交。';
    }
    if (error is PlatformException) {
      return switch (error.code) {
        'stale_draft' => 'stale_draft：规则已变化，请重新生成。',
        'operation_conflict' => '确认操作冲突，请取消并重新生成。',
        'storage_error' => '原生规则保存失败，可重试同一确认操作。',
        _ => '确认结果未核实，可重试同一操作或到监督页刷新核对。',
      };
    }
    return '操作失败，请检查配置后重试。';
  }

  @override
  void dispose() {
    _disposed = true;
    _cancellation?.cancel();
    _apiKey = '';
    _includeLocalContext = false;
    _draft = null;
    super.dispose();
  }
}
