import 'package:flutter/material.dart';
import 'package:mindful/core/extensions/ext_num.dart';
import 'package:mindful/features/agent_core/agent_models.dart';
import 'agent_confirmation_card.dart';
import 'agent_theme.dart';
import 'agent_tool_receipt_card.dart';

enum AgentChatBubbleType {
  user,
  assistant,
  system,
  toolResult,
  proposal,
}

class AgentUiMessage {
  const AgentUiMessage({
    required this.type,
    required this.content,
    required this.atMs,
    this.toolResult,
    this.proposal,
    this.isLocalFact = false,
  });

  final AgentChatBubbleType type;
  final String content;
  final int atMs;
  final AgentToolResult? toolResult;
  final AgentActionProposal? proposal;
  final bool isLocalFact;

  factory AgentUiMessage.user(String text) => AgentUiMessage(
        type: AgentChatBubbleType.user,
        content: text,
        atMs: DateTime.now().millisecondsSinceEpoch,
      );

  factory AgentUiMessage.assistant(String text, {bool isLocalFact = false}) =>
      AgentUiMessage(
        type: AgentChatBubbleType.assistant,
        content: text,
        atMs: DateTime.now().millisecondsSinceEpoch,
        isLocalFact: isLocalFact,
      );

  factory AgentUiMessage.system(String text) => AgentUiMessage(
        type: AgentChatBubbleType.system,
        content: text,
        atMs: DateTime.now().millisecondsSinceEpoch,
      );

  factory AgentUiMessage.toolResult(AgentToolResult result) => AgentUiMessage(
        type: AgentChatBubbleType.toolResult,
        content: result.summary,
        atMs: result.atMs,
        toolResult: result,
      );

  factory AgentUiMessage.proposal(AgentActionProposal proposal) =>
      AgentUiMessage(
        type: AgentChatBubbleType.proposal,
        content: proposal.summary,
        atMs: proposal.atMs,
        proposal: proposal,
      );
}

class AgentMessageView extends StatelessWidget {
  const AgentMessageView({
    super.key,
    required this.message,
    this.onConfirmProposal,
    this.onCancelProposal,
    this.isConfirming = false,
  });

  final AgentUiMessage message;
  final Future<void> Function()? onConfirmProposal;
  final Future<void> Function()? onCancelProposal;
  final bool isConfirming;

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);

    switch (message.type) {
      case AgentChatBubbleType.user:
        return Align(
          alignment: Alignment.centerRight,
          child: Container(
            margin: const EdgeInsets.only(top: 8, bottom: 4, left: 48),
            padding: const EdgeInsets.symmetric(horizontal: 16, vertical: 12),
            decoration: BoxDecoration(
              color: theme.colorScheme.primary,
              borderRadius: const BorderRadius.only(
                topLeft: Radius.circular(22),
                topRight: Radius.circular(6),
                bottomLeft: Radius.circular(22),
                bottomRight: Radius.circular(22),
              ),
              boxShadow: [
                BoxShadow(
                  color: theme.colorScheme.primary.withValues(alpha: 0.25),
                  blurRadius: 10,
                  offset: const Offset(0, 3),
                ),
              ],
            ),
            child: SelectableText(
              message.content,
              style: TextStyle(
                fontSize: 14.5,
                height: 1.5,
                color: theme.colorScheme.onPrimary,
              ),
            ),
          ),
        );

      case AgentChatBubbleType.assistant:
        final isDark = theme.brightness == Brightness.dark;
        return Align(
          alignment: Alignment.centerLeft,
          child: Container(
            margin: const EdgeInsets.only(top: 8, bottom: 4, right: 36),
            padding: const EdgeInsets.symmetric(horizontal: 16, vertical: 13),
            decoration: BoxDecoration(
              color: isDark
                  ? AgentTheme.surfaceCardDarkHigh
                  : theme.colorScheme.surfaceContainerHigh,
              borderRadius: const BorderRadius.only(
                topLeft: Radius.circular(6),
                topRight: Radius.circular(22),
                bottomLeft: Radius.circular(22),
                bottomRight: Radius.circular(22),
              ),
              border: Border.all(
                color: isDark
                    ? AgentTheme.borderSubtleDark
                    : theme.colorScheme.outlineVariant.withValues(alpha: 0.4),
                width: 1.0,
              ),
            ),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                if (message.isLocalFact)
                  Padding(
                    padding: const EdgeInsets.only(bottom: 6),
                    child: Row(
                      mainAxisSize: MainAxisSize.min,
                      children: [
                        Icon(
                          Icons.terminal,
                          size: 13,
                          color: AgentTheme.cyanAccent,
                        ),
                        4.hBox,
                        Text(
                          '本机事实',
                          style: TextStyle(
                            fontSize: 11,
                            fontWeight: FontWeight.w600,
                            color: AgentTheme.cyanAccent,
                          ),
                        ),
                      ],
                    ),
                  ),
                SelectableText(
                  message.content.isEmpty ? '正在思考…' : message.content,
                  style: TextStyle(
                    fontSize: 14.5,
                    height: 1.6,
                    color: message.content.isEmpty
                        ? theme.colorScheme.onSurfaceVariant
                        : theme.colorScheme.onSurface,
                  ),
                ),
              ],
            ),
          ),
        );

      case AgentChatBubbleType.system:
        return Center(
          child: Container(
            margin: const EdgeInsets.symmetric(vertical: 8),
            padding: const EdgeInsets.symmetric(horizontal: 14, vertical: 6),
            decoration: BoxDecoration(
              color: theme.colorScheme.surfaceContainerHighest
                  .withValues(alpha: 0.7),
              borderRadius: BorderRadius.circular(16),
            ),
            child: Text(
              message.content,
              style: TextStyle(
                fontSize: 12,
                color: theme.colorScheme.onSurfaceVariant,
              ),
              textAlign: TextAlign.center,
            ),
          ),
        );

      case AgentChatBubbleType.toolResult:
        if (message.toolResult != null) {
          return AgentToolReceiptCard(result: message.toolResult!);
        }
        return const SizedBox.shrink();

      case AgentChatBubbleType.proposal:
        if (message.proposal != null &&
            onConfirmProposal != null &&
            onCancelProposal != null) {
          return AgentConfirmationCard(
            proposal: message.proposal!,
            onConfirm: onConfirmProposal!,
            onCancel: onCancelProposal!,
            isProcessing: isConfirming,
          );
        }
        return const SizedBox.shrink();
    }
  }
}
