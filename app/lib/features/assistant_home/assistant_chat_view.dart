import 'package:flutter/material.dart';
import 'package:mindful/core/extensions/ext_num.dart';
import 'package:mindful/features/ai_policy/ai_policy_config_store.dart';
import 'package:mindful/features/ai_policy/ai_policy_transport.dart';
import 'package:mindful/features/supervision/supervision_api.dart';
import 'package:mindful/ui/common/rounded_container.dart';
import 'package:mindful/ui/common/styled_text.dart';

import 'assistant_chat_controller.dart';
import 'assistant_home_controller.dart' show AssistantUsageSample;

/// Local facts attached to a chat request.
typedef AssistantFacts = ({
  SupervisionSnapshot? snapshot,
  AssistantUsageSample? usage,
});

/// Multi-turn conversation surface.
///
/// Rendered inside the assistant home tab as a sliver-less column so the
/// surrounding [ScaffoldShell] keeps owning scrolling, the app bar and the
/// bottom navigation. Messages use [RoundedContainer] and [StyledText] so the
/// look matches the rest of the product instead of introducing a second
/// design system.
class AssistantChatView extends StatefulWidget {
  const AssistantChatView({
    super.key,
    this.controller,
    this.configStore,
    this.transport,
    this.snapshot,
    this.usage,
    this.onRefreshFacts,
    this.onOpenConfig,
    this.onOpenInbox,
    this.onOpenDraft,
  });

  final AssistantChatController? controller;
  final AiPolicyConfigStore? configStore;
  final AiPolicyTransport? transport;
  final SupervisionSnapshot? snapshot;

  /// Today's screen-time sample, when the home controller has a current one.
  /// Passing it lets the built-in prompts answer with real numbers.
  final AssistantUsageSample? usage;
  /// Pulls fresh local facts immediately before a send.
  ///
  /// The conversation tab reads once on entry and owns no poll, so without
  /// this a long-lived chat would keep answering with the entry-time snapshot.
  final Future<AssistantFacts> Function()? onRefreshFacts;

  /// Opens the endpoint setup flow. Awaited so the view can reload the saved
  /// endpoint/model when the user comes back; without that the first visit
  /// would keep rejecting every send until the whole home widget was rebuilt.
  final Future<void> Function()? onOpenConfig;
  final VoidCallback? onOpenInbox;
  final VoidCallback? onOpenDraft;

  @override
  State<AssistantChatView> createState() => _AssistantChatViewState();
}

class _AssistantChatViewState extends State<AssistantChatView> {
  AssistantChatController? _owned;
  late final TextEditingController _input;
  late final FocusNode _focus;
  final _apiKey = TextEditingController();
  bool _showKeyField = false;
  bool _keyVisible = false;

  AssistantChatController get _chat =>
      widget.controller ?? (_owned ??= _createOwned());

  AssistantChatController _createOwned() => AssistantChatController(
        transport: widget.transport ?? HttpAiPolicyTransport(),
        config: (widget.configStore ?? FileAiPolicyConfigStore()).load,
      );

  @override
  void initState() {
    super.initState();
    _input = TextEditingController();
    _focus = FocusNode();
    _chat.addListener(_onChanged);
    if (!_chat.configLoaded) {
      // Endpoint/model only; secrets are never persisted.
      unawaitedConfigLoad(_chat);
    }
  }

  @override
  void dispose() {
    _chat.removeListener(_onChanged);
    if (widget.controller == null) {
      _owned?.dispose();
    }
    _input.dispose();
    _focus.dispose();
    _apiKey.dispose();
    super.dispose();
  }

  void _onChanged() {
    if (!mounted) return;
    setState(() {});
  }

  /// Opens endpoint setup, then re-reads the saved endpoint/model.
  ///
  /// The chat view stays mounted while the setup route is pushed, so without
  /// this reload an initially-unconfigured user would keep seeing "尚未配置"
  /// after saving and returning.
  Future<void> _openConfig() async {
    final open = widget.onOpenConfig;
    if (open == null) return;
    await open();
    if (!mounted) return;
    await _chat.loadConfig();
  }

  Future<void> _send() async {
    var snapshot = widget.snapshot;
    var usage = widget.usage;
    final refresh = widget.onRefreshFacts;
    if (refresh != null) {
      final facts = await refresh();
      snapshot = facts.snapshot;
      usage = facts.usage;
    }
    final text = _input.text;
    final result = await _chat.send(
      text: text,
      apiKey: _apiKey.text,
      snapshot: snapshot,
      usage: usage,
    );
    if (!mounted) return;
    if (result.ok) {
      _input.clear();
      _focus.requestFocus();
    }
  }

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    final messages = _chat.messages;
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      mainAxisSize: MainAxisSize.min,
      children: [
        _statusCard(theme),
        if (messages.isEmpty)
          _emptyState(theme)
        else
          for (final message in messages) _bubble(context, message),
        if (_chat.sending) _typing(theme),
        12.vBox,
        _composer(theme),
        8.vBox,
        StyledText(
          '对话内容只在本次页面内存中；密钥不落盘、不跨页。'
          '助手此前的回复不会自动变成规则，写出规则仍需你到草案页确认。',
          isSubtitle: true,
          height: 1.5,
        ),
      ],
    );
  }

  Widget _statusCard(ThemeData theme) {
    final configured = _chat.configured;
    return RoundedContainer(
      width: double.infinity,
      margin: const EdgeInsets.only(top: 8),
      padding: const EdgeInsets.all(16),
      color: theme.colorScheme.surfaceContainer,
      alignment: Alignment.centerLeft,
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Row(
            children: [
              Icon(
                configured
                    ? Icons.check_circle_outline
                    : Icons.settings_ethernet,
                size: 18,
                color: configured
                    ? theme.colorScheme.primary
                    : theme.colorScheme.error,
              ),
              8.hBox,
              Expanded(
                child: StyledText(
                  configured
                      ? '已配置端点 · ${_chat.config.model}'
                      : '尚未配置 AI 端点与模型',
                  fontSize: 14,
                ),
              ),
            ],
          ),
          if (!configured) ...[
            8.vBox,
            StyledText(
              '先在草案页保存 HTTPS 端点与模型，再回到这里对话。'
              '密钥只在本次页面输入，不会保存。',
              isSubtitle: true,
              height: 1.5,
            ),
            if (widget.onOpenConfig != null) ...[
              10.vBox,
              Align(
                alignment: Alignment.centerLeft,
                child: TextButton.icon(
                  onPressed: _openConfig,
                  icon: const Icon(Icons.tune, size: 18),
                  label: const Text('去配置端点'),
                ),
              ),
            ],
          ],
        ],
      ),
    );
  }

  Widget _emptyState(ThemeData theme) => RoundedContainer(
        width: double.infinity,
        margin: const EdgeInsets.only(top: 12),
        padding: const EdgeInsets.fromLTRB(18, 20, 18, 18),
        color: theme.colorScheme.surfaceContainerHigh,
        alignment: Alignment.centerLeft,
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            StyledText('还没有对话', fontSize: 16, fontWeight: FontWeight.w600),
            8.vBox,
            StyledText(
              '你可以问本机记录、请它帮你写一条规则，或者只是聊聊今天怎么安排。'
              '它看不到屏幕内容，只能引用随请求附带的结构化事实。',
              isSubtitle: true,
              height: 1.6,
            ),
            12.vBox,
            Wrap(
              spacing: 8,
              runSpacing: 8,
              children: [
                _suggestion('今天用了多久'),
                _suggestion('帮我写一条学习时段规则'),
                _suggestion('最近的提醒有什么'),
              ],
            ),
          ],
        ),
      );

  Widget _suggestion(String text) => ActionChip(
        label: Text(text, style: const TextStyle(fontSize: 12)),
        onPressed: () {
          _input.text = text;
          _input.selection = TextSelection.collapsed(offset: text.length);
          _focus.requestFocus();
        },
      );

  Widget _bubble(BuildContext context, AssistantChatMessage message) {
    final theme = Theme.of(context);
    final isUser = message.role == AssistantChatRole.user;
    final isStep = message.role == AssistantChatRole.step;
    final isSystem = message.role == AssistantChatRole.system;

    if (isSystem) {
      return Padding(
        padding: const EdgeInsets.symmetric(vertical: 6),
        child: Center(
          child: RoundedContainer(
            padding: const EdgeInsets.symmetric(horizontal: 14, vertical: 8),
            color: theme.colorScheme.surfaceContainerHighest,
            child: StyledText(
              message.text,
              fontSize: 12,
              color: theme.colorScheme.onSurfaceVariant,
              textAlign: TextAlign.center,
              height: 1.5,
            ),
          ),
        ),
      );
    }

    if (isStep) {
      return Align(
        alignment: Alignment.centerLeft,
        child: RoundedContainer(
          margin: const EdgeInsets.only(top: 6, right: 32),
          padding: const EdgeInsets.all(12),
          color: theme.colorScheme.surfaceContainer,
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Row(
                mainAxisSize: MainAxisSize.min,
                children: [
                  Icon(Icons.check, size: 14, color: theme.colorScheme.primary),
                  4.hBox,
                  StyledText('已执行',
                      fontSize: 11, color: theme.colorScheme.primary),
                ],
              ),
              6.vBox,
              Text(
                message.text,
                style: TextStyle(
                  fontFamily: 'monospace',
                  fontSize: 12,
                  height: 1.5,
                  color: theme.colorScheme.onSurfaceVariant,
                ),
              ),
            ],
          ),
        ),
      );
    }

    return Align(
      alignment: isUser ? Alignment.centerRight : Alignment.centerLeft,
      child: Container(
        margin: EdgeInsets.only(
          top: 10,
          left: isUser ? 44 : 0,
          right: isUser ? 0 : 44,
        ),
        padding: const EdgeInsets.symmetric(horizontal: 16, vertical: 12),
        decoration: BoxDecoration(
          color: isUser
              ? theme.colorScheme.primary
              : theme.colorScheme.surfaceContainerHigh,
          borderRadius: BorderRadius.circular(18),
        ),
        child: SelectableText(
          message.text,
          style: TextStyle(
            fontSize: 14,
            height: 1.6,
            color: isUser
                ? theme.colorScheme.onPrimary
                : theme.colorScheme.onSurface,
          ),
        ),
      ),
    );
  }

  Widget _typing(ThemeData theme) => Padding(
        padding: const EdgeInsets.only(top: 10),
        child: Row(
          children: [
            RoundedContainer(
              padding: const EdgeInsets.symmetric(horizontal: 14, vertical: 10),
              color: theme.colorScheme.surfaceContainerHigh,
              child: Row(
                mainAxisSize: MainAxisSize.min,
                children: [
                  SizedBox(
                    width: 12,
                    height: 12,
                    child: CircularProgressIndicator(
                      strokeWidth: 2,
                      color: theme.colorScheme.primary,
                    ),
                  ),
                  8.hBox,
                  StyledText('正在生成…', fontSize: 12, isSubtitle: true),
                ],
              ),
            ),
            const Spacer(),
            if (_chat.sending)
              TextButton(
                onPressed: _chat.cancelSend,
                child: const Text('停止'),
              ),
          ],
        ),
      );

  Widget _composer(ThemeData theme) {
    final canSend = !_chat.sending && _input.text.trim().isNotEmpty;
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        if (_showKeyField || _chat.configured)
          Padding(
            padding: const EdgeInsets.only(bottom: 8),
            child: TextField(
              controller: _apiKey,
              obscureText: !_keyVisible,
              autocorrect: false,
              enableSuggestions: false,
              style: const TextStyle(fontSize: 13),
              decoration: InputDecoration(
                isDense: true,
                labelText: '本次会话的 API 密钥',
                helperText: '不保存、不跨页；关闭页面即失效',
                suffixIcon: IconButton(
                  tooltip: _keyVisible ? '隐藏密钥' : '显示密钥',
                  onPressed: () => setState(() => _keyVisible = !_keyVisible),
                  icon: Icon(_keyVisible
                      ? Icons.visibility_off_outlined
                      : Icons.visibility_outlined),
                ),
              ),
            ),
          ),
        Row(
          crossAxisAlignment: CrossAxisAlignment.end,
          children: [
            Expanded(
              child: TextField(
                controller: _input,
                focusNode: _focus,
                minLines: 1,
                maxLines: 5,
                maxLength: AssistantChatController.maxInputChars,
                textInputAction: TextInputAction.newline,
                onChanged: (_) => setState(() {}),
                style: const TextStyle(fontSize: 14),
                decoration: InputDecoration(
                  hintText: '说点什么，或让我帮你做件事…',
                  counterText: '',
                  isDense: true,
                  filled: true,
                  fillColor: theme.colorScheme.surfaceContainer,
                  contentPadding:
                      const EdgeInsets.symmetric(horizontal: 16, vertical: 12),
                  border: OutlineInputBorder(
                    borderRadius: BorderRadius.circular(22),
                    borderSide: BorderSide.none,
                  ),
                ),
              ),
            ),
            8.hBox,
            SizedBox(
              width: 44,
              height: 44,
              child: IconButton.filled(
                tooltip: _chat.sending ? '正在发送' : '发送',
                onPressed: canSend ? _send : null,
                icon: const Icon(Icons.arrow_upward, size: 20),
              ),
            ),
          ],
        ),
        if (!_showKeyField)
          Align(
            alignment: Alignment.centerLeft,
            child: TextButton.icon(
              onPressed: () => setState(() => _showKeyField = true),
              icon: const Icon(Icons.key_outlined, size: 16),
              label: const Text('填写本次会话密钥'),
            ),
          ),
      ],
    );
  }
}

void unawaitedConfigLoad(AssistantChatController controller) {
  // Fire-and-forget by design: the controller reports its own errors.
  controller.loadConfig();
}
