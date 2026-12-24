import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:mindful/config/navigation/app_routes.dart';
import 'package:mindful/core/enums/item_position.dart';
import 'package:mindful/core/extensions/ext_num.dart';
import 'package:mindful/models/permissions_model.dart';
import 'package:mindful/providers/system/permissions_provider.dart';
import 'package:mindful/ui/common/content_section_header.dart';
import 'package:mindful/ui/common/default_list_tile.dart';
import 'package:mindful/ui/common/rounded_container.dart';
import 'package:mindful/ui/common/styled_text.dart';

/// One place that shows the real permission state of every capability the
/// assistant relies on. Each row is either granted, revocable or opens the
/// system page; nothing here claims a grant that the platform did not report.
class AssistantPermissionsScreen extends ConsumerStatefulWidget {
  const AssistantPermissionsScreen({super.key});

  @override
  ConsumerState<AssistantPermissionsScreen> createState() =>
      _AssistantPermissionsScreenState();
}

class _AssistantPermissionsScreenState
    extends ConsumerState<AssistantPermissionsScreen>
    with WidgetsBindingObserver {
  PermissionsModel? _permissions;
  bool _loading = true;
  String? _error;

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addObserver(this);
    _refresh();
  }

  @override
  void dispose() {
    WidgetsBinding.instance.removeObserver(this);
    super.dispose();
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    // Coming back from a system settings page must re-read, not assume.
    if (state == AppLifecycleState.resumed) _refresh();
  }

  /// Opens the Shizuku capability page and re-reads permissions on return.
  ///
  /// Granting inside that route never backgrounds the app, so
  /// [didChangeAppLifecycleState] does not fire; without this the list would
  /// keep showing the pre-grant state until a manual refresh.
  Future<void> _openShizuku() async {
    if (!mounted) return;
    await Navigator.of(context).pushNamed<void>(AppRoutes.shizukuPath);
    if (!mounted) return;
    await _refresh();
  }

  Future<void> _refresh() async {
    if (!mounted) return;
    setState(() => _loading = true);
    try {
      final perms =
          await ref.read(permissionProvider.notifier).fetchPermissionsStatus();
      if (!mounted) return;
      setState(() {
        _permissions = perms;
        _error = null;
      });
    } catch (e) {
      if (!mounted) return;
      setState(() => _error = '读取权限状态失败：$e');
    } finally {
      if (mounted) setState(() => _loading = false);
    }
  }

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    final perms = _permissions;
    return Scaffold(
      appBar: AppBar(
        title: const Text('权限'),
        actions: [
          IconButton(
            tooltip: '重新读取',
            onPressed: _loading ? null : _refresh,
            icon: const Icon(Icons.refresh),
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
                child: Text(_error!,
                    style:
                        TextStyle(color: theme.colorScheme.onErrorContainer)),
              ),
            const RoundedContainer(
                width: double.infinity,
                padding: EdgeInsets.all(16),
                color: Colors.transparent,
                alignment: Alignment.centerLeft,
                child: StyledText(
                  '这里显示逐项真实状态。没有「已获得全部权限」这种概括说法；'
                  '未授予的项会明确标出，点击可进入对应的系统设置。',
                  isSubtitle: true,
                  height: 1.6,
                )),
            const ContentSectionHeader(title: '监督与提醒'),
            ..._block(
              perms,
              [
                _Perm(
                  title: '使用情况访问',
                  subtitle: '识别当前前台应用，是本地监督的基础',
                  granted: perms?.haveUsageAccessPermission,
                  required: true,
                  ask: () => ref
                      .read(permissionProvider.notifier)
                      .askUsageAccessPermission(),
                ),
                _Perm(
                  title: '通知权限',
                  subtitle: '发送任务和应用使用提醒',
                  granted: perms?.haveNotificationPermission,
                  required: true,
                  ask: () => ref
                      .read(permissionProvider.notifier)
                      .askNotificationPermission(),
                ),
                _Perm(
                  title: '精确闹钟',
                  subtitle: '按点触发提醒；关闭后系统可能延迟',
                  granted: perms?.haveAlarmsPermission,
                  ask: () => ref
                      .read(permissionProvider.notifier)
                      .askExactAlarmPermission(),
                ),
                _Perm(
                  title: '勿扰访问',
                  // 只描述真实能力：该权限用于切换系统勿扰状态，
                  // 提醒频道未开启 bypassDnd，所以不会自动穿透。
                  subtitle: '供专注与就寝切换系统勿扰；不会让提醒自动穿透',
                  granted: perms?.haveDndPermission,
                  ask: () =>
                      ref.read(permissionProvider.notifier).askDndPermission(),
                  manualHint: 'vivo 等机型无法通过 ADB/Shizuku 授予，需要手动在系统设置里开启。',
                ),
                _Perm(
                  title: '忽略电池优化',
                  subtitle: '避免系统在后台杀掉监督服务',
                  granted: perms?.haveIgnoreOptimizationPermission,
                  ask: () => ref
                      .read(permissionProvider.notifier)
                      .askIgnoreBatteryOptimizationPermission(),
                ),
              ],
            ),
            const ContentSectionHeader(title: '限制工具'),
            ..._block(
              perms,
              [
                _Perm(
                  title: '悬浮窗',
                  subtitle: '用于已有的应用限制与拦截页',
                  granted: perms?.haveDisplayOverlayPermission,
                  ask: () => ref
                      .read(permissionProvider.notifier)
                      .askDisplayOverlayPermission(),
                ),
                _Perm(
                  title: '无障碍服务',
                  subtitle: '识别页面控件；短内容拦截依赖它',
                  granted: perms?.haveAccessibilityPermission,
                  ask: () => ref
                      .read(permissionProvider.notifier)
                      .askAccessibilityPermission(),
                ),
                _Perm(
                  title: '通知访问',
                  subtitle: '读取通知并做批量概括',
                  granted: perms?.haveNotificationAccessPermission,
                  ask: () => ref
                      .read(permissionProvider.notifier)
                      .askNotificationAccessPermission(),
                ),
                _Perm(
                  title: '设备管理员',
                  subtitle: '可选的防卸载能力',
                  granted: perms?.haveAdminPermission,
                  ask: () => ref
                      .read(permissionProvider.notifier)
                      .askAdminPermission(),
                ),
                _Perm(
                  title: 'VPN',
                  subtitle: '仅原产品的网站统计需要，非必需',
                  granted: perms?.haveVpnPermission,
                  ask: () =>
                      ref.read(permissionProvider.notifier).askVpnPermission(),
                ),
              ],
            ),
            const ContentSectionHeader(title: '通过 Shizuku 授予'),
            DefaultListTile(
              titleText: 'Shizuku',
              subtitleText: '可代你授予上面的部分权限；每次重启后需先重开 Shizuku',
              leadingIcon: Icons.security_outlined,
              trailing: const Icon(Icons.chevron_right),
              position: ItemPosition.fit,
              // Await the route: granting inside Shizuku does not leave the
              // foreground, so lifecycle resume never fires and the list would
              // keep showing pre-grant values.
              onPressed: () => _openShizuku(),
            ),
            10.vBox,
            StyledText(
              'Shizuku 不能提供开机自启。应用自己的开机恢复依赖系统的'
              ' BOOT_COMPLETED，与 Shizuku 无关。',
              isSubtitle: true,
              height: 1.5,
            ),
          ],
        ),
      ),
    );
  }

  List<Widget> _block(PermissionsModel? perms, List<_Perm> items) {
    final children = <Widget>[];
    for (var i = 0; i < items.length; i++) {
      final item = items[i];
      final position = i == 0
          ? ItemPosition.top
          : i == items.length - 1
              ? ItemPosition.bottom
              : ItemPosition.mid;
      final granted = item.granted;
      children.add(DefaultListTile(
        titleText: item.title,
        subtitleText: item.manualHint ?? item.subtitle,
        leadingIcon: granted == true
            ? Icons.check_circle_outline
            : granted == false
                ? Icons.error_outline
                : Icons.help_outline,
        accent: granted == true
            ? null
            : granted == false
                ? Theme.of(context).colorScheme.error
                : null,
        trailing: granted == true
            ? const Icon(Icons.check, size: 18)
            : TextButton(
                onPressed: _loading ? null : item.ask,
                child: Text(item.manualHint != null ? '去设置' : '授予'),
              ),
        position: position,
        enabled: !_loading,
        onPressed: _loading ? null : item.ask,
      ));
    }
    return children;
  }
}

class _Perm {
  const _Perm({
    required this.title,
    required this.subtitle,
    required this.granted,
    required this.ask,
    this.required = false,
    this.manualHint,
  });

  final String title;
  final String subtitle;
  final bool? granted;
  final VoidCallback ask;
  final bool required;
  final String? manualHint;
}
