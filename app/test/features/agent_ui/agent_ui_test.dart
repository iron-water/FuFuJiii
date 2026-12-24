import 'dart:async';
import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/agent_ui/agent_chat_screen.dart';
import 'package:mindful/features/agent_core/agent_models.dart';
import 'package:mindful/features/agent_core/agent_ports.dart';
import 'package:mindful/features/agent_core/agent_runtime.dart';
import 'package:mindful/features/agent_ui/agent_confirmation_card.dart';
import 'package:mindful/features/agent_ui/agent_home_screen.dart';
import 'package:mindful/features/agent_ui/agent_identity.dart';
import 'package:mindful/features/agent_ui/agent_settings_screen.dart';
import 'package:mindful/features/agent_ui/agent_tool_receipt_card.dart';
import 'package:mindful/features/agent_core/agent_conversation.dart';
import 'package:mindful/features/ai_policy/ai_policy_config_store.dart';
import 'package:mindful/features/ai_policy/ai_policy_models.dart';
import 'package:mindful/features/shizuku/shizuku_api.dart';
import 'package:mindful/features/supervision/supervision_api.dart';
import 'package:mindful/models/usage_model.dart';
import 'package:mindful/providers/usage/todays_apps_usage_provider.dart';

class _MemoryConfigStore implements AiPolicyConfigStore {
  _MemoryConfigStore([this.config = const AiPolicyConfig()]);
  AiPolicyConfig config;
  @override
  Future<AiPolicyConfig> load() async => config;
  @override
  Future<void> save(AiPolicyConfig c) async => config = c;
}

class _FakeSupervisionApi extends SupervisionApi {
  SupervisionSnapshot snapshot = const SupervisionSnapshot(
    schemaVersion: 1,
    enabled: true,
    rules: [],
    events: [],
    usageAccess: true,
    notificationsAllowed: true,
    serviceRunning: true,
    lastObservedPackage: null,
    lastObservedAtMs: null,
  );

  @override
  Future<SupervisionSnapshot> getSnapshot() async => snapshot;
}

class _FakeShizukuApi extends ShizukuApi {
  ShizukuSnapshot snapshot = ShizukuSnapshot.fromMap(const {
    'schemaVersion': 1,
    'state': 'ready',
    'binderAlive': true,
    'permissionGranted': true,
    'managerInstalled': true,
    'backendUid': 2000,
    'backendVersion': 13,
    'permissions': {
      'notifications': {'supported': true, 'granted': true},
      'usageAccess': {'supported': true, 'granted': true},
      'overlay': {'supported': true, 'granted': true},
      'exactAlarms': {'supported': true, 'granted': true},
    },
  });

  @override
  Future<ShizukuSnapshot> getSnapshot() async => snapshot;
}

class _TextTransport implements AgentModelTransport {
  int calls = 0;
  String? lastApiKey;

  @override
  Future<Object?> complete(Map<String, Object?> request) async {
    calls++;
    return {
      'choices': [
        {
          'message': {'content': '已收到。'},
        }
      ],
    };
  }
}

class _ProposalTransport implements AgentModelTransport {
  int calls = 0;

  @override
  Future<Object?> complete(Map<String, Object?> request) async {
    calls++;
    if (calls == 1) {
      return {
        'choices': [
          {
            'message': {
              'tool_calls': [
                {
                  'id': 'call_p1',
                  'type': 'function',
                  'function': {
                    'name': 'supervision.set_enabled',
                    'arguments': '{"enabled":true}',
                  },
                },
              ],
            },
          },
        ],
      };
    }
    return {
      'choices': [
        {
          'message': {'content': '监督已开启。'},
        },
      ],
    };
  }
}

class _HoldingTransport implements AgentModelTransport {
  _HoldingTransport(this.completer);
  final Completer<Object?> completer;
  int calls = 0;

  @override
  Future<Object?> complete(Map<String, Object?> request) {
    calls++;
    return completer.future;
  }
}

class _MockSupervisionPort implements AgentSupervisionPort {
  int setEnabledCalls = 0;
  Completer<void>? setEnabledCompleter;
  bool enabled = true;

  @override
  Future<SupervisionSnapshot> getSnapshot() async => SupervisionSnapshot(
        schemaVersion: 1,
        enabled: enabled,
        rules: [],
        events: [],
        usageAccess: true,
        notificationsAllowed: true,
        serviceRunning: enabled,
        lastObservedPackage: null,
        lastObservedAtMs: null,
      );

  @override
  Future<SupervisionSnapshot> setEnabled(bool enabled) async {
    setEnabledCalls++;
    if (setEnabledCompleter != null) {
      await setEnabledCompleter!.future;
    }
    this.enabled = enabled;
    return const SupervisionSnapshot(
      schemaVersion: 1,
      enabled: true,
      rules: [],
      events: [],
      usageAccess: true,
      notificationsAllowed: true,
      serviceRunning: true,
      lastObservedPackage: null,
      lastObservedAtMs: null,
    );
  }

  @override
  Future<SupervisionSnapshot> applyFeedback({
    required String operationId,
    required String ruleId,
    required String ruleVersion,
    required String action,
    int? minutes,
  }) async =>
      getSnapshot();

  @override
  Future<SupervisionSnapshot> commitDraft({
    required String operationId,
    required List<SupervisionRule> baseRules,
    required List<SupervisionRule> rules,
  }) async =>
      getSnapshot();
}

Future<void> _settle(WidgetTester tester, [int frames = 15]) async {
  for (var i = 0; i < frames; i++) {
    await tester.pump(const Duration(milliseconds: 40));
  }
}

void main() {
  group('AgentIdentity & Emblem', () {
    test('status label matches visual state', () {
      expect(const AgentIdentity(state: AgentVisualState.ready).statusLabel,
          contains('待命'));
      expect(
          const AgentIdentity(state: AgentVisualState.unconfigured).statusLabel,
          contains('未配置'));
      expect(const AgentIdentity(state: AgentVisualState.thinking).statusLabel,
          contains('思考'));
      expect(
          const AgentIdentity(state: AgentVisualState.awaitingConfirmation)
              .statusLabel,
          contains('批准'));
    });

    testWidgets('AgentAvatarEmblem renders and handles tap', (tester) async {
      var tapped = false;
      await tester.pumpWidget(
        MaterialApp(
          home: Scaffold(
            body: Center(
              child: AgentAvatarEmblem(
                size: 80,
                state: AgentVisualState.ready,
                onTap: () => tapped = true,
              ),
            ),
          ),
        ),
      );
      expect(find.byType(AgentAvatarEmblem), findsOneWidget);
      await tester.tap(find.byType(AgentAvatarEmblem));
      expect(tapped, isTrue);
    });
  });

  group('Agent home honest state', () {
    testWidgets('disabled supervision and Shizuku are not displayed as errors',
        (tester) async {
      final supervision = _FakeSupervisionApi()
        ..snapshot = const SupervisionSnapshot(
          schemaVersion: 1,
          enabled: false,
          rules: [],
          events: [],
          usageAccess: true,
          notificationsAllowed: true,
          serviceRunning: false,
          lastObservedPackage: null,
          lastObservedAtMs: null,
        );
      final shizuku = _FakeShizukuApi()
        ..snapshot = ShizukuSnapshot.fromMap({
          'schemaVersion': 1,
          'state': 'notRunning',
          'binderAlive': false,
          'permissionGranted': false,
          'managerInstalled': true,
          'backendUid': null,
          'backendVersion': null,
          'permissions': {
            for (final capability in shizukuCapabilities)
              capability: {'supported': true, 'granted': null},
          },
        });
      await tester.pumpWidget(
        ProviderScope(
          overrides: [
            todaysAppsUsageProvider
                .overrideWith((ref) => _FailingUsageNotifier()),
          ],
          child: MaterialApp(
            home: AgentHomeScreen(
              supervisionApi: supervision,
              shizukuApi: shizuku,
              configStore: _MemoryConfigStore(
                const AiPolicyConfig(
                  fullEndpointUrl: 'https://example.com/v1/chat/completions',
                  model: 'test-model',
                ),
              ),
            ),
          ),
        ),
      );
      await _settle(tester);

      expect(find.text('智能体就绪 · 全功能运行'), findsOneWidget);
      expect(find.text('后台权限或服务未启动'), findsNothing);
      expect(find.text('服务未运行'), findsOneWidget);
      expect(find.text('持续采集中'), findsNothing);
      expect(find.text('UID 2000'), findsNothing);
    });
  });

  group('AgentToolReceiptCard', () {
    testWidgets('proposed status is rendered as 待确认 and NEVER as 已完成',
        (tester) async {
      const result = AgentToolResult(
        toolCallId: 'call_1',
        toolName: 'supervision.commit_draft',
        status: AgentToolStatus.proposed,
        atMs: 1700000000000,
        summary: '将新增 1 条停用规则草案。',
      );

      await tester.pumpWidget(
        const MaterialApp(
          home: Scaffold(
            body: AgentToolReceiptCard(result: result),
          ),
        ),
      );

      expect(find.text('待确认'), findsOneWidget);
      expect(find.text('已完成'), findsNothing);
      expect(find.text('已执行'), findsNothing);
      expect(find.text('将新增 1 条停用规则草案。'), findsOneWidget);
    });

    testWidgets('completed status displays properly and expands localOnlyData',
        (tester) async {
      const result = AgentToolResult(
        toolCallId: 'call_2',
        toolName: 'device.status',
        status: AgentToolStatus.completed,
        atMs: 1700000000000,
        summary: '已读取设备状态。',
        localOnlyData: {
          'supervisionEnabled': true,
          'ruleCount': 2,
          'confirmationToken': 'secret-token',
        },
      );

      await tester.pumpWidget(
        const MaterialApp(
          home: Scaffold(
            body: AgentToolReceiptCard(result: result),
          ),
        ),
      );

      expect(find.text('已完成'), findsOneWidget);
      expect(find.text('展开数据'), findsOneWidget);
      await tester.tap(find.text('展开数据'));
      await _settle(tester);

      expect(find.text('收起详情'), findsOneWidget);
      expect(find.textContaining('supervisionEnabled'), findsOneWidget);
      expect(find.textContaining('confirmationToken'), findsNothing);
      expect(find.textContaining('secret-token'), findsNothing);
    });
  });

  group('AgentConfirmationCard', () {
    testWidgets('renders action summary, risk badge, and handles confirmation',
        (tester) async {
      var confirmed = false;
      var cancelled = false;

      final proposal = AgentActionProposal(
        token: 'token_123',
        call: const AgentToolCall(
          toolCallId: 'call_write_1',
          toolName: 'supervision.set_enabled',
          arguments: {'enabled': true},
        ),
        toolName: 'supervision.set_enabled',
        risk: AgentToolRisk.write,
        summary: '将启用本机监督前台服务。',
        atMs: DateTime.now().millisecondsSinceEpoch,
        expiresAtMs: DateTime.now().millisecondsSinceEpoch + 120000,
        baseline: null,
        argumentsDigest: '{"enabled":true}',
      );

      await tester.pumpWidget(
        MaterialApp(
          home: Scaffold(
            body: AgentConfirmationCard(
              proposal: proposal,
              onConfirm: () async => confirmed = true,
              onCancel: () async => cancelled = true,
            ),
          ),
        ),
      );

      expect(find.text('高风险 · 写入操作'), findsOneWidget);
      expect(find.text('将启用本机监督前台服务。'), findsOneWidget);
      expect(find.text('允许一次'), findsOneWidget);
      expect(find.text('拒绝 / 取消'), findsOneWidget);

      await tester.tap(find.text('允许一次'));
      expect(confirmed, isTrue);
      expect(cancelled, isFalse);
    });

    testWidgets('expired proposal offers an explicit close instead of dead-end',
        (tester) async {
      var cancelled = false;
      final now = DateTime.now().millisecondsSinceEpoch;
      final proposal = AgentActionProposal(
        token: 'token_expired',
        call: const AgentToolCall(
          toolCallId: 'call_write_2',
          toolName: 'supervision.set_enabled',
          arguments: {'enabled': true},
        ),
        toolName: 'supervision.set_enabled',
        risk: AgentToolRisk.write,
        summary: '将启用本机监督前台服务。',
        atMs: now - 180000,
        expiresAtMs: now - 60000,
        baseline: null,
        argumentsDigest: '{"enabled":true}',
      );

      await tester.pumpWidget(
        MaterialApp(
          home: Scaffold(
            body: AgentConfirmationCard(
              proposal: proposal,
              onConfirm: () async {},
              onCancel: () async => cancelled = true,
            ),
          ),
        ),
      );

      expect(find.text('允许一次'), findsNothing);
      expect(find.text('拒绝 / 取消'), findsNothing);
      expect(find.text('关闭'), findsOneWidget);

      await tester.tap(find.text('关闭'));
      expect(cancelled, isTrue);
    });
  });

  group('AgentHomeScreen', () {
    testWidgets(
        'renders single Agent hero and DOES NOT render 4-tab bottom navigation',
        (tester) async {
      final supApi = _FakeSupervisionApi();
      final shizApi = _FakeShizukuApi();
      final store = _MemoryConfigStore(
        const AiPolicyConfig(
          fullEndpointUrl: 'https://example.com/v1',
          model: 'gpt-4o-mini',
        ),
      );

      await tester.pumpWidget(
        ProviderScope(
          overrides: [
            todaysAppsUsageProvider.overrideWith((ref) => _FakeUsageNotifier()),
          ],
          child: MaterialApp(
            home: AgentHomeScreen(
              supervisionApi: supApi,
              shizukuApi: shizApi,
              configStore: store,
            ),
          ),
        ),
      );
      await _settle(tester);

      // Assert Agent hero is present
      expect(find.text('FuFuJiii'), findsWidgets);
      expect(find.text('个人终端智能体 · 随时待命'), findsOneWidget);
      expect(find.text('进入对话终端'), findsOneWidget);

      // Assert NO 4-tab NavigationBar exists!
      expect(find.byType(NavigationBar), findsNothing);
      expect(find.byType(BottomNavigationBar), findsNothing);
      expect(find.text('仪表盘'), findsNothing);
      expect(find.text('睡眠时间'), findsNothing);
    });
  });

  group('AgentSettingsScreen', () {
    testWidgets('displays grouped capability sections and saves config',
        (tester) async {
      tester.view.physicalSize = const Size(1080, 3200);
      tester.view.devicePixelRatio = 1.0;
      addTearDown(tester.view.resetPhysicalSize);
      addTearDown(tester.view.resetDevicePixelRatio);

      final store = _MemoryConfigStore(
        const AiPolicyConfig(
          fullEndpointUrl: 'https://api.openai.com/v1/chat/completions',
          model: 'test-model',
        ),
      );

      await tester.pumpWidget(
        MaterialApp(
          home: AgentSettingsScreen(configStore: store),
        ),
      );
      await _settle(tester);

      expect(find.text('智能体设置与能力'), findsOneWidget);
      expect(find.text('智能体身份'), findsOneWidget);
      expect(find.text('AI 模型与端点'), findsOneWidget);
      expect(find.text('本机高权限能力'), findsOneWidget);
      expect(find.text('本地规则监督'), findsOneWidget);
      expect(find.text('Shizuku 权限增强'), findsOneWidget);
      expect(find.text('系统权限总览'), findsOneWidget);

      // Modify endpoint and save
      await tester.enterText(
        find.widgetWithText(TextField, 'HTTPS 端点 URL'),
        'https://my-custom.ai/v1/chat/completions',
      );
      await tester.tap(find.text('保存配置'));
      await _settle(tester);

      expect(store.config.fullEndpointUrl,
          'https://my-custom.ai/v1/chat/completions');
    });
  });

  group('AgentChatScreen', () {
    testWidgets('renders greeting, suggestion chips, and input field',
        (tester) async {
      tester.view.physicalSize = const Size(1080, 2400);
      tester.view.devicePixelRatio = 1.0;
      addTearDown(tester.view.resetPhysicalSize);
      addTearDown(tester.view.resetDevicePixelRatio);

      final store = _MemoryConfigStore(
        const AiPolicyConfig(
          fullEndpointUrl: 'https://api.openai.com/v1/chat/completions',
          model: 'test-model',
        ),
      );

      await tester.pumpWidget(
        MaterialApp(
          home: AgentChatScreen(configStore: store),
        ),
      );
      await _settle(tester);

      expect(find.text('FuFuJiii'), findsWidgets);
      expect(find.textContaining('我是 FuFuJiii 本机智能体'), findsOneWidget);
      expect(find.text('今天手机用了多久？'), findsOneWidget);
      expect(find.byType(TextField), findsOneWidget);
    });

    testWidgets('new session key rebuilds runtime and allows the first send',
        (tester) async {
      tester.view.physicalSize = const Size(1080, 2400);
      tester.view.devicePixelRatio = 1.0;
      addTearDown(tester.view.resetPhysicalSize);
      addTearDown(tester.view.resetDevicePixelRatio);

      final transport = _TextTransport();
      final store = _MemoryConfigStore(
        const AiPolicyConfig(
          fullEndpointUrl: 'https://api.openai.com/v1/chat/completions',
          model: 'test-model',
        ),
      );
      await tester.pumpWidget(
        ProviderScope(
          overrides: [
            todaysAppsUsageProvider.overrideWith((ref) => _FakeUsageNotifier()),
          ],
          child: MaterialApp(
            home: AgentChatScreen(
              configStore: store,
              transportBuilder: (_, __) => transport,
            ),
          ),
        ),
      );
      await _settle(tester);

      await tester.enterText(find.byType(TextField).first, '你好');
      await tester.tap(find.byTooltip('发送'));
      await _settle(tester);
      expect(find.text('本次会话 API 密钥'), findsOneWidget);

      await tester.enterText(
        find.widgetWithText(TextField, 'API Key'),
        'test-key',
      );
      await tester.tap(find.text('进入会话'));
      await _settle(tester, 30);

      expect(transport.calls, 1);
      expect(find.text('已收到。'), findsOneWidget);
    });

    testWidgets(
        'confirming proposal removes action buttons and replaces proposal card with final receipt',
        (tester) async {
      tester.view.physicalSize = const Size(1080, 2400);
      tester.view.devicePixelRatio = 1.0;
      addTearDown(tester.view.resetPhysicalSize);
      addTearDown(tester.view.resetDevicePixelRatio);

      final transport = _ProposalTransport();
      final supervisionPort = _MockSupervisionPort();
      final store = _MemoryConfigStore(
        const AiPolicyConfig(
          fullEndpointUrl: 'https://api.openai.com/v1/chat/completions',
          model: 'test-model',
        ),
      );
      final runtime = AgentRuntime(
        config: const AiPolicyConfig(
          fullEndpointUrl: 'https://api.openai.com/v1/chat/completions',
          model: 'test-model',
        ),
        apiKey: 'test-key',
        readTodayUsage: () async => <String, Object?>{},
        transport: transport,
        supervision: supervisionPort,
        attachMomentum: false,
      );

      await tester.pumpWidget(
        MaterialApp(
          home: AgentChatScreen(
            runtime: runtime,
            initialApiKey: 'test-key',
            configStore: store,
          ),
        ),
      );
      await _settle(tester);

      await tester.enterText(find.byType(TextField).first, '开启监督');
      await tester.tap(find.byTooltip('发送'));
      await _settle(tester);

      // Proposal card is present with "允许一次" and "拒绝 / 取消"
      expect(find.text('允许一次'), findsOneWidget);
      expect(find.text('拒绝 / 取消'), findsOneWidget);

      // Tap "允许一次"
      await tester.tap(find.text('允许一次'));
      await _settle(tester);

      // Proposal card and action buttons are permanently removed!
      expect(find.text('允许一次'), findsNothing);
      expect(find.text('拒绝 / 取消'), findsNothing);

      // Final assistant reply is shown after the tool receipt loop.
      expect(find.text('监督已开启。'), findsOneWidget);
      expect(supervisionPort.setEnabledCalls, 1);
    });

    testWidgets('cancelling proposal removes action buttons', (tester) async {
      tester.view.physicalSize = const Size(1080, 2400);
      tester.view.devicePixelRatio = 1.0;
      addTearDown(tester.view.resetPhysicalSize);
      addTearDown(tester.view.resetDevicePixelRatio);

      final transport = _ProposalTransport();
      final supervisionPort = _MockSupervisionPort();
      final store = _MemoryConfigStore(
        const AiPolicyConfig(
          fullEndpointUrl: 'https://api.openai.com/v1/chat/completions',
          model: 'test-model',
        ),
      );
      final runtime = AgentRuntime(
        config: const AiPolicyConfig(
          fullEndpointUrl: 'https://api.openai.com/v1/chat/completions',
          model: 'test-model',
        ),
        apiKey: 'test-key',
        readTodayUsage: () async => <String, Object?>{},
        transport: transport,
        supervision: supervisionPort,
        attachMomentum: false,
      );

      await tester.pumpWidget(
        MaterialApp(
          home: AgentChatScreen(
            runtime: runtime,
            initialApiKey: 'test-key',
            configStore: store,
          ),
        ),
      );
      await _settle(tester);

      await tester.enterText(find.byType(TextField).first, '开启监督');
      await tester.tap(find.byTooltip('发送'));
      await _settle(tester);

      expect(find.text('允许一次'), findsOneWidget);
      expect(find.text('拒绝 / 取消'), findsOneWidget);

      // Tap "拒绝 / 取消"
      await tester.tap(find.text('拒绝 / 取消'));
      await _settle(tester);

      // Action buttons are gone
      expect(find.text('允许一次'), findsNothing);
      expect(find.text('拒绝 / 取消'), findsNothing);
      expect(supervisionPort.setEnabledCalls, 0);
    });

    testWidgets(
        'duplicate taps on confirm button do not trigger duplicate calls to resolveProposal',
        (tester) async {
      tester.view.physicalSize = const Size(1080, 2400);
      tester.view.devicePixelRatio = 1.0;
      addTearDown(tester.view.resetPhysicalSize);
      addTearDown(tester.view.resetDevicePixelRatio);

      final transport = _ProposalTransport();
      final completer = Completer<void>();
      final supervisionPort = _MockSupervisionPort()
        ..setEnabledCompleter = completer;
      final store = _MemoryConfigStore(
        const AiPolicyConfig(
          fullEndpointUrl: 'https://api.openai.com/v1/chat/completions',
          model: 'test-model',
        ),
      );
      final runtime = AgentRuntime(
        config: const AiPolicyConfig(
          fullEndpointUrl: 'https://api.openai.com/v1/chat/completions',
          model: 'test-model',
        ),
        apiKey: 'test-key',
        readTodayUsage: () async => <String, Object?>{},
        transport: transport,
        supervision: supervisionPort,
        attachMomentum: false,
      );

      await tester.pumpWidget(
        MaterialApp(
          home: AgentChatScreen(
            runtime: runtime,
            initialApiKey: 'test-key',
            configStore: store,
          ),
        ),
      );
      await _settle(tester);

      await tester.enterText(find.byType(TextField).first, '开启监督');
      await tester.tap(find.byTooltip('发送'));
      await _settle(tester);

      expect(find.text('允许一次'), findsOneWidget);

      // First tap on "允许一次" (in flight)
      await tester.tap(find.text('允许一次'));
      await tester.pump();

      // The proposal buttons are replaced immediately after the first tap.
      expect(find.text('允许一次'), findsNothing);

      // Complete execution
      completer.complete();
      await _settle(tester);

      // Confirms setEnabled was called exactly once
      expect(supervisionPort.setEnabledCalls, 1);
      expect(find.text('允许一次'), findsNothing);
    });

    testWidgets(
        'api key entered in session dialog is never persisted to disk or config store',
        (tester) async {
      tester.view.physicalSize = const Size(1080, 2400);
      tester.view.devicePixelRatio = 1.0;
      addTearDown(tester.view.resetPhysicalSize);
      addTearDown(tester.view.resetDevicePixelRatio);

      final transport = _TextTransport();
      final store = _MemoryConfigStore(
        const AiPolicyConfig(
          fullEndpointUrl: 'https://api.openai.com/v1/chat/completions',
          model: 'test-model',
        ),
      );
      await tester.pumpWidget(
        ProviderScope(
          overrides: [
            todaysAppsUsageProvider.overrideWith((ref) => _FakeUsageNotifier()),
          ],
          child: MaterialApp(
            home: AgentChatScreen(
              configStore: store,
              transportBuilder: (_, __) => transport,
            ),
          ),
        ),
      );
      await _settle(tester);

      await tester.enterText(find.byType(TextField).first, '你好');
      await tester.tap(find.byTooltip('发送'));
      await _settle(tester);

      await tester.enterText(
        find.widgetWithText(TextField, 'API Key'),
        'ephemeral-secret-key-1234',
      );
      await tester.tap(find.text('进入会话'));
      await _settle(tester, 30);

      // Key was never written to config store
      final loadedConfig = await store.load();
      expect(loadedConfig.fullEndpointUrl,
          'https://api.openai.com/v1/chat/completions');
      expect(loadedConfig.model, 'test-model');
      expect(store.config.toMap().containsValue('ephemeral-secret-key-1234'),
          isFalse);
    });

    testWidgets(
        'rebuilding runtime invalidates prior in-flight turn from overwriting new state',
        (tester) async {
      tester.view.physicalSize = const Size(1080, 2400);
      tester.view.devicePixelRatio = 1.0;
      addTearDown(tester.view.resetPhysicalSize);
      addTearDown(tester.view.resetDevicePixelRatio);

      final oldCompleter = Completer<Object?>();
      final slowTransport = _HoldingTransport(oldCompleter);

      final store = _MemoryConfigStore(
        const AiPolicyConfig(
          fullEndpointUrl: 'https://api.openai.com/v1/chat/completions',
          model: 'test-model',
        ),
      );
      await tester.pumpWidget(
        ProviderScope(
          overrides: [
            todaysAppsUsageProvider.overrideWith((ref) => _FakeUsageNotifier()),
          ],
          child: MaterialApp(
            home: AgentChatScreen(
              configStore: store,
              initialApiKey: 'key-1',
              transportBuilder: (_, __) => slowTransport,
            ),
          ),
        ),
      );
      await _settle(tester);

      // Send request on old runtime (remains in-flight)
      await tester.enterText(find.byType(TextField).first, '旧请求');
      await tester.tap(find.byTooltip('发送'));
      await tester.pump();
      expect(find.text('旧请求'), findsOneWidget);

      // Tap reset / clear to rebuild runtime and bump generation
      await tester.tap(find.byTooltip('开始新对话'));
      await _settle(tester);
      await tester.tap(find.widgetWithText(FilledButton, '新对话'));
      await _settle(tester);

      // Transcript is cleared
      expect(find.text('旧请求'), findsNothing);

      // Complete the old pending response
      oldCompleter.complete({
        'choices': [
          {
            'message': {'content': '迟到的旧回复'},
          }
        ],
      });
      await _settle(tester);

      // Stale turn from discarded runtime is strictly ignored!
      expect(find.text('迟到的旧回复'), findsNothing);
    });
  });
}

class _FakeUsageNotifier extends TodaysUsageNotifier {
  _FakeUsageNotifier() : super(const []);

  @override
  Future<void> refreshTodaysUsage({bool resetState = false}) async {
    state = const AsyncData({
      'com.example.app': UsageModel(screenTime: 3600),
    });
  }
}

class _FailingUsageNotifier extends TodaysUsageNotifier {
  _FailingUsageNotifier() : super(const []);

  @override
  Future<void> refreshTodaysUsage({bool resetState = false}) async {
    state = AsyncError(StateError('usage_read_failed'), StackTrace.empty);
  }
}
