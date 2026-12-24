import 'dart:async';
import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:mindful/config/navigation/app_routes.dart';
import 'package:mindful/core/extensions/ext_num.dart';
import 'package:mindful/features/ai_policy/ai_policy_config_store.dart';
import 'package:mindful/features/ai_policy/ai_policy_models.dart';
import 'package:mindful/features/shizuku/shizuku_api.dart';
import 'package:mindful/features/supervision/supervision_api.dart';
import 'package:mindful/providers/usage/todays_apps_usage_provider.dart';
import 'package:mindful/ui/common/rounded_container.dart';
import 'agent_chat_screen.dart';
import 'agent_identity.dart';
import 'agent_session_store.dart';
import 'agent_theme.dart';

/// Front door of FuFuJiii: A single Agent cockpit without 4-tab dashboard clutter.
///
/// Highlights the living FuFuJiii Agent, live device monitoring state, and
/// provides immediate entry into fullscreen Jarvis-style conversation.
class AgentHomeScreen extends ConsumerStatefulWidget {
  const AgentHomeScreen({
    super.key,
    this.supervisionApi,
    this.shizukuApi,
    this.configStore,
    this.sessionStore,
  });

  final SupervisionApi? supervisionApi;
  final ShizukuApi? shizukuApi;
  final AiPolicyConfigStore? configStore;
  final AgentSessionStore? sessionStore;

  @override
  ConsumerState<AgentHomeScreen> createState() => _AgentHomeScreenState();
}

class _AgentHomeScreenState extends ConsumerState<AgentHomeScreen>
    with WidgetsBindingObserver {
  late final SupervisionApi _supervisionApi;
  late final ShizukuApi _shizukuApi;
  late final AiPolicyConfigStore _configStore;
  late final AgentSessionStore _sessionStore;

  SupervisionSnapshot? _supervisionSnapshot;
  ShizukuSnapshot? _shizukuSnapshot;
  AiPolicyConfig _config = const AiPolicyConfig();
  List<AgentChatSession> _sessions = const [];
  bool _loading = true;

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addObserver(this);
    _supervisionApi = widget.supervisionApi ?? SupervisionApi();
    _shizukuApi = widget.shizukuApi ?? ShizukuApi();
    _configStore = widget.configStore ?? FileAiPolicyConfigStore();
    _sessionStore = widget.sessionStore ?? FileAgentSessionStore();

    _refreshState();
  }

  @override
  void dispose() {
    WidgetsBinding.instance.removeObserver(this);
    super.dispose();
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    if (state == AppLifecycleState.resumed) {
      _refreshState();
    }
  }

  Future<void> _refreshState() async {
    if (!mounted) return;
    setState(() => _loading = true);
    // Session files are independent of device state; never let slow or
    // unavailable storage delay the status shown on the primary screen.
    unawaited(_refreshSessions());
    try {
      final conf = await _configStore.load();
      final sup = await _supervisionApi
          .getSnapshot()
          .timeout(const Duration(seconds: 4));
      final shiz =
          await _shizukuApi.getSnapshot().timeout(const Duration(seconds: 4));
      if (!mounted) return;
      setState(() {
        _config = conf;
        _supervisionSnapshot = sup;
        _shizukuSnapshot = shiz;
        _loading = false;
      });
    } catch (_) {
      if (!mounted) return;
      setState(() => _loading = false);
    }
  }

  Future<void> _refreshSessions() async {
    try {
      final sessions = await _sessionStore.list();
      if (!mounted) return;
      setState(() => _sessions = sessions);
    } catch (_) {
      // A broken session file must not hide device state.
    }
  }

  AgentVisualState get _agentState {
    if (_config.fullEndpointUrl.trim().isEmpty ||
        _config.model.trim().isEmpty) {
      return AgentVisualState.unconfigured;
    }
    final supervisionActive = _supervisionSnapshot?.enabled == true ||
        _supervisionSnapshot?.serviceRunning == true;
    final supervisionDegraded = supervisionActive &&
        ((_supervisionSnapshot?.usageAccess != true) ||
            (_supervisionSnapshot?.notificationsAllowed != true) ||
            (_supervisionSnapshot?.serviceRunning != true));
    final shizukuDegraded = _shizukuSnapshot?.state == 'error';
    if (supervisionDegraded || shizukuDegraded) {
      return AgentVisualState.degraded;
    }
    return AgentVisualState.ready;
  }

  void _openChat([String? prompt, String? sessionId]) {
    Navigator.of(context)
        .push(
          MaterialPageRoute(
            builder: (_) => AgentChatScreen(
              initialPrompt: prompt,
              configStore: _configStore,
              sessionId: sessionId,
              sessionStore: _sessionStore,
            ),
          ),
        )
        .then((_) => _refreshState());
  }

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    final isDark = theme.brightness == Brightness.dark;

    // Usage data from existing provider
    final usageAsync = ref.watch(todaysAppsUsageProvider);
    final totalScreenSeconds = usageAsync.maybeWhen(
      data: (data) => data.values.fold<int>(0, (sum, u) => sum + u.screenTime),
      orElse: () => null,
    );
    final usageAuthoritative =
        _supervisionSnapshot?.usageAccess == true && totalScreenSeconds != null;

    return Scaffold(
      backgroundColor:
          isDark ? AgentTheme.slateDarkBg : theme.colorScheme.surface,
      appBar: AppBar(
        elevation: 0,
        scrolledUnderElevation: 0,
        backgroundColor: Colors.transparent,
        title: Row(
          mainAxisSize: MainAxisSize.min,
          children: [
            Container(
              width: 10,
              height: 10,
              decoration: BoxDecoration(
                color: _agentState == AgentVisualState.ready
                    ? AgentTheme.cyanAccent
                    : AgentTheme.amberWarning,
                shape: BoxShape.circle,
                boxShadow: [
                  BoxShadow(
                    color: (_agentState == AgentVisualState.ready
                            ? AgentTheme.cyanAccent
                            : AgentTheme.amberWarning)
                        .withValues(alpha: 0.5),
                    blurRadius: 8,
                  ),
                ],
              ),
            ),
            8.hBox,
            const Text(
              'FUFUJIII',
              style: TextStyle(
                letterSpacing: 1.5,
                fontSize: 16,
                fontWeight: FontWeight.w800,
              ),
            ),
          ],
        ),
        actions: [
          IconButton(
            icon: const Icon(Icons.tune_outlined),
            tooltip: '智能体与能力设置',
            onPressed: () => Navigator.of(context)
                .pushNamed(AppRoutes.agentSettingsPath)
                .then((_) => _refreshState()),
          ),
        ],
      ),
      body: RefreshIndicator(
        onRefresh: _refreshState,
        child: ListView(
          padding: const EdgeInsets.symmetric(horizontal: 20, vertical: 12),
          children: [
            if (_loading) const LinearProgressIndicator(minHeight: 2),
            20.vBox,
            // Hero: Single Agent Emblem & Status
            Center(
              child: Column(
                children: [
                  AgentAvatarEmblem(
                    size: 96,
                    state: _agentState,
                    onTap: () => _openChat(),
                  ),
                  16.vBox,
                  const Text(
                    'FuFuJiii',
                    style: TextStyle(
                      fontSize: 26,
                      fontWeight: FontWeight.w700,
                      letterSpacing: -0.5,
                    ),
                  ),
                  4.vBox,
                  Text(
                    '个人终端智能体 · 随时待命',
                    style: TextStyle(
                      fontSize: 13,
                      color: theme.colorScheme.onSurfaceVariant
                          .withValues(alpha: 0.8),
                    ),
                  ),
                  12.vBox,
                  _statusPill(theme),
                ],
              ),
            ),
            32.vBox,
            // Primary Action: Open Fullscreen Chat
            FilledButton.icon(
              onPressed: () => _openChat(),
              style: FilledButton.styleFrom(
                backgroundColor: theme.colorScheme.primary,
                foregroundColor: theme.colorScheme.onPrimary,
                padding: const EdgeInsets.symmetric(vertical: 16),
                shape: RoundedRectangleBorder(
                  borderRadius: BorderRadius.circular(AgentTheme.capsuleRadius),
                ),
                elevation: 4,
              ),
              icon: const Icon(Icons.chat_bubble_outline, size: 20),
              label: const Text(
                '进入对话终端',
                style: TextStyle(fontSize: 15, fontWeight: FontWeight.w600),
              ),
            ),
            16.vBox,
            // Quick Prompt Suggestions
            Wrap(
              spacing: 8,
              runSpacing: 8,
              alignment: WrapAlignment.center,
              children: [
                _promptChip('今天手机用了多久？'),
                _promptChip('检查权限与Shizuku状态'),
                _promptChip('制定晚间学习规则'),
                _promptChip('读取最近的监督提醒'),
              ],
            ),
            28.vBox,
            if (_sessions.isNotEmpty) ...[
              Text(
                '最近会话',
                style: TextStyle(
                  fontSize: 12,
                  fontWeight: FontWeight.w700,
                  color: theme.colorScheme.primary,
                  letterSpacing: 0.5,
                ),
              ),
              10.vBox,
              for (final session in _sessions.take(3)) ...[
                _recentSessionTile(theme, session),
                8.vBox,
              ],
              20.vBox,
            ],
            // Mindful Sensory Glance Card (Real device state)
            Text(
              '本机感官与监控',
              style: TextStyle(
                fontSize: 12,
                fontWeight: FontWeight.w700,
                color: theme.colorScheme.primary,
                letterSpacing: 0.5,
              ),
            ),
            10.vBox,
            _glanceOverviewCard(
              theme,
              usageAuthoritative ? totalScreenSeconds : null,
            ),
            24.vBox,
            // Bottom capability shortcut
            OutlinedButton.icon(
              onPressed: () => Navigator.of(context)
                  .pushNamed(AppRoutes.agentSettingsPath)
                  .then((_) => _refreshState()),
              style: OutlinedButton.styleFrom(
                padding: const EdgeInsets.symmetric(vertical: 13),
                shape: RoundedRectangleBorder(
                  borderRadius: BorderRadius.circular(14),
                ),
              ),
              icon: const Icon(Icons.settings_suggest_outlined, size: 18),
              label: const Text('管理智能体能力与规则'),
            ),
            20.vBox,
          ],
        ),
      ),
    );
  }

  Widget _statusPill(ThemeData theme) {
    final (label, color) = switch (_agentState) {
      AgentVisualState.unconfigured => ('待配置 AI 端点', Colors.grey),
      AgentVisualState.ready => ('智能体就绪 · 全功能运行', AgentTheme.cyanAccent),
      AgentVisualState.thinking => ('处理中', AgentTheme.indigoAccent),
      AgentVisualState.awaitingConfirmation => (
          '有待批准提案',
          AgentTheme.amberWarning
        ),
      AgentVisualState.degraded => ('后台权限或服务未启动', AgentTheme.coralDanger),
    };

    return Container(
      padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 5),
      decoration: BoxDecoration(
        color: color.withValues(alpha: 0.12),
        borderRadius: BorderRadius.circular(20),
        border: Border.all(color: color.withValues(alpha: 0.4), width: 1),
      ),
      child: Row(
        mainAxisSize: MainAxisSize.min,
        children: [
          Icon(Icons.circle, size: 7, color: color),
          6.hBox,
          Text(
            label,
            style: TextStyle(
              fontSize: 11.5,
              fontWeight: FontWeight.w600,
              color: color,
            ),
          ),
        ],
      ),
    );
  }

  Widget _recentSessionTile(ThemeData theme, AgentChatSession session) {
    return Material(
      color: theme.colorScheme.surfaceContainer,
      borderRadius: BorderRadius.circular(AgentTheme.cardRadius),
      child: InkWell(
        borderRadius: BorderRadius.circular(AgentTheme.cardRadius),
        onTap: () => _openChat(null, session.id),
        child: Padding(
          padding: const EdgeInsets.symmetric(horizontal: 14, vertical: 12),
          child: Row(
            children: [
              Icon(
                Icons.forum_outlined,
                size: 18,
                color: theme.colorScheme.primary,
              ),
              10.hBox,
              Expanded(
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Text(
                      session.title,
                      maxLines: 1,
                      overflow: TextOverflow.ellipsis,
                      style: const TextStyle(
                        fontSize: 13.5,
                        fontWeight: FontWeight.w600,
                      ),
                    ),
                    const SizedBox(height: 2),
                    Text(
                      '${session.messages.length} 条消息 · ${_relativeTime(session.updatedAtMs)}',
                      style: TextStyle(
                        fontSize: 11,
                        color: theme.colorScheme.onSurfaceVariant,
                      ),
                    ),
                  ],
                ),
              ),
              Icon(
                Icons.chevron_right,
                size: 18,
                color: theme.colorScheme.onSurfaceVariant,
              ),
            ],
          ),
        ),
      ),
    );
  }

  String _relativeTime(int atMs) {
    final diff = DateTime.now().millisecondsSinceEpoch - atMs;
    if (diff < const Duration(minutes: 1).inMilliseconds) return '刚刚';
    if (diff < const Duration(hours: 1).inMilliseconds) {
      return '${diff ~/ const Duration(minutes: 1).inMilliseconds} 分钟前';
    }
    if (diff < const Duration(days: 1).inMilliseconds) {
      return '${diff ~/ const Duration(hours: 1).inMilliseconds} 小时前';
    }
    return '${diff ~/ const Duration(days: 1).inMilliseconds} 天前';
  }

  Widget _promptChip(String prompt) {
    final theme = Theme.of(context);
    return ActionChip(
      label: Text(prompt, style: const TextStyle(fontSize: 12)),
      backgroundColor:
          theme.colorScheme.surfaceContainerHigh.withValues(alpha: 0.7),
      side: BorderSide.none,
      shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(16)),
      onPressed: () => _openChat(prompt),
    );
  }

  Widget _glanceOverviewCard(ThemeData theme, int? screenSeconds) {
    final sup = _supervisionSnapshot;
    final shiz = _shizukuSnapshot;

    final timeDisplay = screenSeconds == null
        ? '暂不可确认'
        : screenSeconds >= 3600
            ? '${screenSeconds ~/ 3600}时${(screenSeconds % 3600) ~/ 60}分'
            : '${screenSeconds ~/ 60}分钟';

    final ruleCount = sup?.rules.length;
    final serviceRunning = sup?.serviceRunning;
    final shizukuReady = shiz?.permissionGranted;
    final shizukuState = shiz?.state;

    return RoundedContainer(
      width: double.infinity,
      padding: const EdgeInsets.all(16),
      color: theme.colorScheme.surfaceContainer,
      borderRadius: BorderRadius.circular(AgentTheme.cardRadius),
      child: Column(
        children: [
          Row(
            children: [
              Expanded(
                child: _glanceItem(
                  icon: Icons.hourglass_bottom,
                  title: '今日屏幕',
                  value: timeDisplay,
                  subtitle: screenSeconds == null ? '无有效读取' : '今日系统记录',
                  color: AgentTheme.cyanAccent,
                ),
              ),
              Container(
                width: 1,
                height: 48,
                color: theme.dividerColor.withValues(alpha: 0.2),
              ),
              Expanded(
                child: _glanceItem(
                  icon: Icons.notifications_active_outlined,
                  title: '监督服务',
                  value: serviceRunning == null
                      ? '待确认'
                      : serviceRunning
                          ? '运行中'
                          : '未开启',
                  subtitle: ruleCount == null ? '规则状态待确认' : '$ruleCount 条本地规则',
                  color: serviceRunning == true
                      ? AgentTheme.cyanAccent
                      : Colors.grey,
                ),
              ),
              Container(
                width: 1,
                height: 48,
                color: theme.dividerColor.withValues(alpha: 0.2),
              ),
              Expanded(
                child: _glanceItem(
                  icon: Icons.shield_outlined,
                  title: 'Shizuku',
                  value: shizukuReady == null
                      ? '待确认'
                      : shizukuReady
                          ? '已授权'
                          : '未授权',
                  subtitle: shizukuState == 'unsupported'
                      ? '设备不支持'
                      : shizukuReady == true
                          ? '可调用增强能力'
                          : shizukuState == 'notRunning'
                              ? '服务未运行'
                              : '需在 Shizuku 页处理',
                  color: shizukuReady == true
                      ? AgentTheme.cyanAccent
                      : AgentTheme.amberWarning,
                ),
              ),
            ],
          ),
        ],
      ),
    );
  }

  Widget _glanceItem({
    required IconData icon,
    required String title,
    required String value,
    required String subtitle,
    required Color color,
  }) {
    return Padding(
      padding: const EdgeInsets.symmetric(horizontal: 8),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.center,
        children: [
          Icon(icon, size: 18, color: color),
          4.vBox,
          Text(
            value,
            style: const TextStyle(fontSize: 13.5, fontWeight: FontWeight.w700),
            maxLines: 1,
            overflow: TextOverflow.ellipsis,
          ),
          2.vBox,
          Text(
            subtitle,
            style: const TextStyle(fontSize: 10.5, color: Colors.grey),
            maxLines: 1,
            overflow: TextOverflow.ellipsis,
          ),
        ],
      ),
    );
  }
}
