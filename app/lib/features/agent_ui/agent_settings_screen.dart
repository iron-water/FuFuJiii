import 'package:flutter/material.dart';
import 'package:mindful/config/navigation/app_routes.dart';
import 'package:mindful/core/enums/item_position.dart';
import 'package:mindful/core/extensions/ext_num.dart';
import 'package:mindful/features/ai_policy/ai_policy_config_store.dart';
import 'package:mindful/features/ai_policy/ai_policy_models.dart';
import 'package:mindful/ui/common/content_section_header.dart';
import 'package:mindful/ui/common/default_list_tile.dart';
import 'package:mindful/ui/common/rounded_container.dart';
import 'package:mindful/ui/common/styled_text.dart';
import 'agent_identity.dart';
import 'agent_theme.dart';

/// Replaces Mindful's cluttered legacy settings with an organized Jarvis capability center.
///
/// Subsections cleanly organize:
/// 1. Agent Identity & Appearance
/// 2. Model & Endpoints
/// 3. Native Sensory & High-Privilege Tools
/// 4. Privacy & Data
/// 5. About & Upstream Attribution
class AgentSettingsScreen extends StatefulWidget {
  const AgentSettingsScreen({
    super.key,
    this.configStore,
  });

  final AiPolicyConfigStore? configStore;

  @override
  State<AgentSettingsScreen> createState() => _AgentSettingsScreenState();
}

class _AgentSettingsScreenState extends State<AgentSettingsScreen> {
  late final AiPolicyConfigStore _configStore;
  late final TextEditingController _endpointController;
  late final TextEditingController _modelController;

  bool _loading = true;
  bool _saving = false;
  String? _statusMessage;

  @override
  void initState() {
    super.initState();
    _configStore = widget.configStore ?? FileAiPolicyConfigStore();
    _endpointController = TextEditingController();
    _modelController = TextEditingController();
    _loadConfig();
  }

  @override
  void dispose() {
    _endpointController.dispose();
    _modelController.dispose();
    super.dispose();
  }

  Future<void> _loadConfig() async {
    setState(() => _loading = true);
    try {
      final conf = await _configStore.load();
      if (!mounted) return;
      setState(() {
        _endpointController.text = conf.fullEndpointUrl;
        _modelController.text = conf.model;
        _loading = false;
      });
    } catch (_) {
      if (!mounted) return;
      setState(() => _loading = false);
    }
  }

  Future<void> _saveConfig() async {
    final endpoint = _endpointController.text.trim();
    final model = _modelController.text.trim();

    if (endpoint.isNotEmpty && !endpoint.startsWith('https://')) {
      ScaffoldMessenger.of(context).showSnackBar(
        const SnackBar(
            content:
                Text('端点必须为完整 HTTPS 格式（如 https://.../v1/chat/completions）')),
      );
      return;
    }

    setState(() => _saving = true);
    try {
      final next = AiPolicyConfig(fullEndpointUrl: endpoint, model: model);
      await _configStore.save(next);
      if (!mounted) return;
      setState(() {
        _saving = false;
        _statusMessage = '模型端点配置已保存';
      });
      ScaffoldMessenger.of(context).showSnackBar(
        const SnackBar(content: Text('模型与端点配置已持久化保存')),
      );
    } catch (e) {
      if (!mounted) return;
      setState(() => _saving = false);
      ScaffoldMessenger.of(context).showSnackBar(
        SnackBar(content: Text('保存失败：$e')),
      );
    }
  }

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);

    return Scaffold(
      appBar: AppBar(
        title: const Text('智能体设置与能力'),
        elevation: 0,
      ),
      body: ListView(
        padding: const EdgeInsets.symmetric(horizontal: 16, vertical: 12),
        children: [
          if (_loading) const LinearProgressIndicator(minHeight: 2),
          // 1. Agent 身份
          const ContentSectionHeader(title: '智能体身份'),
          RoundedContainer(
            width: double.infinity,
            padding: const EdgeInsets.all(16),
            color: theme.colorScheme.surfaceContainer,
            borderRadius: BorderRadius.circular(AgentTheme.cardRadius),
            child: Row(
              children: [
                const AgentAvatarEmblem(size: 48),
                14.hBox,
                Expanded(
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      const Text(
                        'FuFuJiii',
                        style: TextStyle(
                            fontSize: 16, fontWeight: FontWeight.w700),
                      ),
                      2.vBox,
                      Text(
                        '单机私有 · 保护机主数据',
                        style: TextStyle(
                          fontSize: 12,
                          color: theme.colorScheme.onSurfaceVariant
                              .withValues(alpha: 0.8),
                        ),
                      ),
                    ],
                  ),
                ),
              ],
            ),
          ),

          // 2. 模型与端点
          const ContentSectionHeader(title: 'AI 模型与端点'),
          RoundedContainer(
            width: double.infinity,
            padding: const EdgeInsets.all(16),
            color: theme.colorScheme.surfaceContainer,
            borderRadius: BorderRadius.circular(AgentTheme.cardRadius),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                TextField(
                  controller: _endpointController,
                  style: const TextStyle(fontSize: 13.5),
                  decoration: const InputDecoration(
                    labelText: 'HTTPS 端点 URL',
                    hintText: 'https://api.openai.com/v1/chat/completions',
                    isDense: true,
                    border: OutlineInputBorder(),
                  ),
                ),
                12.vBox,
                TextField(
                  controller: _modelController,
                  style: const TextStyle(fontSize: 13.5),
                  decoration: const InputDecoration(
                    labelText: '模型名称 (Model)',
                    hintText: 'gpt-4o-mini / deepseek-chat',
                    isDense: true,
                    border: OutlineInputBorder(),
                  ),
                ),
                12.vBox,
                Row(
                  mainAxisAlignment: MainAxisAlignment.spaceBetween,
                  children: [
                    const Text(
                      '密钥仅会话内存暂存，不落盘。',
                      style: TextStyle(fontSize: 11, color: Colors.grey),
                    ),
                    FilledButton.tonal(
                      onPressed: _saving ? null : _saveConfig,
                      child: Text(_saving ? '保存中…' : '保存配置'),
                    ),
                  ],
                ),
                if (_statusMessage != null) ...[
                  8.vBox,
                  Text(
                    _statusMessage!,
                    style: TextStyle(
                      fontSize: 12,
                      color: Theme.of(context).colorScheme.primary,
                    ),
                  ),
                ],
              ],
            ),
          ),

          // 3. 本机高权限能力
          const ContentSectionHeader(title: '本机高权限能力'),
          DefaultListTile(
            titleText: '本地规则监督',
            subtitleText: '查看规则、时间段、放行状态与操作记录',
            leadingIcon: Icons.notifications_active_outlined,
            trailing: const Icon(Icons.chevron_right),
            position: ItemPosition.top,
            onPressed: () =>
                Navigator.of(context).pushNamed(AppRoutes.supervisionPath),
          ),
          DefaultListTile(
            titleText: 'Shizuku 权限增强',
            subtitleText: '免电脑单机授权：通知、无障碍、悬浮窗、闹钟',
            leadingIcon: Icons.shield_outlined,
            trailing: const Icon(Icons.chevron_right),
            position: ItemPosition.mid,
            onPressed: () =>
                Navigator.of(context).pushNamed(AppRoutes.shizukuPath),
          ),
          DefaultListTile(
            titleText: '系统权限总览',
            subtitleText: '逐项查看 UsageStats、Notification 等系统授权',
            leadingIcon: Icons.verified_user_outlined,
            trailing: const Icon(Icons.chevron_right),
            position: ItemPosition.mid,
            onPressed: () =>
                Navigator.of(context).pushNamed(AppRoutes.permissionsPath),
          ),
          DefaultListTile(
            titleText: '勿扰与后台存活指南',
            subtitleText: 'vivo 等机型无法自动授权的配置指引',
            leadingIcon: Icons.do_not_disturb_on_outlined,
            trailing: const Icon(Icons.chevron_right),
            position: ItemPosition.mid,
            onPressed: () =>
                Navigator.of(context).pushNamed(AppRoutes.dndHelpPath),
          ),
          DefaultListTile(
            titleText: '短视频限制',
            subtitleText: 'YouTube Shorts、Reels 等平台自动退出',
            leadingIcon: Icons.video_collection_outlined,
            trailing: const Icon(Icons.chevron_right),
            position: ItemPosition.mid,
            onPressed: () =>
                Navigator.of(context).pushNamed(AppRoutes.shortsBlockingPath),
          ),
          DefaultListTile(
            titleText: '应用与分组屏蔽',
            subtitleText: '时长上限与防沉迷黑名单',
            leadingIcon: Icons.lock_clock_outlined,
            trailing: const Icon(Icons.chevron_right),
            position: ItemPosition.mid,
            onPressed: () => Navigator.of(context)
                .pushNamed(AppRoutes.restrictionGroupsPath),
          ),
          DefaultListTile(
            titleText: '备用经典四栏仪表盘',
            subtitleText: '打开兼容模式的经典仪表盘视图',
            leadingIcon: Icons.dashboard_outlined,
            trailing: const Icon(Icons.chevron_right),
            position: ItemPosition.bottom,
            onPressed: () => Navigator.of(context).pushNamed(
              AppRoutes.legacyHomePath,
              arguments: {'tab': 0},
            ),
          ),

          // 4. 隐私与数据
          const ContentSectionHeader(title: '数据与存储'),
          DefaultListTile(
            titleText: '数据库备份与恢复',
            subtitleText: '导出本地 SQLite 数据库或从备份恢复',
            leadingIcon: Icons.backup_outlined,
            trailing: const Icon(Icons.chevron_right),
            position: ItemPosition.top,
            onPressed: () => Navigator.of(context).pushNamed(
              AppRoutes.settingsPath,
              arguments: {'tab': 1},
            ),
          ),
          DefaultListTile(
            titleText: '系统外观与主题',
            subtitleText: '颜色种子、AMOLED 纯黑模式、语言',
            leadingIcon: Icons.palette_outlined,
            trailing: const Icon(Icons.chevron_right),
            position: ItemPosition.bottom,
            onPressed: () => Navigator.of(context).pushNamed(
              AppRoutes.settingsPath,
              arguments: {'tab': 0},
            ),
          ),

          // 5. 关于与许可
          const ContentSectionHeader(title: '关于 FuFuJiii'),
          RoundedContainer(
            width: double.infinity,
            padding: const EdgeInsets.all(16),
            color: theme.colorScheme.surfaceContainer,
            borderRadius: BorderRadius.circular(AgentTheme.cardRadius),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                const StyledText(
                  'FuFuJiii 本机智能体 (v1.2.0)\n'
                  '基于 Mindful 二次开发，严格遵守 GPL-2.0 开源许可。',
                  fontSize: 13,
                  height: 1.5,
                ),
                8.vBox,
                const StyledText(
                  '所有监控数据、行为事件、规则均仅存在于您的手机本地；'
                  'AI 决策由您直接对话调用，不会擅自上云或外泄。',
                  isSubtitle: true,
                  height: 1.5,
                ),
              ],
            ),
          ),
          24.vBox,
        ],
      ),
    );
  }
}
