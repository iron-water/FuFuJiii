import 'dart:async';
import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:mindful/config/navigation/app_routes.dart';
import 'package:mindful/core/extensions/ext_num.dart';
import 'package:mindful/features/agent_core/agent_conversation.dart';
import 'package:mindful/features/agent_core/agent_runtime.dart';
import 'package:mindful/features/ai_policy/ai_policy_config_store.dart';
import 'package:mindful/features/ai_policy/ai_policy_models.dart';
import 'package:mindful/models/usage_model.dart';
import 'package:mindful/providers/usage/todays_apps_usage_provider.dart';
import 'agent_identity.dart';
import 'agent_message.dart';
import 'agent_session_store.dart';
import 'agent_theme.dart';

/// Fullscreen Jarvis-style conversation screen driven by `AgentRuntime`.
///
/// Incorporates tool receipts, owner confirmation cards, and prompt suggestions
/// into a unified message stream without 4-tab bottom navigation clutter.
class AgentChatScreen extends ConsumerStatefulWidget {
  const AgentChatScreen({
    super.key,
    this.runtime,
    this.configStore,
    this.initialPrompt,
    this.transportBuilder,
    this.initialApiKey,
    this.sessionId,
    this.sessionStore,
  });

  final AgentRuntime? runtime;
  final AiPolicyConfigStore? configStore;
  final String? initialPrompt;
  final AgentModelTransport Function(AiPolicyConfig config, String apiKey)?
      transportBuilder;
  final String? initialApiKey;
  final String? sessionId;
  final AgentSessionStore? sessionStore;

  @override
  ConsumerState<AgentChatScreen> createState() => _AgentChatScreenState();
}

class _AgentChatScreenState extends ConsumerState<AgentChatScreen> {
  AgentRuntime? _runtime;
  late final AiPolicyConfigStore _configStore;
  late final TextEditingController _inputController;
  late final TextEditingController _apiKeyController;
  late final ScrollController _scrollController;
  late final FocusNode _inputFocus;

  final List<AgentUiMessage> _messages = [];
  bool _isGenerating = false;
  bool _isConfirming = false;
  bool _showKeyDialog = false;
  String _sessionApiKey = '';
  AiPolicyConfig _config = const AiPolicyConfig();
  AgentVisualState _visualState = AgentVisualState.ready;
  int _screenGeneration = 0;

  late final AgentSessionStore _sessionStore;
  late String _sessionId;
  int _sessionCreatedAtMs = DateTime.now().millisecondsSinceEpoch;
  bool _sessionRestored = false;
  bool _suppressInitialPrompt = false;
  int? _streamingIndex;
  String? _firstUserText;
  List<Map<String, Object?>> _restoredModelMessages = const [];
  Timer? _scrollDebounce;

  @override
  void initState() {
    super.initState();
    _sessionApiKey = widget.initialApiKey?.trim() ?? '';
    _configStore = widget.configStore ?? FileAiPolicyConfigStore();
    _sessionStore = widget.sessionStore ?? FileAgentSessionStore();
    _sessionId = widget.sessionId ?? createAgentSessionId();
    _inputController = TextEditingController(text: widget.initialPrompt ?? '');
    _apiKeyController = TextEditingController();
    _scrollController = ScrollController();
    _inputFocus = FocusNode();

    _initRuntime();
  }

  Future<void> _initRuntime() async {
    _config = await _configStore.load();
    if (!mounted) return;

    if (!_sessionRestored) {
      _sessionRestored = true;
      if (widget.sessionId != null) {
        final stored = await _sessionStore.load(widget.sessionId!);
        if (stored != null) {
          _sessionId = stored.id;
          _sessionCreatedAtMs = stored.createdAtMs;
          _messages.addAll(stored.messages);
          _restoredModelMessages = stored.modelMessages;
          _firstUserText = stored.messages
              .where((message) => message.type == AgentChatBubbleType.user)
              .map((message) => message.content)
              .firstOrNull;
        }
      }
    }

    if (widget.runtime != null) {
      _runtime = widget.runtime;
      if (_config.model.isEmpty) {
        _config = AiPolicyConfig(
          fullEndpointUrl: 'https://injected.runtime/v1',
          model: widget.runtime!.conversation.model,
        );
      }
    } else if (_sessionApiKey.isNotEmpty &&
        _config.fullEndpointUrl.trim().isNotEmpty &&
        _config.model.trim().isNotEmpty) {
      _ensureRuntime();
    }

    if (_config.fullEndpointUrl.trim().isEmpty ||
        _config.model.trim().isEmpty) {
      setState(() => _visualState = AgentVisualState.unconfigured);
    } else {
      setState(() => _visualState = AgentVisualState.ready);
    }

    // Initial greeting only for a fresh, empty conversation.
    if (_messages.isEmpty) {
      _messages.add(
        AgentUiMessage.assistant(
          '你好，机主。我是 FuFuJiii 本机智能体。\n'
          '我可以读取今天的应用使用、监督规则与 Shizuku 状态，'
          '并在你确认后制定规则或记录 Momentum 承诺。今天想先处理什么？',
        ),
      );
    }

    final hasUserMessage =
        _messages.any((message) => message.type == AgentChatBubbleType.user);
    if (!_suppressInitialPrompt &&
        !hasUserMessage &&
        widget.initialPrompt != null &&
        widget.initialPrompt!.trim().isNotEmpty) {
      WidgetsBinding.instance.addPostFrameCallback((_) {
        _handleSend();
      });
    }
  }

  @override
  void dispose() {
    _scrollDebounce?.cancel();
    unawaited(_persist());
    _inputController.dispose();
    _apiKeyController.dispose();
    _scrollController.dispose();
    _inputFocus.dispose();
    if (widget.runtime == null) {
      _runtime?.dispose();
    }
    super.dispose();
  }

  void _scrollToBottom() {
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (_scrollController.hasClients) {
        _scrollController.animateTo(
          _scrollController.position.maxScrollExtent,
          duration: const Duration(milliseconds: 250),
          curve: Curves.easeOut,
        );
      }
    });
  }

  AgentRuntime _ensureRuntime() {
    if (_runtime != null) return _runtime!;
    _runtime = AgentRuntime(
      config: _config,
      apiKey: _sessionApiKey,
      readTodayUsage: _readTodayUsage,
      transport: widget.transportBuilder?.call(_config, _sessionApiKey),
      initialMessages: _restoredModelMessages.isEmpty
          ? null
          : List<Map<String, Object?>>.from(_restoredModelMessages),
    );
    return _runtime!;
  }

  void _applySessionApiKey(String key) {
    final trimmed = key.trim();
    if (trimmed.isEmpty) return;
    _screenGeneration++;
    _sessionApiKey = trimmed;
    _isGenerating = false;
    _isConfirming = false;
    _messages.removeWhere((m) => m.type == AgentChatBubbleType.proposal);
    if (widget.runtime == null) {
      _runtime?.dispose();
      _runtime = null;
      if (_config.fullEndpointUrl.trim().isNotEmpty &&
          _config.model.trim().isNotEmpty) {
        _ensureRuntime();
      }
    }
    _visualState = AgentVisualState.ready;
  }

  Future<Map<String, Object?>> _readTodayUsage() async {
    final value = ref.read(todaysAppsUsageProvider);
    final notifier = ref.read(todaysAppsUsageProvider.notifier);
    if (value.isLoading) {
      final ready = Completer<Map<String, UsageModel>>();
      final subscription =
          ref.listenManual<AsyncValue<Map<String, UsageModel>>>(
        todaysAppsUsageProvider,
        (_, next) {
          if (ready.isCompleted || next.isLoading) return;
          if (next.hasError || next.value == null) {
            ready.completeError(StateError('usage_unavailable'));
          } else {
            ready.complete(Map<String, UsageModel>.unmodifiable(next.value!));
          }
        },
        fireImmediately: true,
      );
      try {
        final data = await ready.future.timeout(const Duration(seconds: 10));
        return {
          for (final entry in data.entries)
            entry.key: {
              'foregroundSeconds': entry.value.screenTime,
            }
        };
      } finally {
        subscription.close();
      }
    }
    await notifier.refreshTodaysUsage().timeout(const Duration(seconds: 10));
    final fresh = ref.read(todaysAppsUsageProvider);
    final data = fresh.value ?? const <String, UsageModel>{};
    return {
      for (final entry in data.entries)
        entry.key: {
          'foregroundSeconds': entry.value.screenTime,
        }
    };
  }

  Future<void> _handleSend() async {
    final text = _inputController.text.trim();
    if (text.isEmpty || _isGenerating) return;

    final pending = _runtime?.conversation.pendingProposal;
    if (pending != null) {
      if (pending.expiresAtMs <= DateTime.now().millisecondsSinceEpoch) {
        // An expired card must not block the conversation forever.
        await _cancelProposal();
      } else {
        _showSnack('请先确认或取消当前操作。');
        return;
      }
    }

    if (widget.runtime == null &&
        (_config.fullEndpointUrl.trim().isEmpty ||
            _config.model.trim().isEmpty)) {
      _showSnack('尚未配置 AI 端点与模型，请先进入设置填写。');
      return;
    }

    if (widget.runtime == null && _sessionApiKey.trim().isEmpty) {
      setState(() => _showKeyDialog = true);
      return;
    }

    final gen = ++_screenGeneration;
    _firstUserText ??= text;
    _inputController.clear();
    setState(() {
      _messages.add(AgentUiMessage.user(text));
      _isGenerating = true;
      _visualState = AgentVisualState.thinking;
      _startStreamingLocked();
    });
    _scrollToBottom();
    unawaited(_persist());

    final runtime = _ensureRuntime();
    try {
      final turn = await runtime.conversation.send(text, onDelta: _onDelta);
      if (!mounted || gen != _screenGeneration) return;
      _applyTurnResult(turn);
    } on AgentConversationException catch (error) {
      if (!mounted || gen != _screenGeneration) return;
      _handleTurnFailure(text, error.message);
    } catch (error) {
      if (!mounted || gen != _screenGeneration) return;
      _handleTurnFailure(text, error.toString());
    }
  }

  void _startStreamingLocked() {
    _streamingIndex = _messages.length;
    _messages.add(AgentUiMessage.assistant(''));
  }

  void _onDelta(String delta) {
    if (!mounted || delta.isEmpty) return;
    setState(() {
      final index = _streamingIndex;
      if (index == null || index >= _messages.length) {
        _streamingIndex = _messages.length;
        _messages.add(AgentUiMessage.assistant(delta));
      } else {
        final current = _messages[index];
        _messages[index] = AgentUiMessage(
          type: AgentChatBubbleType.assistant,
          content: current.content + delta,
          atMs: current.atMs,
        );
      }
    });
    _scheduleScroll();
  }

  String _takeStreamingContent() {
    final index = _streamingIndex;
    _streamingIndex = null;
    if (index == null || index < 0 || index >= _messages.length) return '';
    return _messages.removeAt(index).content;
  }

  void _handleTurnFailure(String text, String reason) {
    final partial = _takeStreamingContent();
    setState(() {
      if (partial.isNotEmpty) {
        _messages.add(AgentUiMessage.assistant(partial));
      }
      _messages.add(AgentUiMessage.system('发送失败：$reason'));
      if (_inputController.text.trim().isEmpty) _inputController.text = text;
      _visualState = AgentVisualState.ready;
      _isGenerating = false;
    });
    _scrollToBottom();
    unawaited(_persist());
  }

  void _applyTurnResult(AgentConversationTurn turn) {
    if (!mounted) return;

    setState(() {
      // Retires any existing proposal cards so action buttons are permanently removed
      _messages.removeWhere((m) => m.type == AgentChatBubbleType.proposal);

      final streamed = _takeStreamingContent();
      if (streamed.isNotEmpty) {
        _messages.add(AgentUiMessage.assistant(streamed));
      }
      final streamedIndex = streamed.isEmpty ? null : _messages.length - 1;

      // Tool results
      for (final result in turn.results) {
        _messages.add(AgentUiMessage.toolResult(result));
      }

      // Action proposal (awaiting confirmation)
      if (turn.pendingProposal != null) {
        _messages.add(AgentUiMessage.proposal(turn.pendingProposal!));
        _visualState = AgentVisualState.awaitingConfirmation;
      } else if (turn.finished) {
        // Assistant final text. If the stream already rendered it, replace the
        // partial bubble instead of appending a duplicate.
        final content = _extractAssistantContent(turn.response);
        if (content.isNotEmpty) {
          final finalMessage = AgentUiMessage.assistant(content);
          if (streamedIndex != null) {
            _messages[streamedIndex] = finalMessage;
          } else {
            _messages.add(finalMessage);
          }
        }
        _visualState = AgentVisualState.ready;
      } else {
        // Tool-round budget exhausted without a final answer.
        _visualState = AgentVisualState.ready;
        _messages.add(AgentUiMessage.system('已达到工具调用上限，本轮未完成。'));
      }

      _isGenerating = false;
      _isConfirming = false;
    });
    _scrollToBottom();
    unawaited(_persist());
  }

  Future<void> _persist() async {
    if (_messages.isEmpty) return;
    final visible = List<AgentUiMessage>.of(_messages)
      ..removeWhere((message) => message.type == AgentChatBubbleType.proposal);
    final session = AgentChatSession(
      id: _sessionId,
      title:
          _firstUserText == null ? '新对话' : agentSessionTitle(_firstUserText!),
      createdAtMs: _sessionCreatedAtMs,
      updatedAtMs: DateTime.now().millisecondsSinceEpoch,
      messages: visible,
      modelMessages: _runtime?.conversation.history ?? _restoredModelMessages,
    );
    try {
      await _sessionStore.save(session);
    } catch (_) {
      // Losing a UI session must not break the conversation.
    }
  }

  void _scheduleScroll() {
    _scrollDebounce ??= Timer(const Duration(milliseconds: 100), () {
      _scrollDebounce = null;
      if (mounted) _scrollToBottom();
    });
  }

  void _showSnack(String text) {
    ScaffoldMessenger.of(context).showSnackBar(SnackBar(content: Text(text)));
  }

  Future<void> _confirmProposal() async {
    if (_runtime == null || _isConfirming) return;
    final proposal = _runtime!.conversation.pendingProposal;
    if (proposal == null) {
      setState(() {
        _messages.removeWhere((m) => m.type == AgentChatBubbleType.proposal);
      });
      return;
    }
    final gen = _screenGeneration;
    setState(() {
      _isConfirming = true;
      _isGenerating = true;
      _visualState = AgentVisualState.thinking;
      _startStreamingLocked();
    });
    try {
      final turn = await _runtime!.conversation
          .resolveProposal(confirmed: true, onDelta: _onDelta);
      if (!mounted || gen != _screenGeneration) return;
      _applyTurnResult(turn);
    } catch (e) {
      if (!mounted || gen != _screenGeneration) return;
      final partial = _takeStreamingContent();
      setState(() {
        if (partial.isNotEmpty) {
          _messages.add(AgentUiMessage.assistant(partial));
        }
        _messages.removeWhere((m) => m.type == AgentChatBubbleType.proposal);
        _messages.add(AgentUiMessage.system('确认操作失败：$e'));
        _visualState = AgentVisualState.ready;
        _isGenerating = false;
      });
    } finally {
      if (mounted && gen == _screenGeneration) {
        setState(() => _isConfirming = false);
      }
    }
  }

  Future<void> _cancelProposal() async {
    if (_runtime == null || _isConfirming) return;
    final proposal = _runtime!.conversation.pendingProposal;
    if (proposal == null) {
      setState(() {
        _messages.removeWhere((m) => m.type == AgentChatBubbleType.proposal);
      });
      return;
    }
    if (proposal.expiresAtMs <= DateTime.now().millisecondsSinceEpoch) {
      // The card expired: drop the token locally and keep the conversation
      // usable. No model turn is started for a proposal the owner never saw.
      await _runtime!.conversation.discardProposal();
      if (!mounted) return;
      setState(() {
        _messages.removeWhere((m) => m.type == AgentChatBubbleType.proposal);
        _messages.add(AgentUiMessage.system('已关闭过期提案，可继续对话。'));
        _visualState = AgentVisualState.ready;
        _isGenerating = false;
        _isConfirming = false;
      });
      unawaited(_persist());
      return;
    }
    final gen = _screenGeneration;
    setState(() {
      _isConfirming = true;
      _isGenerating = true;
      _visualState = AgentVisualState.thinking;
      _startStreamingLocked();
    });
    try {
      final turn = await _runtime!.conversation
          .resolveProposal(confirmed: false, onDelta: _onDelta);
      if (!mounted || gen != _screenGeneration) return;
      _applyTurnResult(turn);
    } catch (e) {
      if (!mounted || gen != _screenGeneration) return;
      final partial = _takeStreamingContent();
      setState(() {
        if (partial.isNotEmpty) {
          _messages.add(AgentUiMessage.assistant(partial));
        }
        _messages.removeWhere((m) => m.type == AgentChatBubbleType.proposal);
        _messages.add(AgentUiMessage.system('取消操作失败：$e'));
        _visualState = AgentVisualState.ready;
        _isGenerating = false;
      });
    } finally {
      if (mounted && gen == _screenGeneration) {
        setState(() => _isConfirming = false);
      }
    }
  }

  Future<void> _stopTurn() async {
    // Invalidate this screen turn so the aborted request cannot post a second
    // error bubble when its exception arrives.
    _screenGeneration++;
    if (_runtime != null) {
      await _runtime!.conversation.cancelTurn();
    }
    if (!mounted) return;
    setState(() {
      final partial = _takeStreamingContent();
      if (partial.isNotEmpty) {
        _messages.add(AgentUiMessage.assistant(partial));
      }
      _isGenerating = false;
      _isConfirming = false;
      _visualState = AgentVisualState.ready;
      _messages.add(AgentUiMessage.system('已停止生成。'));
    });
    _scrollToBottom();
    unawaited(_persist());
  }

  Future<void> _resetConversation() async {
    final confirmed = await showDialog<bool>(
      context: context,
      builder: (dialogContext) => AlertDialog(
        title: const Text('开始新对话？'),
        content: const Text('当前对话会保留在最近会话中，输入区将被清空。'),
        actions: [
          TextButton(
            onPressed: () => Navigator.pop(dialogContext, false),
            child: const Text('取消'),
          ),
          FilledButton(
            onPressed: () => Navigator.pop(dialogContext, true),
            child: const Text('新对话'),
          ),
        ],
      ),
    );
    if (confirmed != true || !mounted) return;

    _screenGeneration++;
    if (widget.runtime == null) {
      _runtime?.dispose();
    }
    setState(() {
      _messages.clear();
      _runtime = null;
      _streamingIndex = null;
      _isGenerating = false;
      _isConfirming = false;
      _visualState = AgentVisualState.ready;
      _sessionId = createAgentSessionId();
      _sessionCreatedAtMs = DateTime.now().millisecondsSinceEpoch;
      _restoredModelMessages = const [];
      _firstUserText = null;
      _suppressInitialPrompt = true;
      _inputController.clear();
    });
    await _initRuntime();
  }

  String _extractAssistantContent(Object? response) {
    if (response is Map &&
        response['choices'] is List &&
        (response['choices'] as List).isNotEmpty) {
      final choice = (response['choices'] as List).first;
      if (choice is Map && choice['message'] is Map) {
        final content = (choice['message'] as Map)['content'];
        if (content is String) return content;
      }
    }
    return '';
  }

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);

    return Scaffold(
      appBar: AppBar(
        elevation: 0,
        scrolledUnderElevation: 0,
        backgroundColor: theme.colorScheme.surface,
        leading: IconButton(
          icon: const Icon(Icons.arrow_back),
          tooltip: '返回主屏',
          onPressed: () => Navigator.of(context).pop(),
        ),
        title: Row(
          children: [
            AgentAvatarEmblem(
              size: 32,
              state: _visualState,
            ),
            10.hBox,
            Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                const Text(
                  'FuFuJiii',
                  style: TextStyle(fontSize: 16, fontWeight: FontWeight.w700),
                ),
                Text(
                  _statusSubtitle(),
                  style: TextStyle(
                    fontSize: 11,
                    color: theme.colorScheme.onSurfaceVariant
                        .withValues(alpha: 0.7),
                  ),
                ),
              ],
            ),
          ],
        ),
        actions: [
          IconButton(
            icon: const Icon(Icons.cleaning_services_outlined, size: 20),
            tooltip: '开始新对话',
            onPressed: _resetConversation,
          ),
          IconButton(
            icon: const Icon(Icons.tune_outlined, size: 21),
            tooltip: '设置与能力',
            onPressed: () async {
              await Navigator.of(context)
                  .pushNamed(AppRoutes.agentSettingsPath);
              if (!mounted) return;
              _initRuntime();
            },
          ),
        ],
      ),
      body: Stack(
        children: [
          // Messages list
          Positioned.fill(
            bottom: 84, // Space for bottom capsule
            child: ListView.builder(
              controller: _scrollController,
              padding: const EdgeInsets.fromLTRB(16, 12, 16, 24),
              itemCount: _messages.length,
              itemBuilder: (context, index) {
                final msg = _messages[index];
                return AgentMessageView(
                  message: msg,
                  onConfirmProposal: _confirmProposal,
                  onCancelProposal: _cancelProposal,
                  isConfirming: _isConfirming,
                );
              },
            ),
          ),

          // Floating bottom capsule
          Positioned(
            left: 14,
            right: 14,
            bottom: 14,
            child: Column(
              mainAxisSize: MainAxisSize.min,
              children: [
                // Quick suggestion chips
                if (!_isGenerating && _messages.length <= 4)
                  SingleChildScrollView(
                    scrollDirection: Axis.horizontal,
                    padding: const EdgeInsets.only(bottom: 8),
                    child: Row(
                      children: [
                        _chip('今天手机用了多久？'),
                        6.hBox,
                        _chip('检查设备与Shizuku状态'),
                        6.hBox,
                        _chip('制定晚间学习监督规则'),
                        6.hBox,
                        _chip('查看最近提醒'),
                      ],
                    ),
                  ),

                // Capsule Input Box
                Container(
                  decoration: AgentTheme.floatingCapsuleDecoration(context),
                  padding:
                      const EdgeInsets.symmetric(horizontal: 14, vertical: 4),
                  child: Row(
                    children: [
                      Expanded(
                        child: TextField(
                          controller: _inputController,
                          focusNode: _inputFocus,
                          enabled: !_isGenerating,
                          minLines: 1,
                          maxLines: 4,
                          style: const TextStyle(fontSize: 14.5),
                          decoration: const InputDecoration(
                            hintText: '向 FuFuJiii 发出指令或询问…',
                            border: InputBorder.none,
                            isDense: true,
                            contentPadding: EdgeInsets.symmetric(vertical: 10),
                          ),
                          onSubmitted: (_) => _handleSend(),
                        ),
                      ),
                      6.hBox,
                      if (_isGenerating)
                        IconButton.filled(
                          icon: const Icon(Icons.stop, size: 20),
                          tooltip: '停止生成',
                          style: IconButton.styleFrom(
                            backgroundColor: AgentTheme.coralDanger,
                            foregroundColor: Colors.white,
                          ),
                          onPressed: _stopTurn,
                        )
                      else
                        IconButton.filled(
                          icon: const Icon(Icons.arrow_upward, size: 20),
                          tooltip: '发送',
                          style: IconButton.styleFrom(
                            backgroundColor: theme.colorScheme.primary,
                            foregroundColor: theme.colorScheme.onPrimary,
                          ),
                          onPressed: _handleSend,
                        ),
                    ],
                  ),
                ),
              ],
            ),
          ),

          // In-memory API Key prompt modal
          if (_showKeyDialog) _buildKeyDialog(),
        ],
      ),
    );
  }

  Widget _chip(String text) {
    final theme = Theme.of(context);
    return ActionChip(
      label: Text(text, style: const TextStyle(fontSize: 12)),
      backgroundColor:
          theme.colorScheme.surfaceContainerHigh.withValues(alpha: 0.8),
      padding: const EdgeInsets.symmetric(horizontal: 6, vertical: 2),
      onPressed: () {
        _inputController.text = text;
        _handleSend();
      },
    );
  }

  Widget _buildKeyDialog() {
    return Container(
      color: Colors.black54,
      alignment: Alignment.center,
      padding: const EdgeInsets.all(24),
      child: Container(
        decoration: AgentTheme.cardDecoration(context,
            color: Theme.of(context).colorScheme.surface),
        padding: const EdgeInsets.all(20),
        child: Column(
          mainAxisSize: MainAxisSize.min,
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            const Text(
              '本次会话 API 密钥',
              style: TextStyle(fontSize: 16, fontWeight: FontWeight.w700),
            ),
            8.vBox,
            const Text(
              '密钥仅保存在本次应用内存中，不会写入任何磁盘或日志文件，退出即自动销毁。',
              style: TextStyle(fontSize: 12.5, color: Colors.grey),
            ),
            14.vBox,
            TextField(
              controller: _apiKeyController,
              obscureText: true,
              autofocus: true,
              decoration: const InputDecoration(
                labelText: 'API Key',
                border: OutlineInputBorder(),
                isDense: true,
              ),
            ),
            16.vBox,
            Row(
              mainAxisAlignment: MainAxisAlignment.end,
              children: [
                TextButton(
                  onPressed: () => setState(() => _showKeyDialog = false),
                  child: const Text('取消'),
                ),
                10.hBox,
                FilledButton(
                  onPressed: () {
                    final key = _apiKeyController.text.trim();
                    if (key.isEmpty) return;
                    setState(() {
                      _applySessionApiKey(key);
                      _showKeyDialog = false;
                    });
                    if (_inputController.text.isNotEmpty) {
                      _handleSend();
                    }
                  },
                  child: const Text('进入会话'),
                ),
              ],
            ),
          ],
        ),
      ),
    );
  }

  String _statusSubtitle() => switch (_visualState) {
        AgentVisualState.unconfigured => '端点未配置',
        AgentVisualState.ready => '在线待命',
        AgentVisualState.thinking => '思考处理中',
        AgentVisualState.awaitingConfirmation => '等待授权',
        AgentVisualState.degraded => '受限',
      };
}
