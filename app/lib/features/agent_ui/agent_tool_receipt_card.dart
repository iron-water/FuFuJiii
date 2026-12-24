import 'dart:convert';
import 'package:flutter/material.dart';
import 'package:mindful/core/extensions/ext_num.dart';
import 'package:mindful/features/agent_core/agent_models.dart';
import 'package:mindful/ui/common/styled_text.dart';
import 'agent_theme.dart';

/// Displays a clear, honest tool activity receipt in the conversation.
///
/// Highlights the exact status (never renders `proposed` as "已完成").
/// Expandable to inspect bounded local-only data returned by the native port.
class AgentToolReceiptCard extends StatefulWidget {
  const AgentToolReceiptCard({
    super.key,
    required this.result,
  });

  final AgentToolResult result;

  @override
  State<AgentToolReceiptCard> createState() => _AgentToolReceiptCardState();
}

class _AgentToolReceiptCardState extends State<AgentToolReceiptCard> {
  bool _expanded = false;

  @override
  Widget build(BuildContext context) {
    final result = widget.result;
    final theme = Theme.of(context);

    final (statusLabel, statusColor, statusBg) = _statusStyle(result.status);
    final timeStr = _formatTime(result.atMs);
    final humanName = _humanToolName(result.toolName);
    final detailData = Map<String, Object?>.from(result.localOnlyData)
      ..remove('confirmationToken');
    final hasDetails = detailData.isNotEmpty;

    return Container(
      margin: const EdgeInsets.symmetric(vertical: 6.0),
      decoration: AgentTheme.cardDecoration(
        context,
        borderColor: result.status == AgentToolStatus.proposed
            ? AgentTheme.amberWarning.withValues(alpha: 0.6)
            : null,
      ),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          // Header bar
          Padding(
            padding: const EdgeInsets.fromLTRB(14, 12, 14, 10),
            child: Row(
              children: [
                Container(
                  padding: const EdgeInsets.all(6),
                  decoration: BoxDecoration(
                    color: statusBg,
                    borderRadius: BorderRadius.circular(8),
                  ),
                  child: Icon(
                    _statusIcon(result.status),
                    size: 15,
                    color: statusColor,
                  ),
                ),
                10.hBox,
                Expanded(
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Text(
                        humanName,
                        style: const TextStyle(
                          fontSize: 13.5,
                          fontWeight: FontWeight.w600,
                        ),
                      ),
                      2.vBox,
                      Text(
                        result.toolName,
                        style: TextStyle(
                          fontFamily: 'monospace',
                          fontSize: 11,
                          color: theme.colorScheme.onSurfaceVariant
                              .withValues(alpha: 0.75),
                        ),
                      ),
                    ],
                  ),
                ),
                8.hBox,
                Container(
                  padding:
                      const EdgeInsets.symmetric(horizontal: 8, vertical: 3),
                  decoration: BoxDecoration(
                    color: statusBg,
                    borderRadius: BorderRadius.circular(6),
                  ),
                  child: Text(
                    statusLabel,
                    style: TextStyle(
                      fontSize: 11,
                      fontWeight: FontWeight.w600,
                      color: statusColor,
                    ),
                  ),
                ),
              ],
            ),
          ),

          // Summary text
          Padding(
            padding: const EdgeInsets.symmetric(horizontal: 14),
            child: StyledText(
              result.summary,
              fontSize: 13,
              height: 1.5,
            ),
          ),

          // Footer / details trigger
          Padding(
            padding: const EdgeInsets.fromLTRB(14, 8, 14, 10),
            child: Row(
              children: [
                Text(
                  timeStr,
                  style: TextStyle(
                    fontSize: 11,
                    color: theme.colorScheme.onSurfaceVariant
                        .withValues(alpha: 0.6),
                  ),
                ),
                const Spacer(),
                if (hasDetails)
                  InkWell(
                    onTap: () => setState(() => _expanded = !_expanded),
                    borderRadius: BorderRadius.circular(6),
                    child: Padding(
                      padding: const EdgeInsets.symmetric(
                          horizontal: 6, vertical: 2),
                      child: Row(
                        mainAxisSize: MainAxisSize.min,
                        children: [
                          Text(
                            _expanded ? '收起详情' : '展开数据',
                            style: TextStyle(
                              fontSize: 11.5,
                              color: theme.colorScheme.primary,
                              fontWeight: FontWeight.w500,
                            ),
                          ),
                          Icon(
                            _expanded
                                ? Icons.keyboard_arrow_up
                                : Icons.keyboard_arrow_down,
                            size: 16,
                            color: theme.colorScheme.primary,
                          ),
                        ],
                      ),
                    ),
                  ),
              ],
            ),
          ),

          // Expanded local-only data viewer
          if (_expanded && hasDetails)
            Container(
              margin: const EdgeInsets.fromLTRB(10, 0, 10, 10),
              padding: const EdgeInsets.all(12),
              decoration: BoxDecoration(
                color: theme.brightness == Brightness.dark
                    ? Colors.black.withValues(alpha: 0.4)
                    : theme.colorScheme.surfaceContainerHighest,
                borderRadius: BorderRadius.circular(10),
              ),
              child: SelectableText(
                _prettyJson(detailData),
                style: TextStyle(
                  fontFamily: 'monospace',
                  fontSize: 11.5,
                  height: 1.5,
                  color: theme.colorScheme.onSurfaceVariant,
                ),
              ),
            ),
        ],
      ),
    );
  }

  (String, Color, Color) _statusStyle(AgentToolStatus status) =>
      switch (status) {
        AgentToolStatus.completed => (
            '已完成',
            AgentTheme.cyanAccent,
            AgentTheme.cyanGlow,
          ),
        AgentToolStatus.proposed => (
            '待确认',
            AgentTheme.amberWarning,
            AgentTheme.amberGlow,
          ),
        AgentToolStatus.rejected => (
            '已取消',
            Colors.grey,
            Colors.grey.withValues(alpha: 0.15),
          ),
        AgentToolStatus.expired => (
            '已过期',
            Colors.grey,
            Colors.grey.withValues(alpha: 0.15),
          ),
        AgentToolStatus.stale => (
            '已失效',
            Colors.grey,
            Colors.grey.withValues(alpha: 0.15),
          ),
        AgentToolStatus.unavailable => (
            '不可用',
            AgentTheme.coralDanger,
            AgentTheme.coralDanger.withValues(alpha: 0.15),
          ),
        AgentToolStatus.failed => (
            '失败',
            AgentTheme.coralDanger,
            AgentTheme.coralDanger.withValues(alpha: 0.15),
          ),
        AgentToolStatus.pending => (
            '进行中',
            AgentTheme.indigoAccent,
            AgentTheme.indigoAccent.withValues(alpha: 0.15),
          ),
      };

  IconData _statusIcon(AgentToolStatus status) => switch (status) {
        AgentToolStatus.completed => Icons.check_circle_outline,
        AgentToolStatus.proposed => Icons.hourglass_top_outlined,
        AgentToolStatus.rejected => Icons.cancel_outlined,
        AgentToolStatus.expired => Icons.timer_off_outlined,
        AgentToolStatus.stale => Icons.history_toggle_off,
        AgentToolStatus.unavailable => Icons.link_off,
        AgentToolStatus.failed => Icons.error_outline,
        AgentToolStatus.pending => Icons.refresh,
      };

  String _formatTime(int ms) {
    final date = DateTime.fromMillisecondsSinceEpoch(ms).toLocal();
    return '${date.hour.toString().padLeft(2, '0')}:'
        '${date.minute.toString().padLeft(2, '0')}:'
        '${date.second.toString().padLeft(2, '0')}';
  }

  String _humanToolName(String name) => switch (name) {
        'device.status' => '查询设备状态',
        'device.shizuku_status' => '检查 Shizuku 权限',
        'supervision.snapshot' => '读取监督快照',
        'supervision.prepare_rules' => '起草监督规则',
        'supervision.commit_draft' => '写入监督规则',
        'supervision.apply_feedback' => '执行监督反馈',
        'supervision.set_enabled' => '启停监督服务',
        'usage.today' => '查询今日使用时长',
        'notification.summary' => '读取通知回复摘要',
        'notification.mark_reviewed' => '标记通知已查看',
        'permission.open' => '打开系统权限设置',
        'shizuku.status' => '检查 Shizuku 后端',
        _ => name,
      };

  String _prettyJson(Map<String, Object?> data) {
    try {
      const encoder = JsonEncoder.withIndent('  ');
      return encoder.convert(data);
    } catch (_) {
      return data.toString();
    }
  }
}
