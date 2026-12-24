import 'package:flutter/material.dart';
import 'package:mindful/features/local_context/local_context_summary.dart';

/// Standalone card rendering a pre-built [LocalContextSummary].
///
/// The card only displays the supplied summary. The wiring owner passes
/// `buildLocalContextSummary(snapshot, nowMs)`; the widget itself performs
/// no reads, polling, permissions, or timers.
class LocalContextSummaryCard extends StatelessWidget {
  const LocalContextSummaryCard({super.key, required this.summary});

  final LocalContextSummary summary;

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    final supervisionState = summary.supervisionEnabled
        ? (summary.serviceRunning ? '监督已启用，服务运行中' : '监督已启用，服务未运行')
        : '监督未启用';
    return Card(
      child: Padding(
        padding: const EdgeInsets.all(16),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Text('本地近期上下文', style: theme.textTheme.titleMedium),
            const SizedBox(height: 4),
            Text(supervisionState, style: theme.textTheme.bodySmall),
            const Divider(height: 20),
            Text(
              '规则 ${summary.ruleCount} 条 · 当前生效 ${summary.activeRuleCount} 条',
            ),
            const SizedBox(height: 4),
            Text(
              '保留记录：提醒 ${summary.eventCount} 条 · '
              '操作 ${summary.feedbackCount} 条 · '
              '观察 ${summary.observationCount} 条 · '
              '会话 ${summary.sessionCount} 个',
              style: theme.textTheme.bodySmall,
            ),
            if (summary.observationCount > 0) ...[
              const SizedBox(height: 4),
              Text(
                '观察分类：前台 ${summary.observationKinds.foreground} · '
                '未知 ${summary.observationKinds.unknown} · '
                '熄屏 ${summary.observationKinds.screenOff} · '
                '启动 ${summary.observationKinds.serviceStarted} · '
                '停止 ${summary.observationKinds.serviceStopped}'
                '${summary.observationKinds.other > 0 ? ' · 其他 ${summary.observationKinds.other}' : ''}',
                style: theme.textTheme.bodySmall,
              ),
            ],
            if (summary.rules.isNotEmpty) ...[
              const Divider(height: 20),
              for (final rule in summary.rules) _ruleLine(context, rule),
            ],
            const Divider(height: 20),
            Text(
              '计数为当前保留记录，不代表全天总量或真实使用时长；'
              '观察约每 5 秒抽样、最多保留 200 条；'
              '未知不等于未使用，系统终止可能没有停止记录；'
              '本地时间回拨不会重排记录；摘要不包含聊天或截图。',
              style: theme.textTheme.bodySmall,
            ),
          ],
        ),
      ),
    );
  }

  Widget _ruleLine(BuildContext context, LocalContextRuleSummary item) {
    return Padding(
      padding: const EdgeInsets.symmetric(vertical: 2),
      child: Row(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Icon(
            item.rule.kind == 'task' ? Icons.task_alt : Icons.app_blocking,
            size: 18,
          ),
          const SizedBox(width: 8),
          Expanded(
            child: Text(
              '${item.rule.title} · ${_ruleStatus(context, item)}',
              style: Theme.of(context).textTheme.bodySmall,
            ),
          ),
        ],
      ),
    );
  }

  String _ruleStatus(BuildContext context, LocalContextRuleSummary item) {
    final rule = item.rule;
    if (!rule.enabled) return '规则已停用';
    switch (item.phase) {
      case LocalContextRulePhase.notStarted:
        return '尚未开始';
      case LocalContextRulePhase.ended:
        return '已结束';
      case LocalContextRulePhase.inWindow:
        break;
    }
    // Global gate: a configured rule in its window is not executing while
    // supervision is disabled or the service is stopped.
    if (!summary.supervisionEnabled) return '监督未启用';
    if (!summary.serviceRunning) return '服务未运行';
    final state = item.currentState;
    if (state == null) return '时段内，等待原生状态';
    if (item.completed) return '任务已完成';
    final until = item.suppressedUntilMs;
    if (until != null && until > summary.nowMs) {
      return '暂停至 ${_dateTime(context, until)}';
    }
    return '当前生效';
  }

  String _dateTime(BuildContext context, int ms) {
    final date = DateTime.fromMillisecondsSinceEpoch(ms);
    final localizations = MaterialLocalizations.of(context);
    return '${localizations.formatShortDate(date)} '
        '${localizations.formatTimeOfDay(TimeOfDay.fromDateTime(date))}';
  }
}
