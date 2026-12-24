import 'dart:async';
import 'dart:convert';
import 'package:flutter/material.dart';
import 'package:mindful/core/extensions/ext_num.dart';
import 'package:mindful/features/agent_core/agent_models.dart';
import 'package:mindful/ui/common/styled_text.dart';
import 'agent_theme.dart';

/// Confirmation card presented when the Agent proposes a state-modifying action.
///
/// Strictly enforces a 2-minute deadline and explicit single-use approval.
/// Prevents double-clicks and clearly displays risk level, parameters, and baseline.
class AgentConfirmationCard extends StatefulWidget {
  const AgentConfirmationCard({
    super.key,
    required this.proposal,
    required this.onConfirm,
    required this.onCancel,
    this.isProcessing = false,
  });

  final AgentActionProposal proposal;
  final Future<void> Function() onConfirm;
  final Future<void> Function() onCancel;
  final bool isProcessing;

  @override
  State<AgentConfirmationCard> createState() => _AgentConfirmationCardState();
}

class _AgentConfirmationCardState extends State<AgentConfirmationCard> {
  Timer? _countdownTimer;
  int _remainingSeconds = 0;
  bool _expandedParams = false;

  @override
  void initState() {
    super.initState();
    _updateRemaining();
    _countdownTimer = Timer.periodic(const Duration(seconds: 1), (_) {
      _updateRemaining();
    });
  }

  void _updateRemaining() {
    final now = DateTime.now().millisecondsSinceEpoch;
    final diff = ((widget.proposal.expiresAtMs - now) / 1000).ceil();
    final next = diff > 0 ? diff : 0;
    if (next != _remainingSeconds && mounted) {
      setState(() => _remainingSeconds = next);
    }
  }

  @override
  void dispose() {
    _countdownTimer?.cancel();
    super.dispose();
  }

  bool get _isExpired => _remainingSeconds <= 0;

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    final proposal = widget.proposal;
    final isDark = theme.brightness == Brightness.dark;

    final (riskLabel, riskColor) = switch (proposal.risk) {
      AgentToolRisk.write => ('高风险 · 写入操作', AgentTheme.coralDanger),
      AgentToolRisk.permission => ('敏感 · 权限请求', AgentTheme.amberWarning),
      AgentToolRisk.draft => ('草案 · 待确认', AgentTheme.indigoAccent),
      AgentToolRisk.read => ('读取操作', AgentTheme.cyanAccent),
    };

    final canAct = !_isExpired && !widget.isProcessing;

    return Container(
      margin: const EdgeInsets.symmetric(vertical: 8.0),
      decoration: BoxDecoration(
        color: isDark
            ? AgentTheme.surfaceCardDarkHigh
            : theme.colorScheme.surfaceContainerHighest.withValues(alpha: 0.6),
        borderRadius: BorderRadius.circular(AgentTheme.cardRadius),
        border: Border.all(
          color: _isExpired
              ? Colors.grey.withValues(alpha: 0.3)
              : AgentTheme.amberWarning.withValues(alpha: 0.7),
          width: 1.5,
        ),
        boxShadow: [
          BoxShadow(
            color: _isExpired
                ? Colors.transparent
                : AgentTheme.amberWarning.withValues(alpha: 0.12),
            blurRadius: 16,
            offset: const Offset(0, 4),
          ),
        ],
      ),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          // Risk and timer banner
          Padding(
            padding: const EdgeInsets.fromLTRB(16, 14, 16, 8),
            child: Row(
              children: [
                Icon(
                  Icons.shield_outlined,
                  size: 18,
                  color: _isExpired ? Colors.grey : riskColor,
                ),
                8.hBox,
                Text(
                  riskLabel,
                  style: TextStyle(
                    fontSize: 12,
                    fontWeight: FontWeight.w700,
                    color: _isExpired ? Colors.grey : riskColor,
                    letterSpacing: 0.3,
                  ),
                ),
                const Spacer(),
                Container(
                  padding:
                      const EdgeInsets.symmetric(horizontal: 8, vertical: 3),
                  decoration: BoxDecoration(
                    color: _isExpired
                        ? Colors.grey.withValues(alpha: 0.15)
                        : AgentTheme.amberWarning.withValues(alpha: 0.15),
                    borderRadius: BorderRadius.circular(6),
                  ),
                  child: Text(
                    _isExpired ? '已超时' : '剩余 ${_remainingSeconds}s',
                    style: TextStyle(
                      fontSize: 11,
                      fontWeight: FontWeight.w600,
                      fontFamily: 'monospace',
                      color: _isExpired ? Colors.grey : AgentTheme.amberWarning,
                    ),
                  ),
                ),
              ],
            ),
          ),

          // Operation summary
          Padding(
            padding: const EdgeInsets.fromLTRB(16, 4, 16, 6),
            child: StyledText(
              proposal.summary,
              fontSize: 14.5,
              fontWeight: FontWeight.w600,
              height: 1.45,
            ),
          ),

          // Parameters preview
          Padding(
            padding: const EdgeInsets.fromLTRB(16, 4, 16, 8),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                InkWell(
                  onTap: () =>
                      setState(() => _expandedParams = !_expandedParams),
                  child: Row(
                    mainAxisSize: MainAxisSize.min,
                    children: [
                      Text(
                        _expandedParams ? '隐藏参数' : '查看操作参数与范围',
                        style: TextStyle(
                          fontSize: 12,
                          color: theme.colorScheme.primary,
                          fontWeight: FontWeight.w500,
                        ),
                      ),
                      Icon(
                        _expandedParams
                            ? Icons.keyboard_arrow_up
                            : Icons.keyboard_arrow_down,
                        size: 16,
                        color: theme.colorScheme.primary,
                      ),
                    ],
                  ),
                ),
                if (_expandedParams) ...[
                  6.vBox,
                  Container(
                    padding: const EdgeInsets.all(10),
                    decoration: BoxDecoration(
                      color: isDark
                          ? Colors.black.withValues(alpha: 0.4)
                          : theme.colorScheme.surface,
                      borderRadius: BorderRadius.circular(8),
                    ),
                    child: SelectableText(
                      _formatArguments(proposal.call.arguments),
                      style: TextStyle(
                        fontFamily: 'monospace',
                        fontSize: 11.5,
                        height: 1.45,
                        color: theme.colorScheme.onSurfaceVariant,
                      ),
                    ),
                  ),
                ],
              ],
            ),
          ),

          const Divider(height: 1, thickness: 0.6),

          // Action buttons
          Padding(
            padding: const EdgeInsets.fromLTRB(14, 10, 14, 12),
            child: _isExpired
                ? Row(
                    children: [
                      Expanded(
                        child: Padding(
                          padding: const EdgeInsets.symmetric(vertical: 4),
                          child: Text(
                            '提案已于 2 分钟超时，需重新在对话中提出。',
                            style: TextStyle(
                              fontSize: 12,
                              color: theme.colorScheme.onSurfaceVariant
                                  .withValues(alpha: 0.7),
                            ),
                          ),
                        ),
                      ),
                      TextButton(
                        onPressed: widget.isProcessing ? null : widget.onCancel,
                        child: const Text('关闭'),
                      ),
                    ],
                  )
                : Row(
                    mainAxisAlignment: MainAxisAlignment.end,
                    children: [
                      TextButton(
                        onPressed: canAct ? widget.onCancel : null,
                        child: const Text('拒绝 / 取消'),
                      ),
                      10.hBox,
                      FilledButton.icon(
                        onPressed: canAct ? widget.onConfirm : null,
                        style: FilledButton.styleFrom(
                          backgroundColor: AgentTheme.amberWarning,
                          foregroundColor: Colors.black,
                        ),
                        icon: widget.isProcessing
                            ? const SizedBox(
                                width: 14,
                                height: 14,
                                child: CircularProgressIndicator(
                                  strokeWidth: 2,
                                  color: Colors.black,
                                ),
                              )
                            : const Icon(Icons.check, size: 16),
                        label: Text(
                          widget.isProcessing ? '正在提交…' : '允许一次',
                          style: const TextStyle(fontWeight: FontWeight.w600),
                        ),
                      ),
                    ],
                  ),
          ),
        ],
      ),
    );
  }

  String _formatArguments(Map<String, Object?> args) {
    try {
      const encoder = JsonEncoder.withIndent('  ');
      return encoder.convert(args);
    } catch (_) {
      return args.toString();
    }
  }
}
