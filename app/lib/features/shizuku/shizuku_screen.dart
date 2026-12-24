import 'dart:async';

import 'package:fluentui_system_icons/fluentui_system_icons.dart';
import 'package:flutter/material.dart';
import 'package:flutter_animate/flutter_animate.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:mindful/core/extensions/ext_list.dart';
import 'package:mindful/core/extensions/ext_num.dart';
import 'package:mindful/core/utils/widget_utils.dart';
import 'package:mindful/ui/common/content_section_header.dart';
import 'package:mindful/ui/common/default_list_tile.dart';
import 'package:mindful/ui/common/rounded_container.dart';
import 'package:mindful/ui/common/scaffold_shell.dart';
import 'package:mindful/ui/common/styled_text.dart';
import 'package:mindful/ui/transitions/default_effects.dart';
import 'package:sliver_tools/sliver_tools.dart';

import 'shizuku_api.dart';

/// Shizuku 权限页。布局与组件遵循 Mindful 派生设计系统：
/// ScaffoldShell 折叠头 + CustomScrollView/MultiSliver + animateListOnce
/// 入场 + RoundedContainer/DefaultListTile + ColorScheme，不重造设计系统。
class ShizukuScreen extends ConsumerStatefulWidget {
  const ShizukuScreen({super.key, this.api, this.onOpenSystemSettings});
  final ShizukuApi? api;
  final FutureOr<void> Function()? onOpenSystemSettings;
  @override
  ConsumerState<ShizukuScreen> createState() => _ShizukuScreenState();
}

class _ShizukuScreenState extends ConsumerState<ShizukuScreen>
    with WidgetsBindingObserver {
  late ShizukuApi _api;
  ShizukuSnapshot? _snapshot;
  bool _busy = false;
  bool _refreshPending = false;
  int _generation = 0;
  String? _error;
  String? _notice;

  static const _names = {
    'notifications': '通知提醒',
    'usageAccess': '使用情况访问',
    'overlay': '悬浮窗',
    'exactAlarms': '精确闹钟'
  };
  static const _purposes = {
    'notifications': '显示任务和应用使用提醒。',
    'usageAccess': '识别当前使用的应用。',
    'overlay': '用于已有应用限制功能；本地监督提醒不强制要求。',
    'exactAlarms': '用于已有精确时间安排。'
  };
  static const _states = {
    'notInstalled': '未检测到 Shizuku',
    'notRunning': 'Shizuku 未运行',
    'permissionRequired': '等待你授权 FuFuJiii',
    'ready': 'Shizuku 已连接并授权',
    'unsupported': '当前版本不支持',
    'error': '连接状态未确认'
  };
  static final _icons = <String, IconData>{
    'notifications': FluentIcons.alert_20_regular,
    'usageAccess': FluentIcons.data_usage_20_regular,
    'overlay': FluentIcons.layer_20_regular,
    'exactAlarms': FluentIcons.clock_alarm_20_regular,
  };

  @override
  void initState() {
    super.initState();
    _api = widget.api ?? ShizukuApi();
    WidgetsBinding.instance.addObserver(this);
    _read();
  }

  @override
  void didUpdateWidget(ShizukuScreen oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.api != widget.api) {
      _generation++;
      _api = widget.api ?? ShizukuApi();
      _snapshot = null;
      _busy = false;
      _refreshPending = false;
      _read();
    }
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    if (state == AppLifecycleState.resumed) {
      if (_busy) {
        _refreshPending = true;
      } else {
        _read();
      }
    }
  }

  bool _current(int epoch) => mounted && epoch == _generation;

  Future<void> _read() => _run(() async {
        final epoch = _generation;
        final snapshot = await _api.getSnapshot();
        if (_current(epoch)) _snapshot = snapshot;
      });

  Future<void> _run(Future<void> Function() operation) async {
    if (_busy) return;
    final epoch = ++_generation;
    setState(() {
      _busy = true;
      _error = null;
      _notice = null;
    });
    try {
      await operation();
    } catch (_) {
      if (_current(epoch)) _error = '未能确认操作结果。请刷新核对，或使用系统权限设置。';
    } finally {
      if (_current(epoch)) {
        final refresh = _refreshPending;
        setState(() {
          _busy = false;
          _refreshPending = false;
        });
        if (refresh) _read();
      }
    }
  }

  Future<void> _authorize() => _run(() async {
        final epoch = _generation;
        final snapshot = await _api.requestPermission();
        if (_current(epoch)) {
          _snapshot = snapshot;
          _notice = snapshot.state == 'ready'
              ? '已确认 Shizuku 授权。'
              : '尚未获得可用授权，状态已重新读取。';
        }
      });

  Future<void> _grant(String key) => _run(() async {
        final epoch = _generation;
        final result = await _api.grantPermission(key);
        if (!_current(epoch)) return;
        _snapshot = result.snapshot;
        _notice = switch (result.outcome) {
          'granted' || 'alreadyGranted' => '${_names[key]}：已确认开启。',
          'unsupported' => '${_names[key]}：该授予路径不支持，请使用系统设置核对。',
          'unavailable' => 'Shizuku 当前不可用，请刷新核对。',
          _ => '未确认${_names[key]}已开启，请使用系统设置核对。',
        };
      });

  @override
  void dispose() {
    _generation++;
    WidgetsBinding.instance.removeObserver(this);
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final snapshot = _snapshot;
    final scheme = Theme.of(context).colorScheme;

    return ScaffoldShell(
      items: [
        NavbarItem(
          icon: FluentIcons.shield_keyhole_20_regular,
          filledIcon: FluentIcons.shield_keyhole_20_filled,
          titleText: 'Shizuku 权限',
          actions: [
            IconButton(
              tooltip: '刷新状态',
              onPressed: _busy ? null : _read,
              icon: const Icon(FluentIcons.arrow_clockwise_20_regular),
            ),
          ],
          sliverBody: CustomScrollView(
            physics: const BouncingScrollPhysics(),
            slivers: [
              MultiSliver(
                children: [
                  /// 顶部说明
                  const StyledText(
                    '可选功能：通过你已启动并授权的 Shizuku，为 FuFuJiii 自身开启权限。'
                    '每项操作都由你点击，不会自动开启监督或改变规则。',
                  ),
                  8.vBox,
                  const StyledText(
                    'Shizuku 不等于 Root。通过无线调试启动的服务在重启后通常需要'
                    '重新启动；不能保证绕过手机厂商的自启动和后台限制。',
                    isSubtitle: true,
                  ),

                  /// 状态指示
                  if (_busy) const LinearProgressIndicator(),
                  if (_error != null)
                    StyledText(_error!, key: const Key('shizuku-error'),
                        color: scheme.error),
                  if (_notice != null)
                    StyledText(_notice!, key: const Key('shizuku-notice'),
                        color: scheme.primary),
                  12.vBox,

                  /// 状态卡
                  _statusCard(context, snapshot),
                  12.vBox,

                  /// 授权按钮
                  DefaultListTile(
                    leadingIcon: FluentIcons.key_20_regular,
                    titleText: '授权 FuFuJiii 使用 Shizuku',
                    subtitleText: snapshot?.state == 'permissionRequired'
                        ? '点击后由 Shizuku 弹窗确认'
                        : '当前状态无需或不可发起授权',
                    enabled: !_busy &&
                        snapshot?.state == 'permissionRequired' &&
                        _error == null,
                    onPressed: _authorize,
                  ),
                  12.vBox,

                  /// 能力区
                  const ContentSectionHeader(title: '可开启的权限'),
                  ..._capabilityTiles(context, snapshot),
                  12.vBox,

                  /// 系统设置
                  DefaultListTile(
                    leadingIcon: FluentIcons.settings_20_regular,
                    titleText: '系统权限设置',
                    subtitleText: '直接在系统里管理 FuFuJiii 的权限',
                    enabled: !_busy && widget.onOpenSystemSettings != null,
                    onPressed: widget.onOpenSystemSettings == null
                        ? null
                        : () => _run(() async {
                              await widget.onOpenSystemSettings!();
                            }),
                  ),
                  24.vBox,
                ].animateListOnce(
                  ref: ref,
                  uniqueKey: 'shizuku.screen',
                  delay: 100.ms,
                  interval: 100.ms,
                  effects: DefaultEffects.transitionIn,
                ),
              ),
            ],
          ),
        ),
      ],
    );
  }

  Widget _statusCard(BuildContext context, ShizukuSnapshot? snapshot) {
    final scheme = Theme.of(context).colorScheme;
    final stateText =
        snapshot == null ? '连接状态尚未读取' : _states[snapshot.state]!;
    return RoundedContainer(
      width: double.infinity,
      padding: const EdgeInsets.all(16),
      color: scheme.surfaceContainer,
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Row(children: [
            Icon(FluentIcons.plug_connected_20_regular,
                color: scheme.primary, size: 20),
            8.hBox,
            Expanded(
              child: StyledText(stateText,
                  fontSize: 16, fontWeight: FontWeight.w600),
            ),
          ]),
          8.vBox,
          if (snapshot?.state == 'notInstalled' ||
              snapshot?.state == 'notRunning')
            const StyledText(
              '请先在 Shizuku 应用中启动服务，再回到这里刷新；也可直接使用系统权限设置。',
              isSubtitle: true,
            ),
          if (_error != null && snapshot != null)
            const StyledText('下方为上次读取的信息，请刷新核对。', isSubtitle: true),
          if (snapshot?.backendUid != null)
            StyledText(
              switch (snapshot!.backendUid) {
                0 => '当前服务以 Root 身份运行',
                2000 => '当前服务以 ADB Shell 身份运行',
                _ => '当前服务身份未支持',
              },
              isSubtitle: true,
            ),
        ],
      ),
    );
  }

  List<Widget> _capabilityTiles(BuildContext context, ShizukuSnapshot? snapshot) {
    final scheme = Theme.of(context).colorScheme;
    return List.generate(shizukuCapabilities.length, (i) {
      final key = shizukuCapabilities[i];
      final perm = snapshot?.permissions[key];
      // "supported" 表示本机 Shizuku 授予路径可发起，不等同 Android 功能是否存在，
      // 也不遮盖真实 grant 状态；granted==null 是真实未知态，不冒称已开启。
      final statusText = snapshot == null
          ? '尚未读取'
          : switch (perm!.granted) {
              true => '已开启',
              false => '未开启',
              null => '状态未确认',
            };
      final showPathNote = snapshot != null && perm!.supported == false;
      final canGrant = !_busy &&
          _error == null &&
          snapshot?.state == 'ready' &&
          perm?.supported == true &&
          perm?.granted == false;
      return DefaultListTile(
        position: getItemPositionInList(i, shizukuCapabilities.length),
        leadingIcon: _icons[key],
        titleText: _names[key],
        subtitle: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            StyledText(_purposes[key]!, isSubtitle: true),
            4.vBox,
            StyledText(statusText,
                fontSize: 12,
                color: perm?.granted == true ? scheme.tertiary : scheme.outline),
            if (showPathNote) ...[
              4.vBox,
              StyledText(
                '无需或无法通过 Shizuku 授予，请使用系统设置核对',
                fontSize: 12,
                color: scheme.outline,
              ),
            ],
          ],
        ),
        trailing: TextButton(
          onPressed: canGrant ? () => _grant(key) : null,
          child: const Text('通过 Shizuku 开启'),
        ),
        enabled: true,
        onPressed: null,
      );
    });
  }
}
