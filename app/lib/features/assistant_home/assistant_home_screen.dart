import 'dart:async';

import 'package:fluentui_system_icons/fluentui_system_icons.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:mindful/config/navigation/app_routes.dart';
import 'package:mindful/core/enums/item_position.dart';
import 'package:mindful/core/extensions/ext_list.dart';
import 'package:mindful/features/ai_policy/ai_policy_config_store.dart';
import 'package:mindful/features/ai_policy/ai_policy_transport.dart';
import 'package:mindful/features/local_context/local_context_summary.dart';
import 'package:mindful/features/supervision/supervision_api.dart';
import 'package:mindful/models/usage_model.dart';
import 'package:mindful/providers/usage/todays_apps_usage_provider.dart';
import 'package:mindful/ui/common/content_section_header.dart';
import 'package:mindful/ui/common/default_list_tile.dart';
import 'package:mindful/ui/common/default_refresh_indicator.dart';
import 'package:mindful/ui/common/rounded_container.dart';
import 'package:mindful/ui/common/scaffold_shell.dart';
import 'package:mindful/ui/common/usage_glance_card.dart';
import 'package:mindful/ui/controllers/tab_controller_provider.dart';
import 'package:mindful/ui/transitions/default_effects.dart';

import 'assistant_home_controller.dart';
import 'assistant_chat_view.dart';

part 'assistant_home_tabs.dart';
part 'assistant_home_widgets.dart';

/// Product entry. The routing owner decides when /home uses this screen or legacy HomeScreen.
class AssistantHomeScreen extends ConsumerStatefulWidget {
  const AssistantHomeScreen({
    super.key,
    this.initialTabIndex,
    this.api,
    this.chatTransport,
    this.chatConfigStore,
  });

  /// New semantics only: Today, Conversation, Alerts, Capabilities (0..3).
  final int? initialTabIndex;
  final SupervisionApi? api;

  /// Test seams for the conversation tab. Production keeps the real transport
  /// and the persisted endpoint/model store.
  final AiPolicyTransport? chatTransport;
  final AiPolicyConfigStore? chatConfigStore;

  @override
  ConsumerState<AssistantHomeScreen> createState() =>
      _AssistantHomeScreenState();
}

class _AssistantHomeScreenState extends ConsumerState<AssistantHomeScreen>
    with WidgetsBindingObserver {
  late AssistantHomeController _model;
  late int _selected;
  ModalRoute<dynamic>? _route;
  bool _resumed = true;
  bool _navigating = false;
  bool _tabSettled = true;

  bool get _canRead =>
      mounted &&
      _resumed &&
      !_navigating &&
      _tabSettled &&
      _route?.isCurrent != false;
  int get _initialTab => (widget.initialTabIndex ?? 0).clamp(0, 3).toInt();

  @override
  void initState() {
    super.initState();
    _selected = _initialTab;
    _resumed = WidgetsBinding.instance.lifecycleState == null ||
        WidgetsBinding.instance.lifecycleState == AppLifecycleState.resumed;
    _createModel();
    WidgetsBinding.instance.addObserver(this);
  }

  void _createModel() {
    _model = AssistantHomeController(
      api: widget.api ?? SupervisionApi(),
      readUsage: _readUsage,
      canRead: () => _canRead,
    )..addListener(_changed);
  }

  @override
  void didChangeDependencies() {
    super.didChangeDependencies();
    // ModalRoute.of subscribes to route-current changes, including externally pushed routes.
    _route = ModalRoute.of(context);
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (mounted) _syncActivity();
    });
  }

  @override
  void didUpdateWidget(covariant AssistantHomeScreen oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.api != widget.api) {
      _model.removeListener(_changed);
      _model.dispose();
      _createModel();
    }
    if (oldWidget.initialTabIndex != widget.initialTabIndex) {
      _selected = _initialTab;
      _tabSettled = true;
    }
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (mounted) _syncActivity();
    });
  }

  void _changed() {
    if (mounted) setState(() {});
  }

  void _syncActivity() => _model.activate(visible: _canRead, tab: _selected);

  void _tabActivity(int index, bool active) {
    if (!mounted) return;
    if (active) {
      if (_selected == index && _tabSettled) return;
      setState(() {
        _selected = index;
        _tabSettled = true;
      });
    } else {
      if (_selected != index || !_tabSettled) return;
      setState(() => _tabSettled = false);
    }
    _syncActivity();
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    _resumed = state == AppLifecycleState.resumed;
    _syncActivity();
  }

  /// Reuse the existing usage provider; do not create an alternate native usage API.
  Future<Map<String, UsageModel>> _readUsage() async {
    // Tab gating lives in the controller (`_needsUsage`), which already keeps
    // the dashboard-only polling honest. Blocking on `_selected != 0` here would
    // also kill the conversation tab's explicit forced read, leaving
    // "今天用了多久" unanswerable.
    if (!_canRead) throw StateError('hidden');
    final value = ref.read(todaysAppsUsageProvider);
    final notifier = ref.read(todaysAppsUsageProvider.notifier);
    if (value.isLoading) {
      // First provider construction already starts its request. Wait instead of issuing a duplicate.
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
        if (!_canRead) throw StateError('hidden');
        return data;
      } finally {
        subscription.close();
      }
    }
    await notifier.refreshTodaysUsage().timeout(const Duration(seconds: 10));
    if (!_canRead ||
        !identical(notifier, ref.read(todaysAppsUsageProvider.notifier))) {
      throw StateError('usage_superseded');
    }
    final fresh = ref.read(todaysAppsUsageProvider);
    if (fresh.hasError || fresh.isLoading || fresh.value == null) {
      throw StateError('usage_unavailable');
    }
    return Map<String, UsageModel>.unmodifiable(fresh.value!);
  }

  Future<void> _open(String route, {Map<String, Object>? arguments}) async {
    if (!_canRead) return;
    setState(() => _navigating = true);
    _syncActivity();
    try {
      await Navigator.of(context).pushNamed<void>(route, arguments: arguments);
    } catch (_) {
      if (mounted) {
        ScaffoldMessenger.of(context)
            .showSnackBar(const SnackBar(content: Text('页面暂时无法打开，请稍后重试。')));
      }
    } finally {
      if (mounted) {
        setState(() => _navigating = false);
        _syncActivity();
      }
    }
  }

  @override
  void dispose() {
    WidgetsBinding.instance.removeObserver(this);
    _model.removeListener(_changed);
    _model.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    return PopScope(
      onPopInvokedWithResult: (didPop, _) {
        if (!didPop && !Navigator.of(context).canPop()) {
          unawaited(SystemNavigator.pop());
        }
      },
      child: ScaffoldShell(
        key: ValueKey(_initialTab),
        canGoBack: false,
        initialTab: _initialTab,
        items: [
          _navbar(
              0, '今天', FluentIcons.home_20_regular, FluentIcons.home_20_filled),
          _navbar(1, '对话', Icons.chat_bubble_outline, Icons.chat_bubble),
          _navbar(2, '提醒', Icons.notifications_none, Icons.notifications),
          _navbar(3, '能力', Icons.shield_outlined, Icons.shield),
        ],
      ),
    );
  }

  NavbarItem _navbar(int index, String title, IconData icon, IconData filled) =>
      NavbarItem(
        titleText: title,
        icon: icon,
        filledIcon: filled,
        actions: [
          if (index != 1)
            IconButton(
              tooltip: '刷新状态',
              onPressed:
                  _navigating || _model.snapshotLoading || _model.usageLoading
                      ? null
                      : () => unawaited(_model.refresh()),
              icon: const Icon(Icons.refresh),
            ),
          if (index == 3)
            IconButton(
              tooltip: '设置',
              onPressed: _navigating
                  ? null
                  : () => unawaited(_open(AppRoutes.settingsPath)),
              icon: const Icon(Icons.settings_outlined),
            ),
        ],
        sliverBody: _AssistantTabBody(
          key: ValueKey('assistant-tab-$index'),
          index: index,
          onActivityChanged: _tabActivity,
          onRefresh: _model.refresh,
          buildChildren: (context) => switch (index) {
            0 => _AssistantHomeTabs(this)._today(context),
            1 => _AssistantHomeTabs(this)._conversation(context),
            2 => _AssistantHomeTabs(this)._alerts(context),
            _ => _AssistantHomeTabs(this)._capabilities(context),
          },
        ),
      );
}

/// Observe the shell's real TabController rather than polling off-screen TabBarView neighbours.
class _AssistantTabBody extends ConsumerStatefulWidget {
  const _AssistantTabBody({
    super.key,
    required this.index,
    required this.onActivityChanged,
    required this.onRefresh,
    required this.buildChildren,
  });

  final int index;
  final void Function(int, bool) onActivityChanged;
  final Future<void> Function() onRefresh;
  final List<Widget> Function(BuildContext) buildChildren;

  @override
  ConsumerState<_AssistantTabBody> createState() => _AssistantTabBodyState();
}

class _AssistantTabBodyState extends ConsumerState<_AssistantTabBody>
    with AutomaticKeepAliveClientMixin {
  TabController? _tabs;
  bool _active = false;

  /// Keep every tab mounted. `TabBarView` otherwise disposes distant tabs, and
  /// the conversation tab owns its transcript, API key and unsent input —
  /// losing them on a tab switch would break the advertised multi-turn chat.
  /// Polling is unaffected: `_active` is reported to the controller on every
  /// tab change, so a kept-alive but hidden tab still stops reading.
  @override
  bool get wantKeepAlive => true;

  bool get _selected =>
      _tabs?.index == widget.index &&
      _tabs?.indexIsChanging == false &&
      ((_tabs?.animation?.value ?? widget.index.toDouble()) - widget.index)
              .abs() <
          0.001;

  @override
  void didChangeDependencies() {
    super.didChangeDependencies();
    final tabs = TabControllerProvider.maybeOf(context)?.controller;
    if (identical(tabs, _tabs)) return;
    _detach();
    _tabs = tabs;
    _tabs?.addListener(_tabChanged);
    _tabs?.animation?.addListener(_tabChanged);
    _active = _selected;
    _report();
  }

  void _tabChanged() {
    if (!mounted || _active == _selected) return;
    setState(() => _active = _selected);
    _report();
  }

  void _report() {
    final active = _active;
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (mounted && active == _selected) {
        widget.onActivityChanged(widget.index, active);
      }
    });
  }

  void _detach() {
    _tabs?.removeListener(_tabChanged);
    _tabs?.animation?.removeListener(_tabChanged);
  }

  @override
  void dispose() {
    _detach();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    super.build(context);
    final children = widget.buildChildren(context);
    // The conversation tab owns in-memory transcript, API key and draft input.
    // `animateListOnce` swaps the whole sliver subtree when its flag flips
    // after the entrance animation, which would destroy that state. Other tabs
    // keep their one-shot animation.
    final animate = _active && !MediaQuery.of(context).disableAnimations;
    final rendered = widget.index == 1
        ? children
        : (animate
            ? children.animateListOnce(
                ref: ref,
                uniqueKey: 'assistant-home.tab.${widget.index}',
                effects: DefaultEffects.transitionIn,
                interval: const Duration(milliseconds: 65),
              )
            : children);
    final scroll = CustomScrollView(
      key: PageStorageKey('assistant-scroll-${widget.index}'),
      physics:
          const BouncingScrollPhysics(parent: AlwaysScrollableScrollPhysics()),
      slivers: [
        const SliverToBoxAdapter(child: SizedBox(height: 8)),
        SliverList(delegate: SliverChildListDelegate(rendered)),
        SliverToBoxAdapter(
            child:
                SizedBox(height: 112 + MediaQuery.of(context).padding.bottom)),
      ],
    );
    return widget.index == 1
        ? scroll
        : DefaultRefreshIndicator(onRefresh: widget.onRefresh, child: scroll);
  }
}
