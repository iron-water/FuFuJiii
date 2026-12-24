import 'dart:io';

import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/agent_core/agent_models.dart';
import 'package:mindful/features/agent_ui/agent_message.dart';
import 'package:mindful/features/agent_ui/agent_session_store.dart';

void main() {
  late Directory directory;

  setUp(() async {
    directory = await Directory.systemTemp.createTemp('fufujiii_agent_sessions_');
  });

  tearDown(() async {
    if (await directory.exists()) {
      await directory.delete(recursive: true);
    }
  });

  FileAgentSessionStore createStore() =>
      FileAgentSessionStore(directoryProvider: () async => directory);

  test('round-trips a session and drops short-lived proposals', () async {
    final store = createStore();
    final now = DateTime.now().millisecondsSinceEpoch;
    final proposal = AgentActionProposal(
      token: 't' * 64,
      call: const AgentToolCall(
        toolCallId: 'call-1',
        toolName: 'supervision.set_enabled',
        arguments: {'enabled': true},
      ),
      toolName: 'supervision.set_enabled',
      risk: AgentToolRisk.write,
      summary: '将启用本机监督。',
      atMs: now,
      expiresAtMs: now + 120000,
      baseline: const {'enabled': false},
      argumentsDigest: '{}',
    );
    final session = AgentChatSession(
      id: 's_test_session_01',
      title: '睡前离机',
      createdAtMs: now,
      updatedAtMs: now,
      messages: [
        AgentUiMessage.user('今晚 23 点后不碰手机'),
        const AgentUiMessage(
          type: AgentChatBubbleType.toolResult,
          content: '已读取当天使用聚合。',
          atMs: 1,
          toolResult: AgentToolResult(
            toolCallId: 'call-0',
            toolName: 'usage.today',
            status: AgentToolStatus.completed,
            atMs: 1,
            summary: '已读取当天使用聚合。',
            localOnlyData: {'secret': 'must not persist'},
          ),
        ),
        AgentUiMessage.proposal(proposal),
      ],
      modelMessages: [
        {'role': 'user', 'content': '今晚 23 点后不碰手机'},
        {
          'role': 'assistant',
          'content': '好的。',
        },
      ],
    );

    await store.save(session);
    final loaded = await store.load(session.id);

    expect(loaded, isNotNull);
    expect(loaded!.title, '睡前离机');
    expect(loaded.messages, hasLength(2));
    expect(loaded.messages.last.type, AgentChatBubbleType.toolResult);
    expect(loaded.messages.last.toolResult?.toolName, 'usage.today');
    expect(loaded.messages.any((m) => m.type == AgentChatBubbleType.proposal),
        isFalse);
    expect(loaded.modelMessages, hasLength(2));

    final raw =
        await File('${directory.path}/s_test_session_01.json').readAsString();
    expect(raw, isNot(contains('must not persist')));
    expect(raw, isNot(contains('confirmation')));
  });

  test('lists sessions newest first and skips corrupt files', () async {
    final store = createStore();
    await store.save(AgentChatSession(
      id: 's_older_session_01',
      title: '旧会话',
      createdAtMs: 1,
      updatedAtMs: 10,
      messages: const [],
      modelMessages: const [],
    ));
    await store.save(AgentChatSession(
      id: 's_newer_session_02',
      title: '新会话',
      createdAtMs: 2,
      updatedAtMs: 20,
      messages: const [],
      modelMessages: const [],
    ));
    await File('${directory.path}/broken.json').writeAsString('{not json');

    final sessions = await store.list();

    expect(sessions.map((session) => session.id),
        ['s_newer_session_02', 's_older_session_01']);
  });

  test('rejects unsafe ids and tolerates a missing session', () async {
    final store = createStore();
    expect(await store.load('../escape'), isNull);
    expect(await store.load('s_missing_session_01'), isNull);
    await expectLater(
      store.save(AgentChatSession(
        id: '../escape',
        title: 'x',
        createdAtMs: 0,
        updatedAtMs: 0,
        messages: const [],
        modelMessages: const [],
      )),
      throwsArgumentError,
    );
  });

  test('title is derived from the first user message', () {
    expect(agentSessionTitle('  今晚   23 点后不碰手机  '), '今晚 23 点后不碰手机');
    expect(agentSessionTitle(''), '新对话');
    expect(agentSessionTitle('a' * 40).endsWith('…'), isTrue);
  });
}
