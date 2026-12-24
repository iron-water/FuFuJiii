import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/ai_policy/ai_policy_models.dart';
import 'package:mindful/features/ai_policy/ai_policy_transport.dart';
import 'package:mindful/features/assistant_home/assistant_chat_controller.dart';
import 'package:mindful/features/assistant_home/assistant_chat_view.dart';
import 'package:mindful/features/supervision/supervision_api.dart';

/// Configurable transport: records the body and resolves/rejects on demand.
class _FakeTransport implements AiPolicyTransport {
  _FakeTransport({this.reply = '好的', this.error});
  final String reply;
  final AiPolicyException? error;
  Map<String, Object>? lastBody;
  String? lastApiKey;
  int calls = 0;
  Completer<String>? _pending;

  bool hold = false;

  @override
  Future<String> generate({
    required AiPolicyConfig config,
    required String apiKey,
    required Map<String, Object> body,
    required AiPolicyCancellation cancellation,
  }) {
    calls++;
    lastBody = body;
    lastApiKey = apiKey;
    if (hold) {
      _pending = Completer<String>();
      cancellation.onCancel(() {
        if (!_pending!.isCompleted) {
          _pending!
              .completeError(const AiPolicyException('cancelled', '请求已取消。'));
        }
      });
      return _pending!.future;
    }
    if (error != null) return Future.error(error!);
    return Future.value(reply);
  }

  void finish(String value) => _pending!.complete(value);
}

const _config = AiPolicyConfig(
  fullEndpointUrl: 'https://example.test/v1/chat/completions',
  model: 'test-model',
);

AssistantChatController _controller(_FakeTransport transport,
        {AiPolicyConfig config = _config}) =>
    AssistantChatController(
      transport: transport,
      config: () async => config,
    );

void main() {
  group('AssistantChatController', () {
    test('未配置端点时拒绝发送，且不调用 transport', () async {
      final transport = _FakeTransport();
      final controller = _controller(transport, config: const AiPolicyConfig());
      await controller.loadConfig();
      final result = await controller.send(text: '你好', apiKey: 'k');
      expect(result.ok, isFalse);
      expect(transport.calls, 0);
      expect(controller.messages, isEmpty);
    });

    test('空密钥拒绝发送，且不把用户文本写进对话', () async {
      final transport = _FakeTransport();
      final controller = _controller(transport);
      await controller.loadConfig();
      final result = await controller.send(text: '你好', apiKey: '   ');
      expect(result.ok, isFalse);
      expect(transport.calls, 0);
      expect(controller.messages, isEmpty);
    });

    test('成功发送后写入用户消息与助手回复', () async {
      final transport = _FakeTransport(reply: '今晚还有 40 分钟');
      final controller = _controller(transport);
      await controller.loadConfig();
      final result = await controller.send(text: '还剩多久', apiKey: 'secret');
      expect(result.ok, isTrue);
      expect(controller.messages.length, 2);
      expect(controller.messages.first.role, AssistantChatRole.user);
      expect(controller.messages.first.text, '还剩多久');
      expect(controller.messages.last.role, AssistantChatRole.assistant);
      expect(controller.messages.last.text, '今晚还有 40 分钟');
      expect(transport.lastApiKey, 'secret');
    });

    test('请求体带 model 与三条 messages，且不含密钥', () async {
      final transport = _FakeTransport();
      final controller = _controller(transport);
      await controller.loadConfig();
      await controller.send(text: '你好', apiKey: 'top-secret');
      final body = transport.lastBody!;
      expect(body['model'], 'test-model');
      final messages = body['messages'] as List;
      expect(messages.length, 3);
      expect((messages.first as Map)['role'], 'system');
      expect((messages.last as Map)['role'], 'user');
      expect((messages.last as Map)['content'], '你好');
      expect(body.toString().contains('top-secret'), isFalse);
    });

    test('运输层失败时保留用户消息并写入系统提示', () async {
      final transport =
          _FakeTransport(error: const AiPolicyException('http_error', '端点拒绝'));
      final controller = _controller(transport);
      await controller.loadConfig();
      final result = await controller.send(text: '你好', apiKey: 'k');
      expect(result.ok, isFalse);
      expect(result.error, '端点拒绝');
      expect(controller.messages.first.role, AssistantChatRole.user);
      expect(controller.messages.last.role, AssistantChatRole.system);
      expect(controller.messages.last.text, '端点拒绝');
    });

    test('取消后过期结果不会覆盖对话', () async {
      final transport = _FakeTransport()..hold = true;
      final controller = _controller(transport);
      await controller.loadConfig();
      final pending = controller.send(text: '你好', apiKey: 'k');
      expect(controller.sending, isTrue);
      controller.cancelSend();
      expect(controller.sending, isFalse);
      final result = await pending;
      expect(result.ok, isFalse);
      expect(
        controller.messages.where((m) => m.role == AssistantChatRole.assistant),
        isEmpty,
      );
      expect(controller.messages.last.text, '已取消本次请求。');
    });

    test('输入超过上限时拒绝', () async {
      final transport = _FakeTransport();
      final controller = _controller(transport);
      await controller.loadConfig();
      final result = await controller.send(
          text: 'a' * (AssistantChatController.maxInputChars + 1), apiKey: 'k');
      expect(result.ok, isFalse);
      expect(transport.calls, 0);
    });

    test('超过上限时保留最近的消息', () async {
      final transport = _FakeTransport();
      final controller = _controller(transport);
      await controller.loadConfig();
      for (var i = 0; i < AssistantChatController.maxMessages; i++) {
        await controller.send(text: 'm$i', apiKey: 'k');
      }
      expect(controller.messages.length,
          lessThanOrEqualTo(AssistantChatController.maxMessages));
      expect(controller.messages.last.text, isNotEmpty);
    });

    test('清空对话会同时取消进行中的请求', () async {
      final transport = _FakeTransport()..hold = true;
      final controller = _controller(transport);
      await controller.loadConfig();
      unawaited(controller.send(text: '你好', apiKey: 'k'));
      controller.clearConversation();
      expect(controller.messages, isEmpty);
      expect(controller.sending, isFalse);
    });

    test('快照存在时把启用状态和规则写进系统事实', () async {
      final transport = _FakeTransport();
      final controller = _controller(transport);
      await controller.loadConfig();
      await controller.send(
        text: '现在有什么规则',
        apiKey: 'k',
        snapshot: _snapshot(),
      );
      final facts = (transport.lastBody!['messages'] as List)[1] as Map;
      final content = facts['content'] as String;
      expect(content.contains('supervisionEnabled'), isTrue);
      expect(content.contains('rules'), isTrue);
      expect(content.contains('serviceRunning'), isTrue);
    });

    test('第二轮请求带上上一轮的用户与助手消息', () async {
      // 回归：Codex 审核 P1 —— 每轮只发当前一句会让"改成 30 分钟"失去上下文。
      final transport = _FakeTransport(reply: '好的，已改为 30 分钟');
      final controller = _controller(transport);
      await controller.loadConfig();
      await controller.send(text: '定一个 10 分钟的提醒', apiKey: 'k');
      await controller.send(text: '改成 30 分钟', apiKey: 'k');

      final messages = transport.lastBody!['messages'] as List;
      final roles = messages.map((m) => (m as Map)['role']).toList();
      expect(roles.where((r) => r == 'user').length, 2,
          reason: '历史 user 消息必须重放');
      expect(roles.contains('assistant'), isTrue,
          reason: '历史 assistant 消息必须重放');
      expect((messages.first as Map)['role'], 'system');
      expect((messages.last as Map)['content'], '改成 30 分钟');
    });

    test('历史 replay 有上限，不会无限增长', () async {
      final transport = _FakeTransport();
      final controller = _controller(transport);
      await controller.loadConfig();
      for (var i = 0; i < AssistantChatController.maxContextTurns + 10; i++) {
        await controller.send(text: 'm$i', apiKey: 'k');
      }
      final messages = transport.lastBody!['messages'] as List;
      final historyTurns = messages.length - 3; // 2 条 system + 1 条当前 user
      expect(historyTurns,
          lessThanOrEqualTo(AssistantChatController.maxContextTurns));
    });
  });

  group('AssistantChatView', () {
    testWidgets('未配置时显示配置入口，不显示输入框发送', (tester) async {
      final transport = _FakeTransport();
      final controller = AssistantChatController(
        transport: transport,
        config: () async => const AiPolicyConfig(),
      );
      await tester.pumpWidget(MaterialApp(
        home: Scaffold(
          body: SingleChildScrollView(
            child: AssistantChatView(
              controller: controller,
              onOpenConfig: () async {},
            ),
          ),
        ),
      ));
      await tester.pumpAndSettle();
      expect(find.text('尚未配置 AI 端点与模型'), findsOneWidget);
      expect(find.text('去配置端点'), findsOneWidget);
      expect(find.text('还没有对话'), findsOneWidget);
    });

    testWidgets('输入后发送，出现用户气泡与助手回复', (tester) async {
      final transport = _FakeTransport(reply: '收到');
      final controller = AssistantChatController(
        transport: transport,
        config: () async => _config,
      );
      await tester.pumpWidget(MaterialApp(
        home: Scaffold(
          body: SingleChildScrollView(
            child: AssistantChatView(controller: controller),
          ),
        ),
      ));
      await tester.pumpAndSettle();

      await tester.enterText(
          find.widgetWithText(TextField, '本次会话的 API 密钥'), 'k');
      await tester.enterText(
          find.widgetWithText(TextField, '说点什么，或让我帮你做件事…'), '你好');
      await tester.pump();
      await tester.tap(find.byTooltip('发送'));
      await tester.pumpAndSettle();

      expect(find.text('你好'), findsWidgets);
      expect(find.text('收到'), findsOneWidget);
    });

    testWidgets('失败时保留输入文本不丢失', (tester) async {
      final transport =
          _FakeTransport(error: const AiPolicyException('http_error', '端点拒绝'));
      final controller = AssistantChatController(
        transport: transport,
        config: () async => _config,
      );
      await tester.pumpWidget(MaterialApp(
        home: Scaffold(
          body: SingleChildScrollView(
            child: AssistantChatView(controller: controller),
          ),
        ),
      ));
      await tester.pumpAndSettle();

      final keyField = find.widgetWithText(TextField, '本次会话的 API 密钥');
      final inputField = find.widgetWithText(TextField, '说点什么，或让我帮你做件事…');
      await tester.enterText(keyField, 'k');
      await tester.enterText(inputField, '要发出去的话');
      await tester.pump();
      await tester.tap(find.byTooltip('发送'));
      await tester.pumpAndSettle();

      // 失败时用户消息仍留在对话里，不会静默消失。
      expect(find.text('要发出去的话'), findsWidgets);
      expect(find.text('端点拒绝'), findsOneWidget);
    });
  });
}

SupervisionSnapshot _snapshot() => const SupervisionSnapshot(
      schemaVersion: 1,
      enabled: true,
      rules: <SupervisionRule>[
        SupervisionRule(
          id: 'r1',
          title: '学习时段',
          kind: 'task',
          packageName: '',
          startsAtMs: 1000,
          endsAtMs: 2000,
          enabled: true,
          cooldownMinutes: 10,
        ),
      ],
      events: <SupervisionEvent>[],
      usageAccess: true,
      notificationsAllowed: true,
      serviceRunning: true,
      lastObservedPackage: null,
      lastObservedAtMs: null,
    );
