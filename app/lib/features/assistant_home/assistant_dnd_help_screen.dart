import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:mindful/core/enums/item_position.dart';
import 'package:mindful/core/extensions/ext_num.dart';
import 'package:mindful/providers/system/permissions_provider.dart';
import 'package:mindful/ui/common/content_section_header.dart';
import 'package:mindful/ui/common/default_list_tile.dart';
import 'package:mindful/ui/common/rounded_container.dart';
import 'package:mindful/ui/common/styled_text.dart';

/// Explains why Do Not Disturb access cannot be granted automatically and what
/// the user has to do by hand on OEM builds that block programmatic grants.
class AssistantDndHelpScreen extends ConsumerStatefulWidget {
  const AssistantDndHelpScreen({super.key});

  @override
  ConsumerState<AssistantDndHelpScreen> createState() =>
      _AssistantDndHelpScreenState();
}

class _AssistantDndHelpScreenState extends ConsumerState<AssistantDndHelpScreen>
    with WidgetsBindingObserver {
  bool? _granted;
  bool _checking = true;

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addObserver(this);
    _check();
  }

  @override
  void dispose() {
    WidgetsBinding.instance.removeObserver(this);
    super.dispose();
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    // Returning from system settings must re-read, never assume success.
    if (state == AppLifecycleState.resumed) _check();
  }

  Future<void> _check() async {
    if (!mounted) return;
    setState(() => _checking = true);
    try {
      final perms =
          await ref.read(permissionProvider.notifier).fetchPermissionsStatus();
      if (!mounted) return;
      setState(() => _granted = perms.haveDndPermission);
    } catch (_) {
      if (!mounted) return;
      setState(() => _granted = null);
    } finally {
      if (mounted) setState(() => _checking = false);
    }
  }

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    final granted = _granted;
    return Scaffold(
      appBar: AppBar(title: const Text('勿扰访问')),
      body: ListView(
        padding: const EdgeInsets.fromLTRB(16, 8, 16, 32),
        children: [
          RoundedContainer(
            width: double.infinity,
            margin: const EdgeInsets.only(top: 8),
            padding: const EdgeInsets.all(18),
            color: granted == true
                ? theme.colorScheme.secondaryContainer
                : theme.colorScheme.surfaceContainerHigh,
            alignment: Alignment.centerLeft,
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Row(
                  children: [
                    Icon(
                      granted == true
                          ? Icons.check_circle_outline
                          : granted == false
                              ? Icons.error_outline
                              : Icons.help_outline,
                      size: 20,
                      color: granted == true
                          ? theme.colorScheme.primary
                          : theme.colorScheme.error,
                    ),
                    8.hBox,
                    Text(
                      _checking
                          ? '正在读取…'
                          : granted == true
                              ? '已授予'
                              : granted == false
                                  ? '尚未授予'
                                  : '状态未确认',
                      style: const TextStyle(fontWeight: FontWeight.w600),
                    ),
                  ],
                ),
                10.vBox,
                const StyledText(
                  '这个权限让 FuFuJiii 能读取和修改系统勿扰状态，'
                  '专注与就寝流程用它来切换勿扰。\n\n'
                  '它不会让监督提醒自动穿透勿扰：提醒频道没有开启「绕过勿扰」，'
                  '所以勿扰生效期间，到点提醒仍可能被系统静音。',
                  height: 1.6,
                ),
              ],
            ),
          ),
          const ContentSectionHeader(title: '为什么不能自动授予'),
          DefaultListTile(
            titleText: 'ADB 与 Shizuku 都授不了',
            subtitleText: '部分厂商系统（例如 vivo）不开放通知策略访问的 appops 入口，'
                '写入会被拒绝或返回空。这不是权限配置错误。',
            leadingIcon: Icons.info_outline,
            position: ItemPosition.fit,
          ),
          DefaultListTile(
            titleText: '它不改变提醒的勿扰行为',
            subtitleText: '授予后提醒仍遵守当前勿扰策略；要让某类提醒穿透，'
                '需要系统通知设置里对该频道单独允许，或关闭勿扰。',
            leadingIcon: Icons.notifications_off_outlined,
            position: ItemPosition.mid,
          ),
          const ContentSectionHeader(title: '手动开启路径'),
          RoundedContainer(
            width: double.infinity,
            padding: const EdgeInsets.all(16),
            color: theme.colorScheme.surfaceContainer,
            alignment: Alignment.centerLeft,
            child: const Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                StyledText('1. 打开系统设置', fontSize: 13, height: 1.9),
                StyledText('2. 进入「通知与状态栏」或「声音与振动」', fontSize: 13, height: 1.9),
                StyledText('3. 找到「勿扰」', fontSize: 13, height: 1.9),
                StyledText('4. 进入「通知策略访问」或「允许应用修改勿扰」',
                    fontSize: 13, height: 1.9),
                StyledText('5. 在列表中找到 FuFuJiii 并打开', fontSize: 13, height: 1.9),
              ],
            ),
          ),
          12.vBox,
          StyledText(
            '不同厂商的入口名称不一致，找不到时可在系统设置里搜索「勿扰」。',
            isSubtitle: true,
            height: 1.5,
          ),
          const SizedBox(height: 20),
          FilledButton.tonalIcon(
            onPressed: _checking
                ? null
                : () =>
                    ref.read(permissionProvider.notifier).askDndPermission(),
            icon: const Icon(Icons.open_in_new, size: 18),
            label: const Text('前往系统设置'),
          ),
          8.vBox,
          OutlinedButton(
            onPressed: _checking ? null : _check,
            child: const Text('重新检查'),
          ),
        ],
      ),
    );
  }
}
