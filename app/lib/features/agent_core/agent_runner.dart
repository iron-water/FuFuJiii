import 'dart:async';
import 'dart:convert';
import 'package:mindful/features/sandbox/sandbox_api.dart';
import 'agent_sandbox_port.dart';
import 'dart:math';

import 'package:mindful/features/momentum/momentum_api.dart';
import 'package:mindful/features/notification_replies/notification_replies_models.dart';
import 'package:mindful/features/supervision/supervision_api.dart';

import 'agent_models.dart';
import 'agent_ports.dart';
import 'agent_registry.dart';

final _packageName = RegExp(r'^[A-Za-z0-9_]+(?:\.[A-Za-z0-9_]+)+$');

class AgentToolRunner {
  AgentToolRunner({
    required this.ports,
    AgentToolRegistry? registry,
    int Function()? nowMs,
    Random? random,
  })  : registry = registry ?? AgentToolRegistry(),
        _nowMs = nowMs ?? (() => DateTime.now().millisecondsSinceEpoch),
        _random = random ?? Random.secure();

  final AgentPorts ports;
  final AgentToolRegistry registry;
  final int Function() _nowMs;
  final Random _random;
  final Map<String, _Pending> _pending = {};
  bool _writeInFlight = false;
  bool _disposed = false;
  int _generation = 0;
  String? _activeExecutionId;
  Future<SandboxExecution>? _activeExecution;

  AgentSandboxPort get _sandboxPort =>
      ports.sandbox ?? (throw const AgentUnavailableException());

  Future<void> cancelActiveExecution() async {
    // Also invalidate an approval that is still checking its baseline.
    _generation++;
    final id = _activeExecutionId;
    if (id != null) {
      await _sandboxPort.cancel(id);
      await _activeExecution?.timeout(const Duration(seconds: 5));
    }
  }

  Future<AgentToolResult> executeRead(AgentToolCall call) async {
    _ensureActive();
    final checked = registry.validateCall(call);
    final definition = registry.definition(checked.toolName);
    if (definition.risk != AgentToolRisk.read) {
      return _result(checked, AgentToolStatus.rejected, '该工具需要机主确认。',
          errorCode: 'confirmation_required');
    }
    try {
      final data = await _read(checked);
      _ensureActive();
      return _result(
          checked, AgentToolStatus.completed, _readSummary(checked.toolName),
          localOnlyData: data,
          modelVisibleSummary: _modelVisibleFacts(checked.toolName, data));
    } on AgentRunnerException catch (error) {
      if (error.code == 'disposed') rethrow;
      return _result(checked, AgentToolStatus.failed, '本机能力读取失败。',
          errorCode: error.code);
    } on AgentUnavailableException {
      return _result(checked, AgentToolStatus.unavailable, '本机能力当前不可用。',
          errorCode: 'unavailable');
    } catch (_) {
      return _result(checked, AgentToolStatus.failed, '本机能力读取失败。',
          errorCode: 'port_error');
    }
  }

  Future<AgentActionProposal> prepare(AgentToolCall call) async {
    _ensureActive();
    final checked = registry.validateCall(call);
    final definition = registry.definition(checked.toolName);
    if (definition.risk == AgentToolRisk.read) {
      throw const AgentRunnerException('not_writable', '只读工具不能生成确认提案。');
    }
    if (_writeInFlight || _pending.isNotEmpty) {
      throw const AgentRunnerException('write_busy', '已有操作等待确认或执行。');
    }

    final generation = _generation;
    final prepared = await _prepare(checked);
    _ensureActive();
    if (generation != _generation) {
      throw const AgentRunnerException('stale', '提案生成期间状态已失效。');
    }
    final now = _nowMs();
    final token = _newToken();
    final proposal = AgentActionProposal(
      token: token,
      call: checked,
      toolName: checked.toolName,
      risk: definition.risk,
      summary: prepared.summary,
      atMs: now,
      expiresAtMs: now + const Duration(minutes: 2).inMilliseconds,
      baseline: prepared.baseline,
      argumentsDigest: canonicalJson(checked.arguments),
      localOnlyData: prepared.localOnlyData,
    );
    _pending[token] = _Pending(proposal, prepared.execute);
    return proposal;
  }

  Future<AgentToolResult> confirm(String token) async {
    if (_disposed) {
      return _tokenResult(
          token, AgentToolStatus.rejected, '能力层已销毁。', 'disposed');
    }
    final pending = _pending.remove(token);
    if (pending == null) {
      return _tokenResult(
          token, AgentToolStatus.rejected, '确认令牌无效。', 'invalid_token');
    }
    final proposal = pending.proposal;
    final now = _nowMs();
    if (now >= proposal.expiresAtMs) {
      return _result(proposal.call, AgentToolStatus.expired, '确认令牌已过期。',
          errorCode: 'expired');
    }
    if (_writeInFlight) {
      return _result(proposal.call, AgentToolStatus.rejected, '已有写操作正在执行。',
          errorCode: 'write_busy');
    }
    _writeInFlight = true;
    final generation = _generation;
    try {
      final current = await _currentBaseline(proposal.call);
      _ensureActive();
      if (generation != _generation) {
        return _result(proposal.call, AgentToolStatus.stale, '确认期间状态已失效。',
            errorCode: 'stale');
      }
      if (canonicalJson(current) != canonicalJson(proposal.baseline)) {
        return _result(proposal.call, AgentToolStatus.stale, '本机状态已变化，请重新生成提案。',
            errorCode: 'stale');
      }
      final output = await pending.execute();
      _ensureActive();
      if (generation != _generation && !proposal.toolName.startsWith('sandbox.')) {
        return _result(proposal.call, AgentToolStatus.stale, '执行结果已失效。',
            errorCode: 'stale');
      }
      return _result(proposal.call, output.status, output.summary,
          localOnlyData: output.localOnlyData,
          modelVisibleSummary: output.modelVisibleSummary);
    } on AgentRunnerException catch (error) {
      if (error.code == 'disposed') rethrow;
      return _result(proposal.call, AgentToolStatus.failed, '本机操作失败。',
          errorCode: error.code);
    } on AgentUnavailableException {
      return _result(proposal.call, AgentToolStatus.unavailable, '本机能力当前不可用。',
          errorCode: 'unavailable');
    } catch (_) {
      return _result(proposal.call, AgentToolStatus.failed, '本机操作失败。',
          errorCode: 'port_error');
    } finally {
      _writeInFlight = false;
    }
  }

  Future<AgentToolResult> cancel(String token) async {
    if (_disposed) {
      return _tokenResult(
          token, AgentToolStatus.rejected, '能力层已销毁。', 'disposed');
    }
    final pending = _pending.remove(token);
    if (pending == null) {
      return _tokenResult(
          token, AgentToolStatus.rejected, '确认令牌无效。', 'invalid_token');
    }
    return _result(
        pending.proposal.call, AgentToolStatus.rejected, '机主取消了本次操作。',
        errorCode: 'cancelled');
  }

  void dispose() {
    final sandbox = ports.sandbox;
    if (sandbox != null) {
      unawaited(sandbox.close().catchError((Object _) {}));
    }
    _pending.clear();
    _generation++;
    _disposed = true;
  }

  Future<Map<String, Object?>> _read(AgentToolCall call) async {
    switch (call.toolName) {
      case 'sandbox.status':
        return (await _sandboxPort.getStatus()).toMap();
      case 'device.status':
        return _boundedMap(await ports.device.status());
      case 'device.shizuku_status':
        final snapshot = await ports.shizuku.getSnapshot();
        return _boundedMap({
          'state': snapshot.state,
          'binderAlive': snapshot.binderAlive,
          'permissionGranted': snapshot.permissionGranted,
          'managerInstalled': snapshot.managerInstalled,
          'backendUid': snapshot.backendUid,
          'backendVersion': snapshot.backendVersion,
          'permissions': {
            for (final entry in snapshot.permissions.entries)
              entry.key: {
                'supported': entry.value.supported,
                'granted': entry.value.granted,
              },
          },
        });
      case 'supervision.snapshot':
        return _boundedMap(
            _snapshotData(await ports.supervision.getSnapshot()));
      case 'notification.summary':
        final snapshot = await ports.notifications.getSnapshot();
        final last = snapshot.entries.isEmpty
            ? null
            : snapshot.entries.first.receivedAtMs;
        return {
          'totalCount': snapshot.entries.length,
          'reviewedCount':
              snapshot.entries.where((entry) => entry.reviewed).length,
          'latestReceivedAtMs': last,
        };
      case 'usage.today':
        return _boundedMap(await ports.usage.today());
      case 'shizuku.status':
        final snapshot = await ports.shizuku.getSnapshot();
        return _boundedMap({
          'state': snapshot.state,
          'binderAlive': snapshot.binderAlive,
          'permissionGranted': snapshot.permissionGranted,
          'managerInstalled': snapshot.managerInstalled,
          'backendUid': snapshot.backendUid,
          'backendVersion': snapshot.backendVersion,
          'permissions': {
            for (final entry in snapshot.permissions.entries)
              entry.key: {
                'supported': entry.value.supported,
                'granted': entry.value.granted
              },
          },
        });
      case 'momentum.snapshot':
        return _boundedMap(_momentumData(await _momentumPort.getSnapshot()));
      default:
        throw const AgentRunnerException('not_readable', '工具不是只读工具。');
    }
  }

  Future<_Prepared> _prepare(AgentToolCall call) async {
    switch (call.toolName) {
      case 'sandbox.install':
        final status = await _sandboxPort.getStatus();
        return _Prepared(
          baseline: status.toMap(),
          summary: '将在手机准备内置 Linux/Python 环境。命令与 FuFuJiii 共用应用身份和网络，'
              '不提供强隔离；安装不会开放 Shizuku 权限。',
          execute: () async {
            final result = await _sandboxPort.install();
            return _ExecutionResult(
              summary: result.state == 'ready' ? '本机执行环境已通过健康检查。' : '执行环境未就绪。',
              status: result.state == 'ready' ? AgentToolStatus.completed : AgentToolStatus.unavailable,
              localOnlyData: result.toMap(),
              modelVisibleSummary: jsonEncode(result.toMap()),
            );
          },
        );
      case 'sandbox.execute':
        final status = await _sandboxPort.getStatus();
        if (status.state != 'ready') {
          throw const AgentRunnerException('runtime_not_ready', '请先确认安装本机执行环境。');
        }
        final id = createFeedbackOperationId();
        final argv = (call.arguments['argv'] as List).cast<String>();
        final cwd = call.arguments['cwd'] as String;
        final timeout = call.arguments['timeoutMs'] as int;
        return _Prepared(
          baseline: status.toMap(),
          summary: '将在手机工作区 $cwd 执行下列完整参数（上限 ${timeout ~/ 1000} 秒）。'
              '进程与 FuFuJiii 共用身份和网络；最多 16 KiB 输出会发送给配置的模型。\n'
              '${jsonEncode(argv)}',
          localOnlyData: {'executionId': id, 'argv': argv, 'cwd': cwd, 'timeoutMs': timeout},
          execute: () async {
            _activeExecutionId = id;
            try {
              final work = _sandboxPort.execute(executionId: id, argv: argv, cwd: cwd, timeoutMs: timeout);
              _activeExecution = work;
              final result = await work;
              final ok = result.state == 'exited' && result.exitCode == 0 && result.error == null;
              final data = result.toMap();
              final bytes = utf8.encode(result.output);
              final facts = <String, Object?>{...data,
                'output': _utf8Prefix(result.output, 16384),
                'modelOutputTruncated': bytes.length > 16384,
              };
              return _ExecutionResult(
                status: ok ? AgentToolStatus.completed : AgentToolStatus.failed,
                summary: '本机任务：${result.state}，退出码 ${result.exitCode ?? '未知'}；'
                    '子进程清理：${result.cleanup}。',
                localOnlyData: data, modelVisibleSummary: jsonEncode(facts),
              );
            } finally {
              _activeExecutionId = null;
              _activeExecution = null;
            }
          },
        );
      case 'supervision.prepare_rules':
        final snapshot = await ports.supervision.getSnapshot();
        final rules = _parseCandidateRules(call.arguments['rules']);
        return _Prepared(
          baseline: _snapshotRulesBaseline(snapshot),
          summary: '已生成 ${rules.length} 条停用规则草案，确认后才会写入。',
          localOnlyData: {'rules': rules.map((rule) => rule.toMap()).toList()},
          execute: () async => const _ExecutionResult(summary: '草案已准备。'),
        );
      case 'supervision.commit_draft':
        final snapshot = await ports.supervision.getSnapshot();
        final rules = _parseCandidateRules(call.arguments['rules']);
        final operationId = createFeedbackOperationId();
        return _Prepared(
          baseline: _snapshotRulesBaseline(snapshot),
          summary: '将新增 ${rules.length} 条停用规则，确认后写入。',
          localOnlyData: {'rules': rules.map((rule) => rule.toMap()).toList()},
          execute: () async {
            final result = await ports.supervision.commitDraft(
              operationId: operationId,
              baseRules: snapshot.rules,
              rules: rules,
            );
            return _ExecutionResult(
              summary: '已写入 ${rules.length} 条停用规则。',
              localOnlyData: _snapshotData(result),
              modelVisibleSummary: _modelVisibleFacts(
                  'supervision.snapshot', _snapshotData(result)),
            );
          },
        );
      case 'supervision.apply_feedback':
        final snapshot = await ports.supervision.getSnapshot();
        final ruleId = call.arguments['ruleId'] as String;
        final state = snapshot.ruleStates
            .where((item) => item.ruleId == ruleId)
            .firstOrNull;
        if (state == null) {
          throw const AgentRunnerException('stale_rule', '规则状态已不可用。');
        }
        final action = call.arguments['action'] as String;
        final minutes = call.arguments['minutes'] as int?;
        final operationId = createFeedbackOperationId();
        return _Prepared(
          baseline: _snapshotRulesBaseline(snapshot),
          summary: '将对当前规则版本执行反馈操作，确认后写入。',
          execute: () async {
            final result = await ports.supervision.applyFeedback(
              operationId: operationId,
              ruleId: ruleId,
              ruleVersion: state.ruleVersion,
              action: action,
              minutes: minutes,
            );
            return _ExecutionResult(
                summary: '反馈操作已提交。',
                localOnlyData: _snapshotData(result),
                modelVisibleSummary: _modelVisibleFacts(
                    'supervision.snapshot', _snapshotData(result)));
          },
        );
      case 'supervision.set_enabled':
        final snapshot = await ports.supervision.getSnapshot();
        final enabled = call.arguments['enabled'] as bool;
        return _Prepared(
          baseline: _snapshotEnabledBaseline(snapshot),
          summary: enabled ? '将启用本机监督。' : '将停用本机监督。',
          execute: () async {
            final result = await ports.supervision.setEnabled(enabled);
            return _ExecutionResult(
                summary: enabled ? '本机监督已启用。' : '本机监督已停用。',
                localOnlyData: _snapshotData(result),
                modelVisibleSummary: _modelVisibleFacts(
                    'supervision.snapshot', _snapshotData(result)));
          },
        );
      case 'notification.mark_reviewed':
        final snapshot = await ports.notifications.getSnapshot();
        final id = call.arguments['id'] as String;
        if (!snapshot.entries
            .any((entry) => entry.id == id && !entry.reviewed)) {
          throw const AgentRunnerException('stale', '收件已查看或不存在。');
        }
        return _Prepared(
          baseline: _inboxBaseline(snapshot),
          summary: '将仅标记一条本机收件为已查看，不发送回复。',
          execute: () async {
            final result = await ports.notifications.markReviewed(id);
            final total = result.entries.length;
            final reviewed =
                result.entries.where((entry) => entry.reviewed).length;
            return _ExecutionResult(
              summary: '收件已标记为已查看。',
              localOnlyData: {
                'totalCount': total,
                'reviewedCount': reviewed,
              },
              modelVisibleSummary: jsonEncode({
                'totalCount': total,
                'reviewedCount': reviewed,
              }),
            );
          },
        );
      case 'permission.open':
        final capability = call.arguments['capability'] as String;
        return _Prepared(
          baseline: capability,
          summary: '将打开系统设置或已知授权对话框；不会声称权限已获得。',
          execute: () async {
            final data = _boundedMap(await ports.permissions.open(capability));
            final opened = data['opened'] == true;
            final granted =
                data['granted'] is bool ? data['granted'] as bool : null;
            return _ExecutionResult(
              summary: opened
                  ? '已打开权限入口；${granted == null ? '授权状态未知' : granted ? '当前读取显示已授权' : '当前读取显示尚未授权'}，仍需重新读取为准。'
                  : '权限入口未确认已打开；不能视为授权成功。',
              status: opened
                  ? AgentToolStatus.completed
                  : AgentToolStatus.unavailable,
              localOnlyData: data,
              modelVisibleSummary: jsonEncode({
                'opened': opened,
                'granted': granted,
                'note': '权限状态以重新读取为准',
              }),
            );
          },
        );
      case 'momentum.create_commitment':
        final current = await _momentumPort.getSnapshot();
        final title = call.arguments['title'] as String;
        final ruleText = call.arguments['ruleText'] as String;
        final verification = call.arguments['verification'] as String;
        final linkedRuleIds =
            (call.arguments['linkedRuleIds'] as List).cast<String>();
        final operationId = createFeedbackOperationId();
        return _Prepared(
          baseline: _momentumBaseline(current),
          summary:
              '将创建一条${verification == 'observable' ? '可观察' : '自报'}严格承诺；确认后才会写入。',
          localOnlyData: {
            'title': title,
            'ruleText': ruleText,
            'verification': verification,
            'linkedRuleIds': linkedRuleIds,
          },
          execute: () async {
            final result = await _momentumPort.createCommitment(
              operationId: operationId,
              title: title,
              ruleText: ruleText,
              verification: verification,
              linkedRuleIds: linkedRuleIds,
            );
            return _ExecutionResult(
              summary: '严格承诺已创建。',
              localOnlyData: _momentumData(result),
              modelVisibleSummary: _modelVisibleFacts(
                  'momentum.snapshot', _momentumData(result)),
            );
          },
        );
      case 'momentum.raise_verdict':
        final current = await _momentumPort.getSnapshot();
        final commitmentId = call.arguments['commitmentId'] as String;
        final source = call.arguments['source'] as String;
        final evidenceIds =
            (call.arguments['evidenceIds'] as List).cast<String>();
        final commitment = current.commitments
            .where((item) => item.id == commitmentId)
            .firstOrNull;
        if (commitment == null || commitment.status != 'active') {
          throw const AgentRunnerException('stale_commitment', '严格承诺不存在或已归档。');
        }
        final operationId = createFeedbackOperationId();
        return _Prepared(
          baseline: _momentumBaseline(current),
          summary: '将记录一条待判决线索；不会自动判定违约。',
          execute: () async {
            final result = await _momentumPort.raisePendingVerdict(
              operationId: operationId,
              commitmentId: commitmentId,
              source: source,
              evidenceIds: evidenceIds,
            );
            return _ExecutionResult(
              summary: '待判决事项已记录，等待机主二选一。',
              localOnlyData: _momentumData(result),
              modelVisibleSummary: _modelVisibleFacts(
                  'momentum.snapshot', _momentumData(result)),
            );
          },
        );
      case 'momentum.decide_verdict':
        final current = await _momentumPort.getSnapshot();
        final pendingVerdictId = call.arguments['pendingVerdictId'] as String;
        final pending = current.pendingVerdicts
            .where((item) => item.id == pendingVerdictId)
            .firstOrNull;
        if (pending == null || pending.status != 'pending') {
          throw const AgentRunnerException('stale_verdict', '待判决事项不存在或已处理。');
        }
        final outcome = call.arguments['outcome'] as String;
        final precedentId = call.arguments['precedentId'] as String?;
        final precedentDescription =
            call.arguments['precedentDescription'] as String?;
        final operationId = createFeedbackOperationId();
        final verdictId = createFeedbackOperationId();
        return _Prepared(
          baseline: _momentumBaseline(current),
          summary: outcome == 'violation'
              ? '机主选择：判为违规，并归档该严格承诺。'
              : '机主选择：写入永久判例，该承诺保持生效。',
          execute: () async {
            final result = await _momentumPort.decideVerdict(
              operationId: operationId,
              verdictId: verdictId,
              pendingVerdictId: pendingVerdictId,
              outcome: outcome,
              precedentId: precedentId,
              precedentDescription: precedentDescription,
            );
            return _ExecutionResult(
              summary: outcome == 'violation' ? '已记录违规并归档承诺。' : '已写入永久判例。',
              localOnlyData: _momentumData(result),
              modelVisibleSummary: _modelVisibleFacts(
                  'momentum.snapshot', _momentumData(result)),
            );
          },
        );
      case 'momentum.archive_commitment':
        final current = await _momentumPort.getSnapshot();
        final commitmentId = call.arguments['commitmentId'] as String;
        final commitment = current.commitments
            .where((item) => item.id == commitmentId)
            .firstOrNull;
        if (commitment == null || commitment.status != 'active') {
          throw const AgentRunnerException('stale_commitment', '严格承诺不存在或已归档。');
        }
        final operationId = createFeedbackOperationId();
        return _Prepared(
          baseline: _momentumBaseline(current),
          summary: '将归档严格承诺；历史判决与判例保留。',
          execute: () async {
            final result = await _momentumPort.archiveCommitment(
              operationId: operationId,
              commitmentId: commitmentId,
            );
            return _ExecutionResult(
              summary: '严格承诺已归档。',
              localOnlyData: _momentumData(result),
              modelVisibleSummary: _modelVisibleFacts(
                  'momentum.snapshot', _momentumData(result)),
            );
          },
        );
      default:
        throw const AgentRunnerException('unknown_tool', '工具未注册。');
    }
  }

  Future<Object?> _currentBaseline(AgentToolCall call) async {
    switch (call.toolName) {
      case 'sandbox.install':
      case 'sandbox.execute':
        return (await _sandboxPort.getStatus()).toMap();
      case 'supervision.prepare_rules':
      case 'supervision.commit_draft':
      case 'supervision.apply_feedback':
        return _snapshotRulesBaseline(await ports.supervision.getSnapshot());
      case 'supervision.set_enabled':
        return _snapshotEnabledBaseline(await ports.supervision.getSnapshot());
      case 'notification.mark_reviewed':
        return _inboxBaseline(await ports.notifications.getSnapshot());
      case 'permission.open':
        return call.arguments['capability'];
      case 'momentum.create_commitment':
      case 'momentum.raise_verdict':
      case 'momentum.decide_verdict':
      case 'momentum.archive_commitment':
        return _momentumBaseline(await _momentumPort.getSnapshot());
      default:
        throw const AgentRunnerException('invalid_baseline', '工具基线无效。');
    }
  }

  List<SupervisionRule> _parseCandidateRules(Object? value) {
    if (value is! List || value.isEmpty || value.length > 10) {
      throw const AgentRunnerException('invalid_arguments', '候选规则数量无效。');
    }
    final seen = <String>{};
    final rules = <SupervisionRule>[];
    for (final raw in value) {
      if (raw is! Map ||
          raw.length != 6 ||
          !raw.keys.every(const {
            'title',
            'kind',
            'packageName',
            'startsAtMs',
            'endsAtMs',
            'cooldownMinutes'
          }.contains)) {
        throw const AgentRunnerException('invalid_arguments', '候选规则字段无效。');
      }
      final title = raw['title'];
      final kind = raw['kind'];
      final packageName = raw['packageName'];
      final starts = raw['startsAtMs'];
      final ends = raw['endsAtMs'];
      final cooldown = raw['cooldownMinutes'];
      if (title is! String ||
          kind is! String ||
          packageName is! String ||
          starts is! int ||
          ends is! int ||
          cooldown is! int ||
          title.trim().isEmpty ||
          title.trim().length > 120 ||
          starts < 0 ||
          ends > 8640000000000000 ||
          ends <= starts ||
          kind != 'task' && kind != 'avoidApp' ||
          (kind == 'task' && packageName.isNotEmpty) ||
          (kind == 'avoidApp' &&
              (packageName.isEmpty || !_packageName.hasMatch(packageName))) ||
          cooldown < 1 ||
          cooldown > 1440) {
        throw const AgentRunnerException('invalid_arguments', '候选规则值无效。');
      }
      final key = canonicalJson(
          [title.trim(), kind, packageName, starts, ends, cooldown]);
      if (!seen.add(key)) {
        throw const AgentRunnerException('invalid_arguments', '候选规则重复。');
      }
      rules.add(SupervisionRule(
        id: createFeedbackOperationId(),
        title: title.trim(),
        kind: kind,
        packageName: packageName,
        startsAtMs: starts,
        endsAtMs: ends,
        enabled: false,
        cooldownMinutes: cooldown,
      ));
    }
    return rules;
  }

  AgentToolResult _result(
          AgentToolCall call, AgentToolStatus status, String summary,
          {Map<String, Object?> localOnlyData = const {},
          String? modelVisibleSummary,
          String? errorCode}) =>
      AgentToolResult(
        toolCallId: call.toolCallId,
        toolName: call.toolName,
        status: status,
        atMs: _nowMs(),
        summary: summary,
        localOnlyData: Map.unmodifiable(localOnlyData),
        modelVisibleSummary: modelVisibleSummary,
        errorCode: errorCode,
      );

  AgentToolResult _tokenResult(
          String token, AgentToolStatus status, String summary, String code) =>
      AgentToolResult(
        toolCallId: token,
        toolName: 'agent.confirmation',
        status: status,
        atMs: _nowMs(),
        summary: summary,
        errorCode: code,
      );

  String _newToken() {
    final bytes = List<int>.generate(32, (_) => _random.nextInt(256));
    return bytes.map((byte) => byte.toRadixString(16).padLeft(2, '0')).join();
  }

  void _ensureActive() {
    if (_disposed) throw const AgentRunnerException('disposed', '能力层已销毁。');
  }

  AgentMomentumPort get _momentumPort {
    final port = ports.momentum;
    if (port == null) {
      throw const AgentRunnerException('unavailable', 'Momentum 能力未接线。');
    }
    return port;
  }
}

/// Never introduce a replacement character (or exceed the byte budget) by
/// splitting a multi-byte code point at the model-output boundary.
String _utf8Prefix(String text, int budget) {
  var used = 0;
  final result = StringBuffer();
  for (final rune in text.runes) {
    final width = rune < 0x80 ? 1 : rune < 0x800 ? 2 : rune < 0x10000 ? 3 : 4;
    if (used + width > budget) break;
    result.writeCharCode(rune);
    used += width;
  }
  return result.toString();
}

class AgentRunnerException implements Exception {
  const AgentRunnerException(this.code, this.message);
  final String code;
  final String message;
  @override
  String toString() => message;
}

class AgentUnavailableException implements Exception {
  const AgentUnavailableException();
}

class _Pending {
  _Pending(this.proposal, this.execute);
  final AgentActionProposal proposal;
  final Future<_ExecutionResult> Function() execute;
  bool get isWrite =>
      proposal.risk == AgentToolRisk.write ||
      proposal.risk == AgentToolRisk.permission;
}

class _Prepared {
  _Prepared({
    required this.baseline,
    required this.summary,
    required this.execute,
    this.localOnlyData = const {},
  });
  final Object? baseline;
  final String summary;
  final Map<String, Object?> localOnlyData;
  final Future<_ExecutionResult> Function() execute;
}

class _ExecutionResult {
  const _ExecutionResult({
    required this.summary,
    this.localOnlyData = const {},
    this.modelVisibleSummary,
    this.status = AgentToolStatus.completed,
  });
  final String summary;
  final Map<String, Object?> localOnlyData;
  final String? modelVisibleSummary;
  final AgentToolStatus status;
}

Map<String, Object?> _snapshotRulesBaseline(SupervisionSnapshot snapshot) => {
      'rules':
          snapshot.rules.map((rule) => rule.toMap()).toList(growable: false),
      'ruleStates': snapshot.ruleStates
          .map((state) => {
                'ruleId': state.ruleId,
                'ruleVersion': state.ruleVersion,
                'suppressedUntilMs': state.suppressedUntilMs,
                'completed': state.completed,
              })
          .toList(growable: false),
      'enabled': snapshot.enabled,
    };

Map<String, Object?> _snapshotEnabledBaseline(SupervisionSnapshot snapshot) => {
      'enabled': snapshot.enabled,
      'serviceRunning': snapshot.serviceRunning,
    };

String _inboxBaseline(ReplyInboxSnapshot snapshot) => canonicalJson([
      for (final entry in snapshot.entries)
        [entry.id, entry.reviewed, entry.receivedAtMs],
    ]);

Map<String, Object?> _snapshotData(SupervisionSnapshot snapshot) => {
      'enabled': snapshot.enabled,
      'serviceRunning': snapshot.serviceRunning,
      'usageAccess': snapshot.usageAccess,
      'notificationsAllowed': snapshot.notificationsAllowed,
      'ruleCount': snapshot.rules.length,
      'eventCount': snapshot.events.length,
      'observationCount': snapshot.observations.length,
      'feedbackCount': snapshot.feedback.length,
      'rules': snapshot.rules
          .take(50)
          .map((rule) => rule.toMap())
          .toList(growable: false),
      'ruleStates': snapshot.ruleStates
          .take(50)
          .map((state) => {
                'ruleId': state.ruleId,
                'ruleVersion': state.ruleVersion,
                'suppressedUntilMs': state.suppressedUntilMs,
                'completed': state.completed,
              })
          .toList(growable: false),
      'recentEvents': snapshot.events
          .take(5)
          .map((event) => {
                'id': event.id,
                'ruleId': event.ruleId,
                'atMs': event.atMs,
                'title': event.title,
              })
          .toList(growable: false),
      'recentObservations': snapshot.observations
          .take(10)
          .map((observation) => {
                'id': observation.id,
                'sessionId': observation.sessionId,
                'atMs': observation.atMs,
                'elapsedMs': observation.elapsedMs,
                'kind': observation.kind,
                'packageName': observation.packageName,
                'reason': observation.reason,
              })
          .toList(growable: false),
    };

Map<String, Object?> _momentumData(MomentumSnapshot snapshot) => {
      'commitmentCount': snapshot.commitments.length,
      'pendingVerdictCount': snapshot.pendingVerdicts
          .where((item) => item.status == 'pending')
          .length,
      'precedentCount': snapshot.precedents.length,
      'verdictCount': snapshot.verdicts.length,
      'commitments': snapshot.commitments
          .take(50)
          .map((item) => {
                'id': item.id,
                'title': item.title,
                'ruleText': item.ruleText,
                'verification': item.verification,
                'linkedRuleIds': item.linkedRuleIds,
                'createdAtMs': item.createdAtMs,
                'activatedAtMs': item.activatedAtMs,
                'status': item.status,
              })
          .toList(growable: false),
      'pendingVerdicts': snapshot.pendingVerdicts
          .where((item) => item.status == 'pending')
          .take(50)
          .map((item) => {
                'id': item.id,
                'commitmentId': item.commitmentId,
                'source': item.source,
                'evidenceIds': item.evidenceIds,
                'createdAtMs': item.createdAtMs,
                'status': item.status,
              })
          .toList(growable: false),
      'precedents': snapshot.precedents
          .take(50)
          .map((item) => {
                'id': item.id,
                'commitmentId': item.commitmentId,
                'description': item.description,
                'scope': item.scope,
                'sourceVerdictId': item.sourceVerdictId,
                'createdAtMs': item.createdAtMs,
              })
          .toList(growable: false),
    };

Map<String, Object?> _momentumBaseline(MomentumSnapshot snapshot) => {
      'commitments': snapshot.commitments
          .map((item) => item.toMap())
          .toList(growable: false),
      'pendingVerdicts': snapshot.pendingVerdicts
          .map((item) => item.toMap())
          .toList(growable: false),
      'precedents': snapshot.precedents
          .map((item) => item.toMap())
          .toList(growable: false),
      'verdicts':
          snapshot.verdicts.map((item) => item.toMap()).toList(growable: false),
    };

Map<String, Object?> _boundedMap(Map<String, Object?> value) {
  final bounded = <String, Object?>{};
  for (final entry in value.entries.take(64)) {
    bounded[entry.key.toString()] = entry.value;
  }
  if (canonicalJson(bounded).length > 32 * 1024) {
    throw const AgentRunnerException(
      'result_too_large',
      '本机读取结果超过大小限制。',
    );
  }
  return Map.unmodifiable(bounded);
}

String _readSummary(String name) => switch (name) {
      'device.status' => '已读取本机设备能力状态。',
      'device.shizuku_status' => '已读取 Shizuku 真实状态。',
      'supervision.snapshot' => '已读取本机监督快照。',
      'notification.summary' => '已读取本机回复收件摘要。',
      'usage.today' => '已读取当天使用聚合；不可用状态保持为 unavailable。',
      'shizuku.status' => '已读取 Shizuku 真实状态。',
      'momentum.snapshot' => '已读取严格承诺、待判决与判例状态。',
      _ => '已读取本机状态。',
    };

/// Bounded, explicit facts selected for the model context.
///
/// Deliberately separate from `localOnlyData`: the model gets the numbers, IDs
/// and state it needs to act, never raw notification text or full records.
String _modelVisibleFacts(String name, Map<String, Object?> data) {
  switch (name) {
    case 'notification.summary':
      return _encodeFacts({
        'totalCount': data['totalCount'],
        'reviewedCount': data['reviewedCount'],
        'latestReceivedAtMs': data['latestReceivedAtMs'],
        'note': '只提供计数，不含通知正文',
      });
    case 'supervision.snapshot':
      return _encodeFacts(_supervisionFacts(data));
    case 'momentum.snapshot':
      return _encodeFacts(_momentumFacts(data));
    case 'usage.today':
      return _encodeFacts(_usageFacts(data));
    default:
      return _encodeFacts(data);
  }
}

Map<String, Object?> _supervisionFacts(Map<String, Object?> data) {
  final rules = data['rules'];
  final states = data['ruleStates'];
  final events = data['recentEvents'];
  final observations = data['recentObservations'];
  return {
    'enabled': data['enabled'],
    'serviceRunning': data['serviceRunning'],
    'usageAccess': data['usageAccess'],
    'notificationsAllowed': data['notificationsAllowed'],
    'ruleCount': data['ruleCount'],
    'rules': [
      for (final raw in (rules is List ? rules : const []).take(20))
        if (raw is Map)
          {
            'id': raw['id'],
            'title': raw['title'],
            'kind': raw['kind'],
            'packageName': raw['packageName'],
            'enabled': raw['enabled'],
            'startsAtMs': raw['startsAtMs'],
            'endsAtMs': raw['endsAtMs'],
          }
    ],
    'ruleStates': [
      for (final raw in (states is List ? states : const []).take(20))
        if (raw is Map)
          {
            'ruleId': raw['ruleId'],
            'ruleVersion': raw['ruleVersion'],
            'completed': raw['completed'],
            'suppressedUntilMs': raw['suppressedUntilMs'],
          }
    ],
    'recentEvents': [
      for (final raw in (events is List ? events : const []).take(5))
        if (raw is Map) raw
    ],
    'recentObservations': [
      for (final raw
          in (observations is List ? observations : const []).take(8))
        if (raw is Map)
          {
            'id': raw['id'],
            'sessionId': raw['sessionId'],
            'atMs': raw['atMs'],
            'kind': raw['kind'],
            'packageName': raw['packageName'],
            'reason': raw['reason'],
          }
    ],
  };
}

Map<String, Object?> _momentumFacts(Map<String, Object?> data) {
  final commitments = data['commitments'];
  final pending = data['pendingVerdicts'];
  final precedents = data['precedents'];
  return {
    'commitmentCount': data['commitmentCount'],
    'pendingVerdictCount': data['pendingVerdictCount'],
    'precedentCount': data['precedentCount'],
    'commitments': [
      for (final raw in (commitments is List ? commitments : const []).take(20))
        if (raw is Map)
          {
            'id': raw['id'],
            'title': raw['title'],
            'status': raw['status'],
            'verification': raw['verification'],
            'linkedRuleIds': raw['linkedRuleIds'],
          }
    ],
    'pendingVerdicts': [
      for (final raw in (pending is List ? pending : const []).take(20))
        if (raw is Map)
          {
            'id': raw['id'],
            'commitmentId': raw['commitmentId'],
            'source': raw['source'],
            'evidenceIds': raw['evidenceIds'],
            'createdAtMs': raw['createdAtMs'],
          }
    ],
    'precedents': [
      for (final raw in (precedents is List ? precedents : const []).take(10))
        if (raw is Map)
          {
            'id': raw['id'],
            'commitmentId': raw['commitmentId'],
            'description': raw['description'],
          }
    ],
  };
}

Map<String, Object?> _usageFacts(Map<String, Object?> data) {
  final apps = <(String, int)>[];
  var totalSeconds = 0;
  for (final entry in data.entries) {
    final value = entry.value;
    if (value is Map) {
      final seconds = value['foregroundSeconds'];
      if (seconds is int && seconds >= 0) {
        totalSeconds += seconds;
        apps.add((entry.key, seconds));
      }
    }
  }
  if (apps.isEmpty) {
    return {
      'available': data.isNotEmpty,
      'note': '没有可解析的按应用秒数；不可用状态保持 unavailable',
      'rawKeys': data.keys.take(12).toList(growable: false),
    };
  }
  apps.sort((a, b) => b.$2.compareTo(a.$2));
  return {
    'totalMinutes': (totalSeconds / 60).round(),
    'apps': [
      for (final app in apps.take(12))
        {'package': app.$1, 'minutes': (app.$2 / 60).round()}
    ],
    'note': '今日累计，来自系统 UsageStats；缺失应用不补零',
  };
}

String _encodeFacts(Object? value) {
  final encoded = jsonEncode(value);
  if (encoded.length <= 6000) return encoded;
  return jsonEncode({
    'truncated': true,
    'preview': encoded.substring(0, 6000),
  });
}
