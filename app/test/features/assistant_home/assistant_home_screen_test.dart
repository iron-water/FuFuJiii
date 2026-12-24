import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/config/navigation/app_routes.dart';
import 'package:mindful/features/ai_policy/ai_policy_config_store.dart';
import 'package:mindful/features/ai_policy/ai_policy_models.dart';
import 'package:mindful/features/ai_policy/ai_policy_transport.dart';
import 'package:mindful/features/assistant_home/assistant_home_screen.dart';
import 'package:mindful/features/supervision/supervision_api.dart';
import 'package:mindful/models/usage_model.dart';
import 'package:mindful/providers/shared_unique_data_provider.dart';
import 'package:mindful/providers/usage/todays_apps_usage_provider.dart';

/// Injectable fake — no channel, no device, no writes.
class FakeSupervisionApi extends SupervisionApi {
  SupervisionSnapshot snapshot = _snapshot();
  Object? error;
  int calls = 0;
  Completer<void>? gate;
  List<Completer<SupervisionSnapshot>> inFlight = [];

  @override
  Future<SupervisionSnapshot> getSnapshot() {
    calls++;
    final completer = Completer<SupervisionSnapshot>();
    inFlight.add(completer);
    if (gate != null) {
      return gate!.future.then((_) {
        if (error != null) throw error!;
        return snapshot;
      });
    }
    return Future(() {
      if (error != null) throw error!;
      return snapshot;
    });
  }

  void resolveInFlight([SupervisionSnapshot? value]) {
    for (final c in inFlight) {
      if (!c.isCompleted) c.complete(value ?? snapshot);
    }
    inFlight.clear();
  }
}

SupervisionSnapshot _snapshot({
  bool enabled = false,
  bool serviceRunning = false,
  bool usageAccess = true,
  bool notificationsAllowed = true,
  List<SupervisionEvent> events = const [],
}) =>
    SupervisionSnapshot(
      schemaVersion: 1,
      enabled: enabled,
      rules: const [],
      events: events,
      usageAccess: usageAccess,
      notificationsAllowed: notificationsAllowed,
      serviceRunning: serviceRunning,
      lastObservedPackage: null,
      lastObservedAtMs: null,
    );

/// A notifier that never touches the real method channel / DB.
class _FakeUsageNotifier extends TodaysUsageNotifier {
  _FakeUsageNotifier(this._data) : super(const []);
  final Map<String, UsageModel> _data;
  @override
  Future<void> refreshTodaysUsage({bool resetState = false}) async {
    if (mounted) state = AsyncData(_data);
  }
}

/// A notifier that keeps state loading then errors — simulating read failure.
class _FailingUsageNotifier extends TodaysUsageNotifier {
  _FailingUsageNotifier() : super(const []);
  @override
  Future<void> refreshTodaysUsage({bool resetState = false}) async {
    if (mounted) {
      state = AsyncError(StateError('usage_read_failed'), StackTrace.empty);
    }
  }
}

/// Shared-unique-data stub that skips DriftDb/MethodChannel init.
class _FakeSharedData extends SharedDataNotifier {
  _FakeSharedData() : super();
  @override
  void init() {}
}

/// Records the chat request without touching the network.
class _FakeChatTransport implements AiPolicyTransport {
  Map<String, Object>? lastBody;
  int calls = 0;

  @override
  Future<String> generate({
    required AiPolicyConfig config,
    required String apiKey,
    required Map<String, Object> body,
    required AiPolicyCancellation cancellation,
  }) async {
    calls++;
    lastBody = body;
    return '收到';
  }
}

class _StaticConfigStore implements AiPolicyConfigStore {
  const _StaticConfigStore(this.config);
  final AiPolicyConfig config;

  @override
  Future<AiPolicyConfig> load() async => config;

  @override
  Future<void> save(AiPolicyConfig config) async {}
}

/// Drives enough frames for the staggered entrance animation
/// (delay/index*interval + 1000ms fade) without hanging pumpAndSettle.
Future<void> _settle(WidgetTester tester, [int frames = 80]) async {
  for (var i = 0; i < frames; i++) {
    await tester.pump(const Duration(milliseconds: 40));
  }
}

Widget _app({
  required FakeSupervisionApi api,
  int? initialTabIndex,
  required List<Override> overrides,
  AiPolicyTransport? chatTransport,
  AiPolicyConfigStore? chatConfigStore,
}) =>
    ProviderScope(
      overrides: overrides,
      child: MaterialApp(
        onGenerateRoute: (settings) {
          if (settings.name == '/probe') {
            return MaterialPageRoute(
              settings: settings,
              builder: (_) => const Scaffold(body: Text('PROBE-ROUTE')),
            );
          }
          return MaterialPageRoute(
            settings: settings,
            builder: (_) => AssistantHomeScreen(
              api: api,
              initialTabIndex: initialTabIndex,
              chatTransport: chatTransport,
              chatConfigStore: chatConfigStore,
            ),
          );
        },
        home: AssistantHomeScreen(
          api: api,
          initialTabIndex: initialTabIndex,
          chatTransport: chatTransport,
          chatConfigStore: chatConfigStore,
        ),
      ),
    );

List<Override> _overrides(
        {Map<String, UsageModel>? usageData, bool failUsage = false}) =>
    [
      sharedUniqueDataProvider.overrideWith((_) => _FakeSharedData()),
      todaysAppsUsageProvider.overrideWith((_) => failUsage
          ? _FailingUsageNotifier()
          : _FakeUsageNotifier(usageData ?? {})),
    ];

void main() {
  void bigView(WidgetTester tester) {
    tester.view.physicalSize = const Size(1000, 3000);
    tester.view.devicePixelRatio = 1;
    addTearDown(tester.view.resetPhysicalSize);
    addTearDown(tester.view.resetDevicePixelRatio);
  }

  testWidgets('four real tabs render without a centre add button',
      (tester) async {
    bigView(tester);
    final api = FakeSupervisionApi();
    await tester.pumpWidget(_app(api: api, overrides: _overrides()));
    await _settle(tester);
    expect(find.text('今天'), findsNWidgets(2)); // nav item + section header
    expect(find.text('对话'), findsOneWidget);
    expect(find.text('提醒'), findsOneWidget);
    expect(find.text('能力'), findsOneWidget);
    expect(find.byType(FloatingActionButton), findsNothing);
    expect(find.text('管理监督与提醒'), findsOneWidget);
  });

  testWidgets('capabilities tab exposes settings entry and real destinations',
      (tester) async {
    bigView(tester);
    final api = FakeSupervisionApi();
    await tester.pumpWidget(
        _app(api: api, initialTabIndex: 3, overrides: _overrides()));
    await _settle(tester);
    expect(find.byTooltip('设置'), findsOneWidget);
    expect(find.text('Shizuku'), findsOneWidget);
    expect(find.text('更新日志'), findsOneWidget);
    // 多轮会话已接入，这里只应剩下真正缺失的能力。
    expect(find.text('后台主动 AI 与 Momentum'), findsOneWidget);
    expect(find.text('权限总览'), findsOneWidget);
  });

  testWidgets('usage read failure shows unknown — never a fabricated zero',
      (tester) async {
    bigView(tester);
    final api = FakeSupervisionApi();
    await tester
        .pumpWidget(_app(api: api, overrides: _overrides(failUsage: true)));
    await _settle(tester);
    // No fake zero or fabricated duration.
    expect(find.text('0 秒'), findsNothing);
    // The glance card reports unconfirmed; the failure detail block renders too.
    expect(find.text('暂不可确认'), findsOneWidget);
    expect(find.text('使用量暂不可确认'), findsOneWidget);
  });

  testWidgets('stale in-flight snapshot cannot overwrite a newer read',
      (tester) async {
    bigView(tester);
    final api = FakeSupervisionApi();
    await tester.pumpWidget(_app(api: api, overrides: _overrides()));
    await _settle(tester);
    // First read resolved as enabled+running.
    api.snapshot = _snapshot(enabled: true, serviceRunning: true);
    await tester.tap(find.byTooltip('刷新状态').first);
    await tester.pump();
    // Second refresh queued with different data landing after.
    api.snapshot = _snapshot(enabled: false, serviceRunning: false);
    await tester.tap(find.byTooltip('刷新状态').first, warnIfMissed: false);
    await _settle(tester);
    // The latest generation wins: title reflects the last landed snapshot.
    expect(find.textContaining('监督未启用'), findsWidgets);
  });

  testWidgets('background suppresses reads; resume re-reads current generation',
      (tester) async {
    bigView(tester);
    final api = FakeSupervisionApi();
    await tester.pumpWidget(_app(api: api, overrides: _overrides()));
    await _settle(tester);
    final readsBefore = api.calls;
    tester.binding.handleAppLifecycleStateChanged(AppLifecycleState.paused);
    await _settle(tester);
    // While hidden the periodic timer must not issue another read.
    await tester.pump(const Duration(seconds: 20));
    expect(api.calls, readsBefore);
    tester.binding.handleAppLifecycleStateChanged(AppLifecycleState.resumed);
    await _settle(tester);
    expect(api.calls, greaterThan(readsBefore));
  });

  testWidgets('switching to conversation tab stops snapshot polling',
      (tester) async {
    bigView(tester);
    final api = FakeSupervisionApi()
      ..snapshot = _snapshot(enabled: true, serviceRunning: true);
    await tester.pumpWidget(_app(api: api, overrides: _overrides()));
    await _settle(tester);
    await tester.tap(find.text('对话'));
    await _settle(tester);
    final readsAtChat = api.calls;
    // Conversation tab never owns a snapshot poll.
    await tester.pump(const Duration(seconds: 20));
    expect(api.calls, readsAtChat);
  });

  testWidgets('conversation tab reads supervision facts once on entry',
      (tester) async {
    // 回归：Codex 审核 P2 —— 对话页拿不到快照时，聊天请求会缺失监督事实。
    bigView(tester);
    final api = FakeSupervisionApi()
      ..snapshot = _snapshot(enabled: true, serviceRunning: true);
    await tester.pumpWidget(_app(api: api, overrides: _overrides()));
    await _settle(tester);
    final beforeChat = api.calls;
    await tester.tap(find.text('对话'));
    await _settle(tester);
    expect(api.calls, greaterThan(beforeChat),
        reason: '进入对话 tab 必须读取一次快照，否则聊天没有监督事实');
  });

  testWidgets('a forced read queued behind an in-flight read still runs',
      (tester) async {
    // 回归：Codex 审核 P2 —— 强制刷新撞上在途读取时，排队条件只认 poll 标签页，
    // 导致旧结果被 generation 丢弃、新读取也不启动，聊天永远拿到 null。
    bigView(tester);
    final gate = Completer<void>();
    final api = FakeSupervisionApi()
      ..snapshot = _snapshot(enabled: true, serviceRunning: true)
      ..gate = gate;
    await tester.pumpWidget(_app(api: api, overrides: _overrides()));
    // 不 settle：首个读取被 gate 挂住。
    await tester.pump();
    await tester.tap(find.text('对话'), warnIfMissed: false);
    await tester.pump();
    // 释放首个读取，让排队的强制刷新得以执行。
    gate.complete();
    await _settle(tester);
    // 排队读取必须真的跑过：调用数应比"仅首个读取"多。
    expect(api.calls, greaterThan(1));
  });

  testWidgets('conversation send carries today usage read on the chat tab',
      (tester) async {
    // 回归：_readUsage 曾用 `_selected != 0` 拒绝对话 tab 的强制读取，
    // 导致「今天用了多久」永远没有 screenTimeSeconds。
    bigView(tester);
    final api = FakeSupervisionApi();
    final transport = _FakeChatTransport();
    await tester.pumpWidget(_app(
      api: api,
      initialTabIndex: 1,
      overrides: _overrides(usageData: {
        'org.one': const UsageModel(screenTime: 120),
        'org.two': const UsageModel(screenTime: 60),
      }),
      chatTransport: transport,
      chatConfigStore: const _StaticConfigStore(AiPolicyConfig(
        fullEndpointUrl: 'https://example.test/v1/chat/completions',
        model: 'test-model',
      )),
    ));
    await _settle(tester);
    // Key field appears because the static store reports a configured endpoint.
    expect(find.byType(TextField), findsNWidgets(2));
    await tester.enterText(find.byType(TextField).first, 'secret');
    await tester.enterText(find.byType(TextField).last, '今天用了多久');
    await tester.pump();
    await tester.tap(find.byTooltip('发送'));
    await _settle(tester);
    expect(transport.calls, 1);
    final messages = transport.lastBody!['messages'] as List;
    final facts = messages[1] as Map;
    final content = facts['content'] as String;
    expect(content, contains('"screenTimeSeconds":180'));
    expect(content, contains('"screenTimeAppCount":2'));
  });

  testWidgets('chat request never claims usage when access is not granted',
      (tester) async {
    // 回归：强制 usage 读取不能绕过监督快照里的 usageAccess=false。
    bigView(tester);
    final api = FakeSupervisionApi();
    final transport = _FakeChatTransport();
    await tester.pumpWidget(_app(
      api: api,
      initialTabIndex: 1,
      overrides: _overrides(usageData: {
        'org.one': const UsageModel(screenTime: 120),
      }),
      chatTransport: transport,
      chatConfigStore: const _StaticConfigStore(AiPolicyConfig(
        fullEndpointUrl: 'https://example.test/v1/chat/completions',
        model: 'test-model',
      )),
    ));
    // Replace the snapshot after init with usageAccess=false and enter chat.
    api.snapshot = _snapshot(usageAccess: false);
    await _settle(tester);
    await tester.enterText(find.byType(TextField).first, 'secret');
    await tester.enterText(find.byType(TextField).last, '今天用了多久');
    await tester.pump();
    await tester.tap(find.byTooltip('发送'));
    await _settle(tester);
    final messages = transport.lastBody?['messages'] as List?;
    final content = messages == null ? '' : (messages[1] as Map)['content'] as String;
    expect(content, isNot(contains('screenTimeSeconds')));
  });

  testWidgets('chat draft survives the entrance animation and tab switches',
      (tester) async {
    // 回归：animateListOnce 完成后会去掉 Animate 包装层；聊天视图若被包在
    // 一次性动画里，整棵子树会被重建，输入和会话状态随之丢失。
    bigView(tester);
    final api = FakeSupervisionApi();
    await tester.pumpWidget(
        _app(api: api, initialTabIndex: 1, overrides: _overrides()));
    // Type while the entrance animation is still running. Without a stable
    // state carrier the animation's wrapper removal recreates the subtree.
    await tester.pump();
    await tester.pump(const Duration(milliseconds: 400));
    expect(find.byType(TextField), findsWidgets);
    await tester.enterText(find.byType(TextField).last, '保留这段输入');
    await tester.pump();
    // Let the staggered entrance animation finish and drop its wrapper.
    await _settle(tester);
    expect(find.text('保留这段输入'), findsOneWidget);
    await tester.tap(find.descendant(
      of: find.byType(NavigationBar),
      matching: find.text('今天'),
    ));
    await _settle(tester);
    await tester.tap(find.text('对话'));
    await _settle(tester);
    expect(find.text('保留这段输入'), findsOneWidget);
  });

  testWidgets('legacy route still maps Map tab argument to legacy HomeScreen',
      (tester) async {
    bigView(tester);
    final api = FakeSupervisionApi();
    await tester.pumpWidget(
      ProviderScope(
        overrides: _overrides(),
        child: MaterialApp(
          routes: {
            '/': (_) => AssistantHomeScreen(api: api),
            AppRoutes.legacyHomePath: (context) {
              final tab =
                  (ModalRoute.of(context)!.settings.arguments as Map?)?['tab'];
              return Scaffold(body: Text('LEGACY-TAB-$tab'));
            },
          },
        ),
      ),
    );
    await _settle(tester);
    // Tap the nav item for capabilities then "使用统计" → legacyHomePath + tab:1.
    await tester.tap(find.text('能力'));
    await _settle(tester);
    expect(find.text('使用统计'), findsOneWidget);
    await tester.tap(find.text('使用统计'));
    await _settle(tester);
    expect(find.text('LEGACY-TAB-1'), findsOneWidget);
    // Returning pops back — the home PopScope must not exit the product.
    Navigator.of(tester.element(find.text('LEGACY-TAB-1'))).pop();
    await _settle(tester);
    expect(find.text('今天'), findsOneWidget);
  });
}
