import 'dart:async';
import 'dart:convert';

import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/agent_core/agent_core.dart';
import 'package:mindful/features/agent_core/agent_sandbox_port.dart';
import 'package:mindful/features/sandbox/sandbox_api.dart';
import 'package:mindful/features/ai_policy/ai_policy_models.dart';
import 'package:mindful/features/momentum/momentum_api.dart';
import 'package:mindful/features/notification_replies/notification_replies_models.dart';
import 'package:mindful/features/shizuku/shizuku_api.dart';
import 'package:mindful/features/supervision/supervision_api.dart';

import '../notification_replies/notification_replies_fixtures.dart';

void main() {
  test('sandbox requires confirmation and preserves a nonzero exit', () async {
    final sandbox = _FakeSandboxPort(exitCode: 7);
    final runner = AgentToolRunner(ports: _ports(sandbox: sandbox));
    final proposal = await runner.prepare(const AgentToolCall(toolCallId: 'shell-1',
        toolName: 'sandbox.execute', arguments: {'argv': ['/bin/sh', '-c', 'exit 7']}));
    expect(sandbox.executions, 0);
    final receipt = await runner.confirm(proposal.token);
    expect(sandbox.executions, 1);
    expect(receipt.status, AgentToolStatus.failed);
    expect(receipt.localOnlyData['exitCode'], 7);
    await runner.confirm(proposal.token);
    expect(sandbox.executions, 1);
  });

  test('sandbox model output is UTF-8 bounded without split characters', () async {
    final sandbox = _FakeSandboxPort(output: '中' * 10000);
    final runner = AgentToolRunner(ports: _ports(sandbox: sandbox));
    final proposal = await runner.prepare(const AgentToolCall(toolCallId: 'shell-1',
        toolName: 'sandbox.execute', arguments: {'argv': ['python3', '-c', 'print(1)']}));
    final receipt = await runner.confirm(proposal.token);
    final facts = jsonDecode(receipt.modelVisibleSummary!) as Map;
    expect(utf8.encode(facts['output'] as String).length, lessThanOrEqualTo(16384));
    expect(facts['output'], isNot(contains('\uFFFD')));
    expect(facts['modelOutputTruncated'], true);
    expect(receipt.localOnlyData['output'], sandbox.output);
  });

  test('sandbox output drain error cannot be completed even with exit zero', () async {
    final sandbox = _FakeSandboxPort(error: 'output_drain_failed');
    final runner = AgentToolRunner(ports: _ports(sandbox: sandbox));
    final proposal = await runner.prepare(const AgentToolCall(toolCallId: 'shell-1',
        toolName: 'sandbox.execute', arguments: {'argv': ['/bin/true']}));
    expect((await runner.confirm(proposal.token)).status, AgentToolStatus.failed);
  });

  test('no-progress guard finishes with paired receipts and resets on new input', () async {
    final transport = _SequenceTransport([
      _response('device.status', '{}', 'repeat-1'),
      _response('device.status', '{}', 'repeat-2'),
      _response('device.status', '{}', 'repeat-3'),
      _textResponse('下一轮正常。'),
    ]);
    final conversation = AgentConversation(
      transport: transport, runner: AgentToolRunner(ports: _ports()), model: 'test-model',
    );
    final turn = await conversation.send('查询状态');
    expect(turn.finished, isTrue);
    expect(turn.results, hasLength(3));
    expect(transport.requests, hasLength(3));
    expect(conversation.history.where((m) => m['role'] == 'tool'), hasLength(3));
    expect(conversation.history.last['content'], contains('FuFuJiii 已停止'));
    expect((await conversation.send('继续新任务')).finished, isTrue);
    expect(transport.requests, hasLength(4));
  });

  test('loop stop pairs and rejects remaining batch calls without preparing writes', () async {
    final last = _response('device.status', '{}', 'repeat-3');
    final calls = (((last['choices'] as List).first as Map)['message'] as Map)['tool_calls'] as List;
    calls.add({'id': 'write-after-loop', 'type': 'function', 'function': {
      'name': 'supervision.set_enabled', 'arguments': '{"enabled":true}',
    }});
    final transport = _SequenceTransport([
      _response('device.status', '{}', 'repeat-1'),
      _response('device.status', '{}', 'repeat-2'), last,
    ]);
    final conversation = AgentConversation(
      transport: transport, runner: AgentToolRunner(ports: _ports()), model: 'test-model',
    );
    final turn = await conversation.send('检查');
    expect(turn.finished, isTrue);
    expect(turn.pendingProposal, isNull);
    expect(turn.results.last.errorCode, 'tool_loop_detected');
    expect(conversation.history.where((m) => m['role'] == 'tool'), hasLength(4));
  });

  group('AgentToolRegistry', () {
    test('parses one strict function call', () {
      final calls = AgentToolRegistry().parseToolCalls({
        'choices': [
          {
            'message': {
              'content': null,
              'tool_calls': [
                {
                  'id': 'call-1',
                  'type': 'function',
                  'function': {'name': 'device.status', 'arguments': '{}'},
                }
              ],
            },
          }
        ],
      });

      expect(calls, hasLength(1));
      expect(calls.single.toolName, 'device.status');
      expect(calls.single.arguments, isEmpty);
    });

    test('rejects unknown tools, duplicate ids and extra arguments', () {
      final registry = AgentToolRegistry();

      expect(
        () =>
            registry.parseToolCalls(_response('unknown.tool', '{}', 'call-1')),
        throwsA(isA<AgentProtocolException>()),
      );
      expect(
        () => registry.parseToolCalls(
            _response('device.status', '{}', 'call-1', secondId: 'call-1')),
        throwsA(isA<AgentProtocolException>()),
      );
      expect(
        () => registry.parseToolCalls(
            _response('device.status', '{"extra":true}', 'call-1')),
        throwsA(isA<AgentProtocolException>()),
      );
    });

    test('keeps minutes optional for feedback while validating timed actions',
        () {
      final registry = AgentToolRegistry();
      final complete = registry.validateCall(const AgentToolCall(
        toolCallId: 'call-1',
        toolName: 'supervision.apply_feedback',
        arguments: {'ruleId': 'r1', 'action': 'complete'},
      ));
      expect(complete.arguments['minutes'], isNull);

      final snooze = registry.validateCall(const AgentToolCall(
        toolCallId: 'call-2',
        toolName: 'supervision.apply_feedback',
        arguments: {'ruleId': 'r1', 'action': 'snooze', 'minutes': 10},
      ));
      expect(snooze.arguments['minutes'], 10);

      expect(
        () => registry.validateCall(const AgentToolCall(
          toolCallId: 'call-3',
          toolName: 'supervision.apply_feedback',
          arguments: {'ruleId': 'r1', 'action': 'snooze'},
        )),
        throwsA(isA<AgentProtocolException>()),
      );
    });
  });

  group('AgentToolRunner', () {
    test('reads local state without exposing notification text', () async {
      final ports = _ports(
        notifications: _FakeNotificationPort(
          inbox(text: 'secret body'),
        ),
      );
      final runner = AgentToolRunner(ports: ports);

      final result = await runner.executeRead(const AgentToolCall(
        toolCallId: 'call-1',
        toolName: 'notification.summary',
        arguments: {},
      ));

      expect(result.status, AgentToolStatus.completed);
      expect(result.localOnlyData['totalCount'], 1);
      expect(result.localOnlyData.toString(), isNot(contains('secret body')));
      expect(result.modelVisibleSummary, isNotNull);
      expect(result.modelVisibleSummary, contains('totalCount'));
      expect(result.modelVisibleSummary, isNot(contains('secret body')));
    });

    test('keeps unavailable distinct from zero', () async {
      final runner = AgentToolRunner(
        ports: _ports(usage: _FakeUsagePort.unavailable()),
      );

      final result = await runner.executeRead(const AgentToolCall(
        toolCallId: 'call-1',
        toolName: 'usage.today',
        arguments: {},
      ));

      expect(result.status, AgentToolStatus.unavailable);
      expect(result.localOnlyData, isEmpty);
      expect(result.errorCode, 'unavailable');
    });

    test('does not write before confirmation and confirms exactly once',
        () async {
      final supervision = _FakeSupervisionPort();
      final runner = AgentToolRunner(ports: _ports(supervision: supervision));
      final proposal = await runner.prepare(const AgentToolCall(
        toolCallId: 'call-1',
        toolName: 'supervision.commit_draft',
        arguments: {
          'rules': [
            {
              'title': '学习',
              'kind': 'task',
              'packageName': '',
              'startsAtMs': 1000,
              'endsAtMs': 2000,
              'cooldownMinutes': 10,
            }
          ],
        },
      ));

      expect(supervision.commitCalls, 0);
      final result = await runner.confirm(proposal.token);
      expect(result.status, AgentToolStatus.completed);
      expect(supervision.commitCalls, 1);

      final duplicate = await runner.confirm(proposal.token);
      expect(duplicate.status, AgentToolStatus.rejected);
      expect(duplicate.errorCode, 'invalid_token');
      expect(supervision.commitCalls, 1);
    });

    test('expires a proposal and rejects a changed baseline', () async {
      var now = 1000;
      final supervision = _FakeSupervisionPort();
      final runner = AgentToolRunner(
        ports: _ports(supervision: supervision),
        nowMs: () => now,
      );
      final proposal = await runner.prepare(const AgentToolCall(
        toolCallId: 'call-1',
        toolName: 'supervision.set_enabled',
        arguments: {'enabled': true},
      ));

      now = 1000 + const Duration(minutes: 2).inMilliseconds;
      final expired = await runner.confirm(proposal.token);
      expect(expired.status, AgentToolStatus.expired);
      expect(supervision.setEnabledCalls, 0);

      var staleNow = 3000;
      final staleRunner = AgentToolRunner(
        ports: _ports(supervision: supervision),
        nowMs: () => staleNow,
      );
      final fresh = await staleRunner.prepare(const AgentToolCall(
        toolCallId: 'call-2',
        toolName: 'supervision.set_enabled',
        arguments: {'enabled': true},
      ));
      supervision.snapshot = _snapshot(enabled: false, serviceRunning: true);
      final stale = await staleRunner.confirm(fresh.token);
      expect(stale.status, AgentToolStatus.stale);
      expect(supervision.setEnabledCalls, 0);
    });

    test('uses the current rule version for feedback', () async {
      final supervision = _FakeSupervisionPort();
      final runner = AgentToolRunner(ports: _ports(supervision: supervision));
      final proposal = await runner.prepare(const AgentToolCall(
        toolCallId: 'call-1',
        toolName: 'supervision.apply_feedback',
        arguments: {'ruleId': 'r1', 'action': 'complete'},
      ));

      expect(proposal.summary, contains('反馈'));
      final confirmed = await runner.confirm(proposal.token);
      expect(confirmed.status, AgentToolStatus.completed);
      expect(supervision.lastRuleVersion, 'rule-version-1');
      expect(supervision.lastMinutes, isNull);
      expect(supervision.feedbackCalls, 1);
    });

    test('rejects a second write while one is pending', () async {
      final runner = AgentToolRunner(ports: _ports());
      await runner.prepare(const AgentToolCall(
        toolCallId: 'call-1',
        toolName: 'supervision.set_enabled',
        arguments: {'enabled': true},
      ));

      expect(
        () => runner.prepare(const AgentToolCall(
          toolCallId: 'call-2',
          toolName: 'supervision.set_enabled',
          arguments: {'enabled': false},
        )),
        throwsA(isA<AgentRunnerException>()),
      );
    });

    test('cancels a permission proposal without opening anything', () async {
      final permission = _FakePermissionsPort();
      final runner = AgentToolRunner(
        ports: _ports(permissions: permission),
      );
      final proposal = await runner.prepare(const AgentToolCall(
        toolCallId: 'call-1',
        toolName: 'permission.open',
        arguments: {'capability': 'usageAccess'},
      ));

      final cancelled = await runner.cancel(proposal.token);
      expect(cancelled.status, AgentToolStatus.rejected);
      expect(cancelled.errorCode, 'cancelled');
      expect(permission.opened, isEmpty);
    });

    test('does not report a permission entry as completed unless opened',
        () async {
      final permission = _FakePermissionsPort(shouldOpen: false);
      final runner = AgentToolRunner(
        ports: _ports(permissions: permission),
      );
      final proposal = await runner.prepare(const AgentToolCall(
        toolCallId: 'call-1',
        toolName: 'permission.open',
        arguments: {'capability': 'usageAccess'},
      ));

      final result = await runner.confirm(proposal.token);
      expect(result.status, AgentToolStatus.unavailable);
      expect(result.summary, contains('未确认'));
      expect(result.localOnlyData['opened'], isFalse);
    });

    test('ignores a port result that arrives after dispose', () async {
      final gate = Completer<void>();
      final permission = _FakePermissionsPort(gate: gate);
      final runner = AgentToolRunner(
        ports: _ports(permissions: permission),
      );
      final proposal = await runner.prepare(const AgentToolCall(
        toolCallId: 'call-1',
        toolName: 'permission.open',
        arguments: {'capability': 'usageAccess'},
      ));

      final pending = runner.confirm(proposal.token);
      runner.dispose();
      gate.complete();

      await expectLater(
        pending,
        throwsA(isA<AgentRunnerException>()),
      );
    });

    test('requires confirmation before creating a strict commitment', () async {
      final momentum = _FakeMomentumPort();
      final runner = AgentToolRunner(
        ports: _ports(momentum: momentum),
      );
      final call = AgentToolCall(
        toolCallId: 'call-1',
        toolName: 'momentum.create_commitment',
        arguments: {
          'title': '睡前离机',
          'ruleText': '23:00 后手机离开卧室',
          'verification': 'selfReport',
          'linkedRuleIds': <String>[],
        },
      );

      final prepared = await runner.prepare(call);
      expect(momentum.createCalls, 0);
      final result = await runner.confirm(prepared.token);
      expect(result.status, AgentToolStatus.completed);
      expect(momentum.createCalls, 1);
      expect(momentum.lastVerification, 'selfReport');
    });

    test('does not write a verdict when momentum is not attached', () async {
      final runner = AgentToolRunner(ports: _ports());
      await expectLater(
        runner.prepare(AgentToolCall(
          toolCallId: 'call-1',
          toolName: 'momentum.decide_verdict',
          arguments: {
            'pendingVerdictId': '00000000-0000-4000-8000-000000000002',
            'outcome': 'violation',
          },
        )),
        throwsA(isA<AgentRunnerException>()),
      );
    });
  });

  group('AgentConversation', () {
    test('loops read receipts back into the same turn', () async {
      final transport = _SequenceTransport([
        _response('device.status', '{}', 'call-1'),
        _textResponse('设备状态正常。'),
      ]);
      final conversation = AgentConversation(
        transport: transport,
        runner: AgentToolRunner(ports: _ports()),
        model: 'test-model',
      );

      final turn = await conversation.send('检查设备');

      expect(turn.finished, isTrue);
      expect(transport.requests, hasLength(2));
      expect(transport.requests.last['messages'] is List, isTrue);
      final toolMessage = (transport.requests.last['messages'] as List)
          .whereType<Map>()
          .firstWhere((message) => message['role'] == 'tool');
      expect(toolMessage['content'].toString(), contains('device.status'));
      expect(
          toolMessage['content'].toString(), isNot(contains('localOnlyData')));
    });

    test('stops for confirmation and resumes with only a bounded receipt',
        () async {
      final training = _FakeSupervisionPort();
      final runner = AgentToolRunner(ports: _ports(supervision: training));
      final transport = _SequenceTransport([
        _response(
          'supervision.set_enabled',
          '{"enabled":true}',
          'call-1',
        ),
        _response(
          'supervision.set_enabled',
          '{"enabled":true}',
          'call-2',
        ),
        _textResponse('已处理。'),
      ]);
      final conversation = AgentConversation(
        transport: transport,
        runner: runner,
        model: 'test-model',
      );

      final first = await conversation.send('打开监督');
      expect(first.finished, isFalse);
      expect(first.pendingProposal, isNotNull);
      expect(first.pendingProposal!.token, hasLength(64));
      expect(
        first.results.single.localOnlyData.toString(),
        isNot(contains(first.pendingProposal!.token)),
      );
      expect(first.results.single.toMap().toString(),
          isNot(contains(first.pendingProposal!.token)));
      expect(training.setEnabledCalls, 0);
      expect(transport.requests, hasLength(1));
      await expectLater(
        conversation.send('再发一条'),
        throwsA(isA<AgentConversationException>()),
      );
      final countBeforeCancel = transport.requests.length;
      await conversation.cancelTurn();
      expect(conversation.pendingProposal, isNull);
      expect(transport.requests, hasLength(countBeforeCancel));
      expect(training.setEnabledCalls, 0);

      final newTurn = await conversation.send('重新打开监督');
      expect(newTurn.pendingProposal, isNotNull);
      final second = await conversation.resolveProposal(confirmed: true);

      expect(second.finished, isTrue);
      expect(training.setEnabledCalls, 1);
      expect(transport.requests, hasLength(3));
      final messages = transport.requests.last['messages'] as List;
      final toolMessage = messages
          .whereType<Map>()
          .where((message) => message['role'] == 'tool')
          .last;
      expect(toolMessage['content'].toString(), contains('completed'));
      expect(toolMessage['content'].toString(), isNot(contains('token')));
      expect(
          toolMessage['content'].toString(), isNot(contains('localOnlyData')));
    });

    test('rejects a provisional receipt and keeps the proposal pending',
        () async {
      final runner = AgentToolRunner(ports: _ports());
      final transport = _SequenceTransport([
        _response(
          'supervision.set_enabled',
          '{"enabled":true}',
          'call-1',
        ),
      ]);
      final conversation = AgentConversation(
        transport: transport,
        runner: runner,
        model: 'test-model',
      );
      final first = await conversation.send('打开监督');
      final provisional = AgentToolResult(
        toolCallId: first.pendingProposal!.call.toolCallId,
        toolName: first.pendingProposal!.call.toolName,
        status: AgentToolStatus.proposed,
        atMs: 1,
        summary: '尚未执行',
      );

      await expectLater(
        conversation.completeProposal(provisional),
        throwsA(isA<AgentConversationException>()),
      );
      expect(conversation.pendingProposal, isNotNull);
    });

    test('rejects multiple write proposals in one model response', () async {
      final runner = AgentToolRunner(ports: _ports());
      final transport = _SequenceTransport([
        _response(
          'supervision.set_enabled',
          '{"enabled":true}',
          'call-1',
          secondId: 'call-2',
        ),
      ]);
      final conversation = AgentConversation(
        transport: transport,
        runner: runner,
        model: 'test-model',
      );

      await expectLater(
        conversation.send('打开监督'),
        throwsA(isA<AgentRunnerException>()),
      );
      expect(conversation.pendingProposal, isNull);
    });
  });

  group('HttpAgentModelTransport', () {
    test('rejects a non-HTTPS endpoint before opening a connection', () async {
      final transport = HttpAgentModelTransport(
        config: const AiPolicyConfig(
          fullEndpointUrl: 'http://example.com/v1/chat/completions',
          model: 'test-model',
        ),
        apiKey: 'test-key',
      );

      await expectLater(
        transport.complete({'model': 'test-model', 'messages': []}),
        throwsA(isA<AiPolicyException>()),
      );
    });

    test('rejects an oversized request before opening a connection', () async {
      final transport = HttpAgentModelTransport(
        config: const AiPolicyConfig(
          fullEndpointUrl: 'https://example.com/v1/chat/completions',
          model: 'test-model',
        ),
        apiKey: 'test-key',
      );

      await expectLater(
        transport.complete({
          'model': 'test-model',
          'messages': [
            {
              'role': 'user',
              'content': 'x' * (HttpAgentModelTransport.maxRequestBytes + 1)
            }
          ],
        }),
        throwsA(isA<AgentConversationException>()),
      );
    });
  });

  test('AgentRuntime assembles the guarded runner with injectable ports',
      () async {
    final runtime = AgentRuntime(
      config: const AiPolicyConfig(
        fullEndpointUrl: 'https://example.com/v1/chat/completions',
        model: 'test-model',
      ),
      apiKey: 'test-key',
      readTodayUsage: () async => {'seconds': 10, 'appCount': 1},
      transport: _SequenceTransport([_textResponse('ok')]),
      supervision: _FakeSupervisionPort(),
      notifications: _FakeNotificationPort(_emptyInbox()),
      device: _FakeDevicePort(),
      shizuku: _FakeShizukuPort(),
      permissions: _FakePermissionsPort(),
    );

    final turn = await runtime.conversation.send('你好');
    expect(turn.finished, isTrue);
    expect(turn.results, isEmpty);
    runtime.dispose();
  });

  group('Model-visible facts', () {
    test('usage facts expose totals and top apps', () async {
      final runner = AgentToolRunner(
        ports: _ports(
          usage: _MapUsagePort({
            'com.example.app': {'foregroundSeconds': 3600},
            'com.example.two': {'foregroundSeconds': 600},
          }),
        ),
      );

      final result = await runner.executeRead(const AgentToolCall(
        toolCallId: 'call-1',
        toolName: 'usage.today',
        arguments: {},
      ));

      expect(result.status, AgentToolStatus.completed);
      expect(result.modelVisibleSummary, contains('"totalMinutes":70'));
      expect(result.modelVisibleSummary, contains('com.example.app'));
      expect(result.localOnlyData['com.example.app'], isNotNull);
    });

    test(
        'supervision facts expose rule and observation ids for follow-up tools',
        () async {
      final supervision = _FakeSupervisionPort()
        ..snapshot = SupervisionSnapshot(
          schemaVersion: 1,
          enabled: true,
          rules: [_rule()],
          events: const [],
          usageAccess: true,
          notificationsAllowed: true,
          serviceRunning: true,
          lastObservedPackage: 'com.example.app',
          lastObservedAtMs: 5,
          observations: const [
            SupervisionObservation(
              id: 'obs-1',
              sessionId: 'session-1',
              atMs: 5,
              elapsedMs: 5,
              kind: 'avoidApp',
              packageName: 'com.example.app',
              reason: 'rule_match',
            )
          ],
        );
      final runner = AgentToolRunner(ports: _ports(supervision: supervision));

      final result = await runner.executeRead(const AgentToolCall(
        toolCallId: 'call-1',
        toolName: 'supervision.snapshot',
        arguments: {},
      ));

      expect(result.modelVisibleSummary, contains('"id":"r1"'));
      expect(result.modelVisibleSummary, contains('"id":"obs-1"'));
      expect(result.modelVisibleSummary, isNot(contains('localOnlyData')));
    });

    test('tool receipts are JSON strings that carry facts', () async {
      final transport = _SequenceTransport([
        _response('usage.today', '{}', 'call-1'),
        _textResponse('今天共 1 分钟。'),
      ]);
      final conversation = AgentConversation(
        transport: transport,
        runner: AgentToolRunner(ports: _ports()),
        model: 'test-model',
      );

      await conversation.send('今天用了多久');

      final toolMessage = (transport.requests.last['messages'] as List)
          .whereType<Map>()
          .firstWhere((message) => message['role'] == 'tool');
      expect(toolMessage['content'], isA<String>());
      expect(toolMessage['content'], contains('"facts"'));
      expect(toolMessage['content'], contains('usage.today'));
    });

    test('schemas advertise arrays and enums for list arguments', () async {
      final transport = _SequenceTransport([_textResponse('ok')]);
      final conversation = AgentConversation(
        transport: transport,
        runner: AgentToolRunner(ports: _ports()),
        model: 'test-model',
      );

      await conversation.send('hi');
      final tools = (transport.requests.single['tools'] as List).cast<Map>();
      final commitment = tools.firstWhere(
          (tool) => tool['function']['name'] == 'momentum.create_commitment');
      final properties =
          (commitment['function'] as Map)['parameters']['properties'] as Map;
      expect(properties['linkedRuleIds']['type'], 'array');
      expect(properties['linkedRuleIds']['items']['type'], 'string');

      final draft = tools.firstWhere(
          (tool) => tool['function']['name'] == 'supervision.commit_draft');
      final draftProperties =
          (draft['function'] as Map)['parameters']['properties'] as Map;
      expect(draftProperties['rules']['type'], 'array');
      expect(draftProperties['rules']['items']['type'], 'object');
    });
  });

  group('Streaming', () {
    test('emits deltas and still returns the completed turn', () async {
      final transport = _StreamingTransport('你好，机主。');
      final conversation = AgentConversation(
        transport: transport,
        runner: AgentToolRunner(ports: _ports()),
        model: 'test-model',
      );

      final seen = <String>[];
      final turn = await conversation.send('hi', onDelta: seen.add);

      expect(seen.join(), '你好，机主。');
      expect(turn.finished, isTrue);
      expect(transport.streamRequests, 1);
    });

    test('cancel aborts the transport and clears pending state', () async {
      final transport = _StreamingTransport('慢回复', hold: true);
      final conversation = AgentConversation(
        transport: transport,
        runner: AgentToolRunner(ports: _ports()),
        model: 'test-model',
      );

      final pending = expectLater(
        conversation.send('hi', onDelta: (_) {}),
        throwsA(isA<AgentConversationException>()),
      );
      await Future<void>.delayed(Duration.zero);
      await conversation.cancelTurn();

      expect(transport.cancelled, isTrue);
      expect(conversation.pendingProposal, isNull);
      await pending;
    });

    test('parseAgentEventStream assembles text and tool-call fragments',
        () async {
      final lines = [
        'data: {"choices":[{"delta":{"content":"你"}}]}',
        'data: {"choices":[{"delta":{"content":"好"}}]}',
        'data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1",'
            '"function":{"name":"usage.today","arguments":"{"}}]}}]}',
        'data: {"choices":[{"delta":{"tool_calls":[{"index":0,'
            '"function":{"arguments":"}"}}]}}]}',
        'data: [DONE]',
      ];
      final seen = <String>[];

      final response = await parseAgentEventStream(
        Stream<String>.fromIterable(lines),
        onDelta: seen.add,
      );

      expect(seen.join(), '你好');
      final message =
          ((response as Map)['choices'] as List).first['message'] as Map;
      expect(message['content'], '你好');
      final call = (message['tool_calls'] as List).first as Map;
      expect(call['id'], 'call_1');
      expect(call['function']['name'], 'usage.today');
      expect(call['function']['arguments'], '{}');
    });
  });

  test('discardProposal clears an expired proposal and keeps the chat usable',
      () async {
    final runner = AgentToolRunner(ports: _ports());
    final transport = _SequenceTransport([
      _response('supervision.set_enabled', '{"enabled":true}', 'call-1'),
      _textResponse('继续。'),
    ]);
    final conversation = AgentConversation(
      transport: transport,
      runner: runner,
      model: 'test-model',
    );

    final first = await conversation.send('打开监督');
    expect(first.pendingProposal, isNotNull);
    await conversation.discardProposal();
    expect(conversation.pendingProposal, isNull);

    final next = await conversation.send('换个话题');
    expect(next.finished, isTrue);
    expect(transport.requests, hasLength(2));
  });
}

Map<String, Object?> _response(String name, String arguments, String id,
        {String? secondId}) =>
    {
      'choices': [
        {
          'message': {
            'content': null,
            'tool_calls': [
              {
                'id': id,
                'type': 'function',
                'function': {'name': name, 'arguments': arguments},
              },
              if (secondId != null)
                {
                  'id': secondId,
                  'type': 'function',
                  'function': {'name': name, 'arguments': arguments},
                }
            ],
          },
        }
      ],
    };

Map<String, Object?> _textResponse(String text) => {
      'choices': [
        {
          'message': {'content': text},
        }
      ],
    };

class _SequenceTransport implements AgentModelTransport {
  _SequenceTransport(this.responses);
  final List<Object?> responses;
  final List<Map<String, Object?>> requests = [];

  @override
  Future<Object?> complete(Map<String, Object?> request) async {
    requests.add(request);
    return responses.removeAt(0);
  }
}

AgentPorts _ports({
  _FakeSupervisionPort? supervision,
  _FakeNotificationPort? notifications,
  AgentUsagePort? usage,
  _FakePermissionsPort? permissions,
  AgentMomentumPort? momentum,
  AgentSandboxPort? sandbox,
}) =>
    AgentPorts(
      supervision: supervision ?? _FakeSupervisionPort(),
      notifications: notifications ?? _FakeNotificationPort(_emptyInbox()),
      device: _FakeDevicePort(),
      usage: usage ?? _FakeUsagePort.available(),
      shizuku: _FakeShizukuPort(),
      permissions: permissions ?? _FakePermissionsPort(),
      momentum: momentum,
      sandbox: sandbox,
    );

class _FakeSandboxPort implements AgentSandboxPort {
  _FakeSandboxPort({this.exitCode = 0, this.output = '', this.error});
  final int exitCode;
  final String output;
  final String? error;
  var executions = 0;
  @override
  Future<SandboxStatus> getStatus() async => SandboxStatus.fromMap({
    'schemaVersion': 1, 'state': 'ready', 'runtimeVersion': 'test',
    'error': null, 'strongIsolation': false, 'networkIsolation': false,
  });
  @override
  Future<SandboxStatus> install() => getStatus();
  @override
  Future<SandboxExecution> execute({required String executionId, required List<String> argv,
      required String cwd, required int timeoutMs}) async {
    executions++;
    return SandboxExecution.fromMap({
      'schemaVersion': 1, 'executionId': executionId, 'state': 'exited',
      'exitCode': exitCode, 'output': output, 'totalOutputBytes': utf8.encode(output).length,
      'truncated': false, 'startedAtMs': 1, 'finishedAtMs': 2, 'cleanup': 'unknown', 'error': error,
    });
  }
  @override
  Future<SandboxExecution> cancel(String executionId) => throw UnimplementedError();
  @override
  Future<void> close() async {}
}

SupervisionSnapshot _snapshot({
  bool enabled = true,
  bool serviceRunning = true,
  List<SupervisionRule>? rules,
}) =>
    SupervisionSnapshot(
      schemaVersion: 1,
      enabled: enabled,
      rules: rules ?? [_rule()],
      events: const [],
      usageAccess: true,
      notificationsAllowed: true,
      serviceRunning: serviceRunning,
      lastObservedPackage: null,
      lastObservedAtMs: null,
      ruleStates: [
        const SupervisionRuleState(
          ruleId: 'r1',
          ruleVersion: 'rule-version-1',
          suppressedUntilMs: null,
          completed: false,
        ),
      ],
      observations: const [],
    );

SupervisionRule _rule() => const SupervisionRule(
      id: 'r1',
      title: '规则',
      kind: 'task',
      packageName: '',
      startsAtMs: 1,
      endsAtMs: 2,
      enabled: true,
      cooldownMinutes: 10,
    );

ReplyInboxSnapshot _emptyInbox() =>
    ReplyInboxSnapshot.fromMap(const {'schemaVersion': 1, 'entries': []});

class _FakeSupervisionPort implements AgentSupervisionPort {
  SupervisionSnapshot snapshot = _snapshot();
  int commitCalls = 0;
  int feedbackCalls = 0;
  int setEnabledCalls = 0;
  String? lastRuleVersion;
  int? lastMinutes;

  @override
  Future<SupervisionSnapshot> getSnapshot() async => snapshot;

  @override
  Future<SupervisionSnapshot> commitDraft({
    required String operationId,
    required List<SupervisionRule> baseRules,
    required List<SupervisionRule> rules,
  }) async {
    commitCalls++;
    snapshot = _snapshot(rules: [...baseRules, ...rules], enabled: false);
    return snapshot;
  }

  @override
  Future<SupervisionSnapshot> applyFeedback({
    required String operationId,
    required String ruleId,
    required String ruleVersion,
    required String action,
    int? minutes,
  }) async {
    feedbackCalls++;
    lastRuleVersion = ruleVersion;
    lastMinutes = minutes;
    return snapshot;
  }

  @override
  Future<SupervisionSnapshot> setEnabled(bool enabled) async {
    setEnabledCalls++;
    snapshot = _snapshot(enabled: enabled);
    return snapshot;
  }
}

class _FakeNotificationPort implements AgentNotificationPort {
  _FakeNotificationPort(this.value);
  ReplyInboxSnapshot value;

  @override
  Future<ReplyInboxSnapshot> getSnapshot() async => value;

  @override
  Future<ReplyInboxSnapshot> markReviewed(String id) async {
    value = ReplyInboxSnapshot.fromMap({
      'schemaVersion': 1,
      'entries': [
        for (final entry in value.entries)
          {
            'id': entry.id,
            'ruleId': entry.ruleId,
            'ruleVersion': entry.ruleVersion,
            'publicationId': entry.publicationId,
            'receivedAtMs': entry.receivedAtMs,
            'text': entry.text,
            'reviewed': entry.reviewed || entry.id == id,
          }
      ],
    });
    return value;
  }
}

class _FakeUsagePort implements AgentUsagePort {
  _FakeUsagePort.available() : unavailable = false;
  _FakeUsagePort.unavailable() : unavailable = true;
  final bool unavailable;

  @override
  Future<Map<String, Object?>> today() async {
    if (unavailable) throw const AgentUnavailableException();
    return {'seconds': 0, 'appCount': 0};
  }
}

class _MapUsagePort implements AgentUsagePort {
  _MapUsagePort(this.data);
  final Map<String, Object?> data;

  @override
  Future<Map<String, Object?>> today() async => data;
}

class _StreamingTransport implements AgentStreamingTransport {
  _StreamingTransport(this.text, {this.hold = false});
  final String text;
  final bool hold;
  final Completer<void> _gate = Completer<void>();
  bool cancelled = false;
  int streamRequests = 0;

  @override
  Future<Object?> complete(Map<String, Object?> request) =>
      completeStreaming(request);

  @override
  Future<Object?> completeStreaming(
    Map<String, Object?> request, {
    void Function(String delta)? onDelta,
  }) async {
    streamRequests++;
    if (hold) {
      await _gate.future;
      if (cancelled) {
        throw const AgentConversationException('cancelled', '已取消');
      }
    }
    for (final chunk in text.split('')) {
      onDelta?.call(chunk);
    }
    return _textResponse(text);
  }

  @override
  void cancel() {
    cancelled = true;
    if (!_gate.isCompleted) _gate.complete();
  }

  void release() {
    if (!_gate.isCompleted) _gate.complete();
  }
}

class _FakeDevicePort implements AgentDevicePort {
  @override
  Future<Map<String, Object?>> status() async => {'online': true};
}

class _FakeShizukuPort implements AgentShizukuPort {
  @override
  Future<ShizukuSnapshot> getSnapshot() async => ShizukuSnapshot.fromMap({
        'schemaVersion': 1,
        'state': 'notRunning',
        'binderAlive': false,
        'permissionGranted': false,
        'managerInstalled': false,
        'backendUid': null,
        'backendVersion': null,
        'permissions': {
          for (final capability in shizukuCapabilities)
            capability: {'supported': false, 'granted': null},
        },
      });
}

class _FakePermissionsPort implements AgentPermissionPort {
  _FakePermissionsPort({this.shouldOpen = true, this.gate});
  final bool shouldOpen;
  final Completer<void>? gate;
  final List<String> opened = [];

  @override
  Future<Map<String, Object?>> open(String capability) async {
    await gate?.future;
    opened.add(capability);
    return {'opened': shouldOpen, 'granted': false};
  }
}

class _FakeMomentumPort implements AgentMomentumPort {
  MomentumSnapshot snapshot = MomentumSnapshot.fromMap(const {
    'schemaVersion': 1,
    'commitments': [],
    'pendingVerdicts': [],
    'precedents': [],
    'verdicts': [],
    'error': null,
  });
  int createCalls = 0;
  String? lastVerification;

  @override
  Future<MomentumSnapshot> getSnapshot() async => snapshot;

  @override
  Future<MomentumSnapshot> createCommitment({
    required String operationId,
    required String title,
    required String ruleText,
    required String verification,
    required List<String> linkedRuleIds,
  }) async {
    createCalls++;
    lastVerification = verification;
    return snapshot;
  }

  @override
  Future<MomentumSnapshot> raisePendingVerdict({
    required String operationId,
    required String commitmentId,
    required String source,
    required List<String> evidenceIds,
  }) async =>
      snapshot;

  @override
  Future<MomentumSnapshot> decideVerdict({
    required String operationId,
    required String verdictId,
    required String pendingVerdictId,
    required String outcome,
    String? precedentId,
    String? precedentDescription,
  }) async =>
      snapshot;

  @override
  Future<MomentumSnapshot> archiveCommitment({
    required String operationId,
    required String commitmentId,
  }) async =>
      snapshot;
}
