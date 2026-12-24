import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:mindful/config/navigation/app_routes.dart';
import 'package:mindful/features/local_context/local_context_summary.dart';
import 'package:mindful/features/local_context/local_context_summary_card.dart';
import 'package:mindful/features/supervision/supervision_api.dart';
import 'package:mindful/features/supervision/supervision_rule_detail_screen.dart';
import 'package:mindful/features/supervision/supervision_rule_editor.dart';

/// Local rule supervision controls. The navigation owner supplies this const entry.
class SupervisionScreen extends StatefulWidget {
  const SupervisionScreen({super.key, this.api});

  final SupervisionApi? api;

  @override
  State<SupervisionScreen> createState() => _SupervisionScreenState();
}

class _SupervisionScreenState extends State<SupervisionScreen>
    with WidgetsBindingObserver {
  late final SupervisionApi _api = widget.api ?? SupervisionApi();
  SupervisionSnapshot? _snapshot;
  bool _loading = true;
  bool _busy = false;
  bool _appIsResumed = true;
  int _stateGeneration = 0;
  int _latestReadRequest = 0;
  Timer? _pollTimer;
  String? _loadError;

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addObserver(this);
    _load();
    _startPolling();
  }

  @override
  void dispose() {
    WidgetsBinding.instance.removeObserver(this);
    _pollTimer?.cancel();
    super.dispose();
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    _appIsResumed = state == AppLifecycleState.resumed;
    if (_appIsResumed) {
      _startPolling();
      _load();
    } else {
      _pollTimer?.cancel();
      _pollTimer = null;
    }
  }

  void _startPolling() {
    _pollTimer?.cancel();
    _pollTimer = Timer.periodic(const Duration(seconds: 5), (_) => _poll());
  }

  void _poll() {
    if (!_appIsResumed ||
        !mounted ||
        ModalRoute.of(context)?.isCurrent == false) {
      return;
    }
    // Do not poll over a user initiated refresh, write, or editor/confirmation route.
    if (_busy || _loading) return;
    _load(showLoading: false);
  }

  Future<void> _load({bool showLoading = true}) async {
    if (_busy) return;
    final request = ++_latestReadRequest;
    final generation = _stateGeneration;
    if (showLoading) {
      setState(() {
        _loading = true;
        _loadError = null;
      });
    }
    try {
      final fresh = await _api.getSnapshot();
      if (!mounted) return;
      if (request == _latestReadRequest && generation == _stateGeneration) {
        setState(() {
          _snapshot = fresh;
          _loading = false;
          _loadError = null;
        });
      }
    } catch (error) {
      if (!mounted) return;
      if (request == _latestReadRequest && generation == _stateGeneration) {
        setState(() {
          _loading = false;
          _loadError = _errorText(error);
        });
      }
    }
  }

  Future<bool> _save(List<SupervisionRule> rules) async {
    if (_busy || _loading || _snapshot == null) return false;
    _invalidateReads();
    setState(() => _busy = true);
    try {
      final fresh = await _api.saveRules(rules);
      if (!mounted) return false;
      setState(() {
        _snapshot = fresh;
        _busy = false;
      });
      return true;
    } catch (error) {
      if (!mounted) return false;
      setState(() => _busy = false);
      _showError(error);
      return false;
    }
  }

  Future<void> _setEnabled(bool enabled) async {
    if (_busy || _loading) return;
    _invalidateReads();
    setState(() => _busy = true);
    try {
      final fresh = await _api.setEnabled(enabled);
      if (!mounted) return;
      setState(() {
        _snapshot = fresh;
        _busy = false;
      });
    } catch (error) {
      if (!mounted) return;
      setState(() => _busy = false);
      _showError(error);
    }
  }

  Future<void> _permissionAction(Future<void> Function() action) async {
    if (_busy || _loading) return;
    _invalidateReads();
    setState(() => _busy = true);
    try {
      await action();
      if (!mounted) return;
      setState(() => _busy = false);
      // Settings/permission UI can change app state; refresh now and again on resume.
      await _load();
    } catch (error) {
      if (!mounted) return;
      setState(() => _busy = false);
      _showError(error);
    }
  }

  Future<void> _applyFeedback(
    SupervisionRule rule,
    SupervisionRuleState ruleState,
    String action, {
    int? minutes,
  }) async {
    if (_busy ||
        _loading ||
        !rule.enabled ||
        rule.endsAtMs <= DateTime.now().millisecondsSinceEpoch) {
      return;
    }
    _invalidateReads();
    setState(() => _busy = true);
    try {
      final fresh = await _api.applyFeedback(
        operationId: createFeedbackOperationId(),
        ruleId: rule.id,
        ruleVersion: ruleState.ruleVersion,
        action: action,
        minutes: minutes,
      );
      if (!mounted) return;
      setState(() {
        _snapshot = fresh;
        _busy = false;
      });
    } catch (error) {
      if (!mounted) return;
      setState(() => _busy = false);
      _showError(error);
    }
  }

  Future<int?> _chooseFeedbackMinutes(String action) => showDialog<int>(
        context: context,
        builder: (context) => SimpleDialog(
          title: Text(action == 'snooze' ? '延期多长时间？' : '放行多长时间？'),
          children: [
            for (final minutes in [10, 30, 60, 120, 1440])
              SimpleDialogOption(
                onPressed: () => Navigator.pop(context, minutes),
                child: Text(minutes == 10 ? '10 分钟（默认）' : '$minutes 分钟'),
              ),
          ],
        ),
      );

  SupervisionRuleState? _ruleStateFor(
    SupervisionSnapshot snapshot,
    SupervisionRule rule,
  ) {
    for (final state in snapshot.ruleStates) {
      if (state.ruleId == rule.id) return state;
    }
    return null;
  }

  String _ruleFeedbackStatus(
    SupervisionRule rule,
    SupervisionRuleState? state,
  ) {
    final now = DateTime.now().millisecondsSinceEpoch;
    if (!rule.enabled) return '规则已停用';
    if (rule.endsAtMs <= now) return '规则已结束';
    if (rule.startsAtMs > now) return '尚未开始';
    if (state == null || state.ruleVersion.isEmpty) return '等待原生状态';
    if (rule.kind == 'task' && state.completed) return '任务已完成';
    final until = state.suppressedUntilMs;
    if (until != null && until > now) {
      return '暂停至 ${_dateTime(until)}';
    }
    return '当前生效';
  }

  void _invalidateReads() {
    _stateGeneration++;
    _latestReadRequest++;
    _loading = false;
  }

  void _showError(Object error) {
    ScaffoldMessenger.of(context)
        .showSnackBar(SnackBar(content: Text(_errorText(error))));
  }

  Future<void> _editRule([SupervisionRule? existing]) async {
    if (_snapshot == null || _busy || _loading) return;
    await showDialog<void>(
      context: context,
      builder: (dialogContext) => SupervisionRuleEditor(
        existing: existing,
        onSave: (rule) async {
          final latest = _snapshot;
          if (latest == null) return false;
          final rules = [...latest.rules];
          final index = rules.indexWhere((item) => item.id == rule.id);
          if (index < 0) {
            rules.add(rule);
          } else {
            rules[index] = rule;
          }
          final saved = await _save(rules);
          if (saved && dialogContext.mounted) {
            Navigator.of(dialogContext).pop();
          }
          return saved;
        },
      ),
    );
  }

  Future<void> _deleteRule(SupervisionRule rule) async {
    if (_snapshot == null || _busy || _loading) return;
    final confirmed = await showDialog<bool>(
      context: context,
      builder: (context) => AlertDialog(
        title: const Text('删除规则？'),
        content: Text('“${rule.title}”将从监督规则中移除。'),
        actions: [
          TextButton(
            onPressed: () => Navigator.pop(context, false),
            child: const Text('取消'),
          ),
          FilledButton(
            onPressed: () => Navigator.pop(context, true),
            child: const Text('删除'),
          ),
        ],
      ),
    );
    if (confirmed == true && mounted) {
      final latest = _snapshot;
      if (latest != null) {
        await _save(latest.rules.where((item) => item.id != rule.id).toList());
      }
    }
  }

  @override
  Widget build(BuildContext context) {
    final snapshot = _snapshot;
    return Scaffold(
      appBar: AppBar(
        title: const Text('本地监督'),
        actions: [
          IconButton(
            tooltip: 'Shizuku 权限',
            onPressed: _busy || _loading
                ? null
                : () => Navigator.of(context).pushNamed(AppRoutes.shizukuPath),
            icon: const Icon(Icons.admin_panel_settings_outlined),
          ),
          IconButton(
            tooltip: '通知回复',
            onPressed: _busy || _loading
                ? null
                : () => Navigator.of(context)
                    .pushNamed(AppRoutes.notificationRepliesPath),
            icon: const Icon(Icons.inbox_outlined),
          ),
          IconButton(
            tooltip: 'AI 近期复盘',
            onPressed: _busy || _loading
                ? null
                : () => Navigator.of(context).pushNamed(AppRoutes.aiReviewPath),
            icon: const Icon(Icons.insights_outlined),
          ),
          IconButton(
            tooltip: '重新加载',
            onPressed: _busy || _loading ? null : _load,
            icon: const Icon(Icons.refresh),
          ),
        ],
      ),
      floatingActionButton: snapshot == null
          ? null
          : FloatingActionButton.extended(
              onPressed: _busy || _loading ? null : () => _editRule(),
              icon: const Icon(Icons.add),
              label: const Text('添加规则'),
            ),
      body: _loading && snapshot == null
          ? const Center(child: CircularProgressIndicator())
          : snapshot == null
              ? _loadFailure()
              : _content(snapshot),
    );
  }

  Widget _loadFailure() => Center(
        child: Padding(
          padding: const EdgeInsets.all(24),
          child: Column(
            mainAxisSize: MainAxisSize.min,
            children: [
              const Icon(Icons.cloud_off_outlined, size: 40),
              const SizedBox(height: 12),
              Text(_loadError ?? '无法读取监督状态。'),
              const SizedBox(height: 12),
              FilledButton(onPressed: _load, child: const Text('重试')),
            ],
          ),
        ),
      );

  Widget _content(SupervisionSnapshot snapshot) {
    final observed = snapshot.lastObservedPackage;
    return RefreshIndicator(
      onRefresh: _load,
      child: ListView(
        padding: const EdgeInsets.fromLTRB(16, 8, 16, 100),
        children: [
          if (_loadError != null)
            Card(
              color: Theme.of(context).colorScheme.errorContainer,
              child: ListTile(
                leading: const Icon(Icons.error_outline),
                title: Text('刷新失败：$_loadError'),
              ),
            ),
          Card(
            child: SwitchListTile.adaptive(
              title: const Text('启用监督'),
              subtitle: Text(
                snapshot.serviceRunning
                    ? '后台监督服务正在运行'
                    : snapshot.enabled
                        ? '已开启配置，服务当前未运行'
                        : '监督服务已停止',
              ),
              value: snapshot.enabled,
              onChanged: _busy || _loading ? null : _setEnabled,
              secondary: const Icon(Icons.shield_outlined),
            ),
          ),
          const SizedBox(height: 8),
          _sectionTitle(context, '所需权限'),
          Card(
            child: Column(
              children: [
                ListTile(
                  leading: Icon(
                    snapshot.usageAccess
                        ? Icons.check_circle
                        : Icons.warning_amber,
                  ),
                  title: const Text('使用情况访问'),
                  subtitle: Text(snapshot.usageAccess ? '已授权' : '未授权，无法观察前台应用'),
                  trailing: snapshot.usageAccess
                      ? null
                      : TextButton(
                          onPressed: _busy
                              ? null
                              : () => _permissionAction(_api.openUsageAccess),
                          child: const Text('打开设置'),
                        ),
                ),
                const Divider(height: 1, indent: 56),
                ListTile(
                  leading: Icon(
                    snapshot.notificationsAllowed
                        ? Icons.notifications_active_outlined
                        : Icons.notifications_off_outlined,
                  ),
                  title: const Text('通知权限'),
                  subtitle: Text(
                    snapshot.notificationsAllowed ? '已允许' : '未允许，提醒可能无法送达',
                  ),
                  trailing: snapshot.notificationsAllowed
                      ? null
                      : TextButton(
                          onPressed: _busy
                              ? null
                              : () => _permissionAction(
                                    _api.requestNotifications,
                                  ),
                          child: const Text('请求权限'),
                        ),
                ),
              ],
            ),
          ),
          const SizedBox(height: 8),
          _sectionTitle(context, '当前观察'),
          Card(
            child: ListTile(
              leading: const Icon(Icons.visibility_outlined),
              title: Text(observed ?? '暂无观察结果'),
              subtitle: Text(
                snapshot.lastObservedAtMs == null
                    ? '启动或权限状态未知时会保持为空'
                    : '最近观察：${_dateTime(snapshot.lastObservedAtMs!)}',
              ),
            ),
          ),
          const SizedBox(height: 8),
          LocalContextSummaryCard(
            summary: buildLocalContextSummary(
              snapshot,
              DateTime.now().millisecondsSinceEpoch,
            ),
          ),
          const SizedBox(height: 8),
          _sectionTitle(context, '规则 (${snapshot.rules.length})'),
          if (snapshot.rules.isEmpty)
            const Card(
              child: Padding(
                padding: EdgeInsets.all(18),
                child: Text('还没有规则。添加任务提醒或应用使用提醒。'),
              ),
            )
          else
            ...snapshot.rules.map(_ruleTile),
          const SizedBox(height: 8),
          _sectionTitle(context, '最近通知'),
          if (snapshot.events.isEmpty)
            const Card(
              child: Padding(
                padding: EdgeInsets.all(18),
                child: Text('尚无已发送的监督提醒。'),
              ),
            )
          else
            ...snapshot.events.map(_eventTile),
          const SizedBox(height: 8),
          _sectionTitle(context, '观察时间线'),
          Card(
            child: Padding(
              padding: const EdgeInsets.all(16),
              child: Text(
                '约每 5 秒抽样记录一次前台状态变化，不记录正文或使用时长；'
                '未知、熄屏或服务停止的记录可能出现，'
                '服务被系统终止时记录可能中断。',
                style: Theme.of(context).textTheme.bodySmall,
              ),
            ),
          ),
          if (snapshot.observations.isEmpty)
            const Card(
              child: Padding(
                padding: EdgeInsets.all(18),
                child: Text('尚无观察记录。启用监督后才会开始记录。'),
              ),
            )
          else
            ...snapshot.observations.map(_observationTile),
          const SizedBox(height: 8),
          _sectionTitle(context, '操作记录'),
          if (snapshot.feedback.isEmpty)
            const Card(
              child: Padding(
                padding: EdgeInsets.all(18),
                child: Text('尚无反馈操作记录。'),
              ),
            )
          else
            ...snapshot.feedback.map(_feedbackTile),
          const SizedBox(height: 8),
          Card(
            child: Padding(
              padding: const EdgeInsets.all(16),
              child: Text(
                snapshot.error == null
                    ? '本地规则模式 · 不包含 AI 判断或强制屏蔽。'
                    : '服务状态：${_statusMessage(snapshot.error!)}\n本地规则模式 · 不包含 AI 判断或强制屏蔽。',
                style: Theme.of(context).textTheme.bodySmall,
              ),
            ),
          ),
        ],
      ),
    );
  }

  Widget _ruleTile(SupervisionRule rule) {
    final snapshot = _snapshot;
    final state = snapshot == null ? null : _ruleStateFor(snapshot, rule);
    final canFeedback = rule.enabled &&
        rule.endsAtMs > DateTime.now().millisecondsSinceEpoch &&
        state != null &&
        state.ruleVersion.isNotEmpty;
    final actions = <PopupMenuEntry<String>>[
      const PopupMenuItem(value: 'detail', child: Text('查看详情')),
      PopupMenuItem(
        value: 'toggle',
        child: Text(rule.enabled ? '停用规则' : '启用规则'),
      ),
      const PopupMenuItem(value: 'edit', child: Text('编辑')),
      const PopupMenuItem(value: 'delete', child: Text('删除')),
      if (canFeedback) ...[
        const PopupMenuDivider(),
        if (rule.kind == 'task' && state.completed)
          const PopupMenuItem(value: 'resume', child: Text('恢复提醒'))
        else if (rule.kind == 'task') ...[
          const PopupMenuItem(value: 'complete', child: Text('完成任务')),
          const PopupMenuItem(value: 'snooze', child: Text('延期提醒')),
          const PopupMenuItem(value: 'resume', child: Text('恢复提醒')),
        ] else
          const PopupMenuItem(value: 'allow', child: Text('临时放行')),
        if (rule.kind != 'task')
          const PopupMenuItem(value: 'resume', child: Text('恢复提醒')),
      ],
    ];

    return Card(
      child: ListTile(
        leading: Icon(
          rule.kind == 'task' ? Icons.task_alt : Icons.app_blocking,
        ),
        title: Text(rule.title),
        subtitle: Text(
          '${rule.enabled ? '已启用' : '已停用'} · ${rule.kind == 'task' ? '任务提醒' : '应用使用提醒'}${rule.packageName.isEmpty ? '' : ' · ${rule.packageName}'}\n'
          '${_dateTime(rule.startsAtMs)} – ${_dateTime(rule.endsAtMs)} · 冷却 ${rule.cooldownMinutes} 分钟\n'
          '${_ruleFeedbackStatus(rule, state)}',
        ),
        isThreeLine: true,
        trailing: PopupMenuButton<String>(
          enabled: !_busy && !_loading,
          onSelected: (action) async {
            if (action == 'detail') {
              await Navigator.of(context).push<void>(
                MaterialPageRoute<void>(
                  builder: (_) => SupervisionRuleDetailScreen(
                    rule: rule,
                    loadSnapshot: _api.getSnapshot,
                    saveRules: _api.saveRules,
                  ),
                ),
              );
              if (mounted) await _load(showLoading: false);
              return;
            }
            if (action == 'edit') _editRule(rule);
            if (action == 'toggle') {
              final latest = _snapshot;
              if (latest == null || _loading) return;
              _save(
                latest.rules
                    .map(
                      (item) => item.id == rule.id
                          ? SupervisionRule(
                              id: item.id,
                              title: item.title,
                              kind: item.kind,
                              packageName: item.packageName,
                              startsAtMs: item.startsAtMs,
                              endsAtMs: item.endsAtMs,
                              enabled: !item.enabled,
                              cooldownMinutes: item.cooldownMinutes,
                            )
                          : item,
                    )
                    .toList(),
              );
            }
            if (action == 'delete') _deleteRule(rule);
            if (state != null && action == 'complete') {
              _applyFeedback(rule, state, 'complete');
            }
            if (state != null && (action == 'snooze' || action == 'allow')) {
              _chooseFeedbackMinutes(action).then((minutes) {
                if (minutes != null && mounted) {
                  _applyFeedback(rule, state, action, minutes: minutes);
                }
              });
            }
            if (state != null && action == 'resume') {
              _applyFeedback(rule, state, 'resume');
            }
          },
          itemBuilder: (context) => actions,
        ),
      ),
    );
  }

  Widget _eventTile(SupervisionEvent event) => Card(
        child: ListTile(
          leading: const Icon(Icons.notifications_none),
          title: Text(event.title),
          subtitle: Text(
            '${event.message}\n${_dateTime(event.atMs)}${event.packageName.isEmpty ? '' : ' · ${event.packageName}'}',
          ),
          isThreeLine: true,
        ),
      );

  Widget _observationTile(SupervisionObservation observation) {
    final kind = switch (observation.kind) {
      'foreground' => '前台应用',
      'unknown' => '无法确定前台应用',
      'screenOff' => '熄屏/锁屏',
      'serviceStarted' => '监督服务已启动',
      'serviceStopped' => '监督服务已停止',
      _ => observation.kind,
    };
    final reason = switch (observation.reason) {
      'usage_event' => '使用情况事件',
      'foreground_unknown' => '无法读取前台应用',
      'screen_off' => '屏幕已关闭',
      'keyguard_locked' => '锁屏未解锁',
      'query_unavailable' => '查询不可用',
      'service_started' => '服务启动',
      'service_disabled' => '监督已停用',
      'permission_revoked' => '权限被撤销',
      'service_destroyed' => '服务已被销毁',
      _ => observation.reason,
    };
    final package = observation.packageName;
    return Card(
      child: ListTile(
        leading: const Icon(Icons.timeline),
        title: Text(
          package == null || package.isEmpty ? kind : '$kind · $package',
        ),
        subtitle: Text('${_dateTime(observation.atMs)} · $reason'),
      ),
    );
  }

  Widget _feedbackTile(SupervisionFeedback feedback) {
    final action = switch (feedback.action) {
      'complete' => '完成任务',
      'snooze' => '延期提醒',
      'allow' => '临时放行',
      'resume' => '恢复提醒',
      _ => feedback.action,
    };
    final until = feedback.untilMs;
    return Card(
      child: ListTile(
        leading: const Icon(Icons.history),
        title: Text('$action · ${feedback.ruleId}'),
        subtitle: Text(
          '${_dateTime(feedback.atMs)}'
          '${until == null ? '' : ' · 至 ${_dateTime(until)}'}'
          '\n操作 ID：${feedback.operationId}',
        ),
      ),
    );
  }

  Widget _sectionTitle(BuildContext context, String text) => Padding(
        padding: const EdgeInsets.fromLTRB(4, 12, 4, 4),
        child: Text(text, style: Theme.of(context).textTheme.titleMedium),
      );

  String _dateTime(int ms) {
    final date = DateTime.fromMillisecondsSinceEpoch(ms);
    final localizations = MaterialLocalizations.of(context);
    return '${localizations.formatShortDate(date)} '
        '${localizations.formatTimeOfDay(TimeOfDay.fromDateTime(date))}';
  }

  String _errorText(Object error) {
    if (error is PlatformException) {
      final message = error.message;
      if (message?.isNotEmpty == true) {
        final translated = _statusMessage(message!);
        if (translated != message) return translated;
        return message;
      }
      final translated = _statusMessage(error.code);
      if (translated != error.code) return translated;
    }
    return '操作失败：$error';
  }

  String _statusMessage(String message) => switch (message) {
        'usage_access_required' => '请先授权使用情况访问。',
        'notifications_required' => '请先允许监督提醒通知。',
        'usage_access_revoked' => '使用情况访问权限已撤销，监督已停止。',
        'notifications_revoked' => '通知权限已关闭，监督已停止。',
        'reminder_channel_disabled' => '监督提醒频道已关闭，请打开通知设置恢复。',
        'reminder_post_failed' => '本次提醒未能发送，请检查通知设置。',
        'service_start_failed' => '后台监督未能启动，请重试。',
        'supervision_runtime_error' => '后台监督已中断，请重新启用。',
        'rule_expired' => '此规则已结束，无法应用反馈。',
        'stale_rule' => '规则已更新，请刷新状态后重试。',
        'operation_conflict' => '反馈请求标识冲突，请重试。',
        'storage_error' => '反馈状态未能保存，请稍后重试。',
        _ => message,
      };
}
