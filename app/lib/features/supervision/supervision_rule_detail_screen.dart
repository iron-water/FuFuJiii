import 'dart:async';

import 'package:flutter/material.dart';
import 'package:mindful/core/enums/item_position.dart';
import 'package:mindful/core/extensions/ext_num.dart';
import 'package:mindful/features/supervision/supervision_api.dart';
import 'package:mindful/features/supervision/supervision_rule_editor.dart';
import 'package:mindful/ui/common/content_section_header.dart';
import 'package:mindful/ui/common/default_list_tile.dart';
import 'package:mindful/ui/common/rounded_container.dart';
import 'package:mindful/ui/common/styled_text.dart';

/// Read-only detail for a single supervision rule.
///
/// Editing and deletion are delegated to the caller through callbacks so this
/// screen never bypasses the supervision bridge's validation, rule versioning
/// or its whole-batch `saveRules` semantics.
class SupervisionRuleDetailScreen extends StatefulWidget {
  const SupervisionRuleDetailScreen({
    super.key,
    required this.rule,
    required this.loadSnapshot,
    required this.saveRules,
    this.applyFeedback,
  });

  /// Builds the screen from a navigation argument, wiring the real
  /// [SupervisionApi]. When [argument] is not a rule the route fails closed
  /// with an explicit message instead of rendering an empty editor.
  static Widget routeFromArgument(Object? argument) {
    if (argument is! SupervisionRule) {
      return const Scaffold(
        body: Center(
          child: Padding(
            padding: EdgeInsets.all(24),
            child: Text('无法打开这条规则：参数缺失或已失效。'),
          ),
        ),
      );
    }
    final api = SupervisionApi();
    return SupervisionRuleDetailScreen(
      rule: argument,
      loadSnapshot: api.getSnapshot,
      saveRules: api.saveRules,
    );
  }

  final SupervisionRule rule;
  final Future<SupervisionSnapshot> Function() loadSnapshot;
  final Future<SupervisionSnapshot> Function(List<SupervisionRule> rules)
      saveRules;
  final Future<SupervisionSnapshot> Function({
    required String operationId,
    required String ruleId,
    required String ruleVersion,
    required String action,
    int? minutes,
  })? applyFeedback;

  @override
  State<SupervisionRuleDetailScreen> createState() =>
      _SupervisionRuleDetailScreenState();
}

class _SupervisionRuleDetailScreenState
    extends State<SupervisionRuleDetailScreen> {
  late SupervisionRule _rule = widget.rule;
  SupervisionSnapshot? _snapshot;
  bool _busy = false;
  String? _error;

  @override
  void initState() {
    super.initState();
    unawaited(_refresh());
  }

  Future<void> _refresh() async {
    if (_busy) return;
    setState(() => _busy = true);
    try {
      final snapshot = await widget.loadSnapshot();
      if (!mounted) return;
      setState(() {
        _snapshot = snapshot;
        // Keep showing the newest version of this rule when it still exists.
        final fresh = snapshot.rules.where((r) => r.id == _rule.id);
        if (fresh.isNotEmpty) _rule = fresh.first;
        _error = null;
      });
    } catch (e) {
      if (!mounted) return;
      setState(() => _error = '刷新失败：$e');
    } finally {
      if (mounted) setState(() => _busy = false);
    }
  }

  SupervisionRuleState? get _state {
    final snapshot = _snapshot;
    if (snapshot == null) return null;
    for (final state in snapshot.ruleStates) {
      if (state.ruleId == _rule.id) return state;
    }
    return null;
  }

  String get _phase {
    final state = _state;
    final now = DateTime.now().millisecondsSinceEpoch;
    if (!_rule.enabled) return '已停用';
    if (_rule.endsAtMs <= now) return '已过期';
    if (_rule.startsAtMs > now) return '尚未开始';
    if (state?.completed == true) return '已完成';
    if (state?.suppressedUntilMs != null && state!.suppressedUntilMs! > now) {
      return '已暂停';
    }
    return '生效中';
  }

  bool get _inWindow {
    final now = DateTime.now().millisecondsSinceEpoch;
    return _rule.enabled && now >= _rule.startsAtMs && now < _rule.endsAtMs;
  }

  String _format(int ms) {
    final value = DateTime.fromMillisecondsSinceEpoch(ms);
    final loc = MaterialLocalizations.of(context);
    return '${loc.formatShortDate(value)} '
        '${loc.formatTimeOfDay(TimeOfDay.fromDateTime(value))}';
  }

  Future<void> _edit() async {
    if (_busy) return;
    setState(() => _busy = true);
    try {
      final latest = await widget.loadSnapshot();
      if (!mounted) return;
      final current = latest.rules.where((r) => r.id == _rule.id);
      if (current.isEmpty) {
        setState(() => _error = '这条规则已不存在，可能已被删除。');
        return;
      }
      final existing = current.first;
      setState(() => _rule = existing);
      final saved = await showDialog<bool>(
        context: context,
        barrierDismissible: false,
        builder: (_) => _EditorHost(
          existing: existing,
          loadSnapshot: widget.loadSnapshot,
          saveRules: widget.saveRules,
          onFailure: (message) {
            if (!mounted) return;
            setState(() => _error = message);
            ScaffoldMessenger.of(context).showSnackBar(
              SnackBar(content: Text(message)),
            );
          },
          onSaved: () async {
            final after = await widget.loadSnapshot();
            if (!mounted) return;
            final fresh = after.rules.where((r) => r.id == existing.id);
            setState(() {
              if (fresh.isNotEmpty) _rule = fresh.first;
              _snapshot = after;
            });
          },
        ),
      );
      if (!mounted) return;
      if (saved == true) {
        await _refresh();
      }
    } catch (e) {
      if (!mounted) return;
      setState(() => _error = '打开编辑失败：$e');
    } finally {
      if (mounted) setState(() => _busy = false);
    }
  }

  Future<void> _delete() async {
    if (_busy) return;
    final confirmed = await showDialog<bool>(
      context: context,
      builder: (context) => AlertDialog(
        title: const Text('删除规则？'),
        content: Text('「${_rule.title}」将从监督规则中移除。'),
        actions: [
          TextButton(
            onPressed: () => Navigator.of(context).pop(false),
            child: const Text('取消'),
          ),
          FilledButton(
            onPressed: () => Navigator.of(context).pop(true),
            child: const Text('删除'),
          ),
        ],
      ),
    );
    if (confirmed != true || !mounted) return;
    setState(() => _busy = true);
    try {
      final latest = await widget.loadSnapshot();
      final remaining =
          latest.rules.where((r) => r.id != _rule.id).toList(growable: false);
      await widget.saveRules(remaining);
      if (!mounted) return;
      Navigator.of(context).pop(true);
    } catch (e) {
      if (!mounted) return;
      setState(() => _error = '删除失败：$e');
    } finally {
      if (mounted) setState(() => _busy = false);
    }
  }

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    final snapshot = _snapshot;
    return Scaffold(
      appBar: AppBar(
        title: Text(_rule.title),
        actions: [
          IconButton(
            tooltip: '编辑规则',
            onPressed: _busy ? null : _edit,
            icon: const Icon(Icons.edit_outlined),
          ),
        ],
      ),
      body: RefreshIndicator(
        onRefresh: _refresh,
        child: ListView(
          physics: const BouncingScrollPhysics(
              parent: AlwaysScrollableScrollPhysics()),
          padding: const EdgeInsets.fromLTRB(16, 8, 16, 32),
          children: [
            if (_error != null)
              RoundedContainer(
                width: double.infinity,
                padding: const EdgeInsets.all(14),
                color: theme.colorScheme.errorContainer,
                alignment: Alignment.centerLeft,
                child: Text(
                  _error!,
                  style: TextStyle(color: theme.colorScheme.onErrorContainer),
                ),
              ),
            _headerCard(theme),
            const ContentSectionHeader(title: '状态说明'),
            _phaseCard(theme),
            if (snapshot != null) ...[
              const ContentSectionHeader(title: '这条规则的记录'),
              ..._records(theme, snapshot),
            ],
            const ContentSectionHeader(title: '规则版本'),
            _versionCard(theme),
            const SizedBox(height: 20),
            DefaultListTile(
              titleText: '删除规则',
              subtitleText: '从监督规则中移除；不影响已有提醒历史',
              leadingIcon: Icons.delete_outline,
              accent: theme.colorScheme.error,
              enabled: !_busy,
              onPressed: _delete,
              position: ItemPosition.fit,
            ),
            const SizedBox(height: 12),
            StyledText(
              '规则的任何字段变化都会生成新的规则版本。'
              '旧版本通知上的按钮不会影响这条规则。',
              isSubtitle: true,
              height: 1.5,
            ),
          ],
        ),
      ),
    );
  }

  Widget _headerCard(ThemeData theme) => RoundedContainer(
        width: double.infinity,
        margin: const EdgeInsets.only(top: 8),
        padding: const EdgeInsets.all(18),
        color: theme.colorScheme.secondaryContainer,
        alignment: Alignment.centerLeft,
        child: DefaultTextStyle.merge(
          style: TextStyle(color: theme.colorScheme.onSecondaryContainer),
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Wrap(
                spacing: 8,
                runSpacing: 8,
                children: [
                  _chip(theme, _phase),
                  _chip(theme, _rule.kind == 'task' ? '任务提醒' : '应用提醒'),
                  if (!_rule.enabled) _chip(theme, '已停用'),
                ],
              ),
              const SizedBox(height: 14),
              Text(
                '${_format(_rule.startsAtMs)}  →  ${_format(_rule.endsAtMs)}',
                style: const TextStyle(fontSize: 15, height: 1.6),
              ),
              const SizedBox(height: 6),
              Text(
                _rule.kind == 'avoidApp' ? '当前应用匹配时提醒' : '进入时段后提醒一次',
                style: TextStyle(
                  fontSize: 13,
                  height: 1.5,
                  color: theme.colorScheme.onSecondaryContainer
                      .withValues(alpha: 0.8),
                ),
              ),
            ],
          ),
        ),
      );

  Widget _chip(ThemeData theme, String label) => Container(
        padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 4),
        decoration: BoxDecoration(
          color: theme.colorScheme.surfaceContainerHighest,
          borderRadius: BorderRadius.circular(8),
        ),
        child: Text(label, style: const TextStyle(fontSize: 11)),
      );

  Widget _phaseCard(ThemeData theme) {
    final state = _state;
    final lines = <String>[
      '监督服务：${_snapshot?.serviceRunning == true ? '运行中' : '未运行'}',
      if (_rule.kind == 'avoidApp' && _rule.packageName.isNotEmpty)
        '目标应用：${_rule.packageName}',
      '冷却时间：${_rule.cooldownMinutes} 分钟',
      if (state?.completed == true) '当前版本已完成提醒',
      if (state?.suppressedUntilMs != null &&
          state!.suppressedUntilMs! > DateTime.now().millisecondsSinceEpoch)
        '暂停至：${_format(state.suppressedUntilMs!)}',
    ];
    return RoundedContainer(
      width: double.infinity,
      padding: const EdgeInsets.all(16),
      color: theme.colorScheme.surfaceContainer,
      alignment: Alignment.centerLeft,
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          for (var i = 0; i < lines.length; i++) ...[
            if (i > 0) 8.vBox,
            StyledText(lines[i], fontSize: 13, height: 1.55),
          ],
          if (!_inWindow) ...[
            10.vBox,
            StyledText(
              '这条规则当前不在生效窗口内。',
              isSubtitle: true,
              height: 1.5,
            ),
          ],
        ],
      ),
    );
  }

  List<Widget> _records(ThemeData theme, SupervisionSnapshot snapshot) {
    final events = snapshot.events.where((e) => e.ruleId == _rule.id);
    final feedback = snapshot.feedback.where((f) => f.ruleId == _rule.id);
    if (events.isEmpty && feedback.isEmpty) {
      return [
        RoundedContainer(
          width: double.infinity,
          padding: const EdgeInsets.all(16),
          color: theme.colorScheme.surfaceContainer,
          alignment: Alignment.centerLeft,
          child: StyledText('这条规则还没有提醒或反馈记录。', isSubtitle: true, height: 1.5),
        ),
      ];
    }
    return [
      if (events.isNotEmpty)
        DefaultListTile(
          titleText: '已发送 ${events.length} 条提醒',
          subtitleText: '最近一条：${_format(events.first.atMs)}',
          leadingIcon: Icons.notifications_active_outlined,
          position: ItemPosition.fit,
        ),
      if (feedback.isNotEmpty)
        DefaultListTile(
          titleText: '${feedback.length} 次反馈操作',
          subtitleText: '最近一次：${feedback.first.action}'
              ' · ${_format(feedback.first.atMs)}',
          leadingIcon: Icons.history_outlined,
          position: ItemPosition.fit,
        ),
    ];
  }

  Widget _versionCard(ThemeData theme) {
    final version = _state?.ruleVersion ?? '尚未分配';
    return RoundedContainer(
      width: double.infinity,
      padding: const EdgeInsets.all(16),
      color: theme.colorScheme.surfaceContainer,
      alignment: Alignment.centerLeft,
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          SelectableText(
            version,
            style: TextStyle(
              fontFamily: 'monospace',
              fontSize: 12,
              color: theme.colorScheme.onSurfaceVariant,
            ),
          ),
          8.vBox,
          StyledText(
            '这是原生持久化的版本标识，界面不把它当作可编辑内容。',
            isSubtitle: true,
            height: 1.5,
          ),
        ],
      ),
    );
  }
}

/// Thin host that reuses [SupervisionRuleEditor]'s whole-batch save contract
/// without duplicating its validation.
class _EditorHost extends StatelessWidget {
  const _EditorHost({
    required this.existing,
    required this.loadSnapshot,
    required this.saveRules,
    required this.onSaved,
    required this.onFailure,
  });

  final SupervisionRule existing;
  final Future<SupervisionSnapshot> Function() loadSnapshot;
  final Future<SupervisionSnapshot> Function(List<SupervisionRule> rules)
      saveRules;
  final Future<void> Function() onSaved;

  /// Receives a user-facing message when the save path fails.
  final void Function(String message) onFailure;

  @override
  Widget build(BuildContext context) {
    return SupervisionRuleEditor(
      existing: existing,
      onSave: (rule) async {
        try {
          // `saveRules` replaces the entire rule list natively, so merge the
          // edited rule into a freshly-read snapshot. Writing only the edited
          // rule would silently delete every other rule.
          final latest = await loadSnapshot();
          final rules = [...latest.rules];
          final index = rules.indexWhere((item) => item.id == rule.id);
          if (index < 0) {
            rules.add(rule);
          } else {
            rules[index] = rule;
          }
          await saveRules(rules);
          await onSaved();
          // The editor itself does not dismiss: the original supervision
          // screen popped the dialog from its own onSave. Close it here too,
          // otherwise a successful save leaves the modal open and the detail
          // screen stuck in its busy state.
          if (context.mounted) {
            Navigator.of(context).pop(true);
          }
          return true;
        } catch (e) {
          // A blank `false` leaves the dialog open with no explanation and
          // hides the case where the write succeeded but the follow-up read
          // failed. Surface it and keep the editor open for a retry.
          onFailure('保存失败：$e');
          return false;
        }
      },
    );
  }
}
