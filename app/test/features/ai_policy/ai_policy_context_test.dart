import 'dart:async';
import 'dart:convert';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/ai_policy/ai_policy_context.dart';
import 'package:mindful/features/ai_policy/ai_policy_controller.dart';
import 'package:mindful/features/ai_policy/ai_policy_models.dart';
import 'package:mindful/features/ai_policy/ai_policy_screen.dart';
import 'package:mindful/features/supervision/supervision_api.dart';

import 'ai_policy_test.dart' as fixtures;

const allowed = 'org.example.app';
const forbidden = 'org.private.app';

SupervisionObservation observation({
  String kind = 'foreground',
  String? package = allowed,
  String session = 'PRIVATE_SESSION',
  String id = 'PRIVATE_OBSERVATION_ID',
  int at = 87654321,
}) =>
    SupervisionObservation(
      id: id,
      sessionId: session,
      atMs: at,
      elapsedMs: at,
      kind: kind,
      packageName: package,
      reason: 'PRIVATE_REASON',
    );

SupervisionFeedback feedback(String action) => SupervisionFeedback(
      operationId: 'PRIVATE_OPERATION_ID',
      ruleId: 'PRIVATE_RULE_ID',
      ruleVersion: 'PRIVATE_VERSION',
      action: action,
      atMs: 87654321,
      untilMs: 87659999,
    );

const reminder = SupervisionEvent(
  id: 'PRIVATE_EVENT_ID',
  ruleId: 'PRIVATE_RULE_ID',
  atMs: 87654321,
  title: 'PRIVATE_TITLE',
  message: 'PRIVATE_BODY',
  packageName: forbidden,
);

SupervisionSnapshot snapshot({
  List<SupervisionObservation> observations = const [],
  List<SupervisionFeedback> feedback = const [],
  List<SupervisionEvent> events = const [],
  bool enabled = false,
  bool running = false,
}) =>
    SupervisionSnapshot(
      schemaVersion: 1,
      enabled: enabled,
      rules: const [],
      events: events,
      usageAccess: true,
      notificationsAllowed: true,
      serviceRunning: running,
      lastObservedPackage: forbidden,
      lastObservedAtMs: 87654321,
      observations: observations,
      feedback: feedback,
      ruleStates: const [
        SupervisionRuleState(
          ruleId: 'PRIVATE_RULE_ID',
          ruleVersion: 'PRIVATE_VERSION',
          suppressedUntilMs: 87659999,
          completed: true,
        ),
      ],
      error: 'PRIVATE_ERROR',
    );

Map<String, dynamic> userBody(fixtures.FakeTransport transport) =>
    jsonDecode((transport.sent!['messages'] as List)[1]['content'])
        as Map<String, dynamic>;

class CountingSupervision extends fixtures.FakeSupervision {
  int reads = 0;
  @override
  Future<SupervisionSnapshot> getSnapshot() {
    reads++;
    return super.getSnapshot();
  }
}

class RecordingStore extends fixtures.MemoryStore {
  int saves = 0;
  @override
  Future<void> save(AiPolicyConfig config) async {
    saves++;
    await super.save(config);
  }
}

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();

  test(
    'projection has only bounded aggregate facts and explicit allowed IDs',
    () {
      final value = snapshot(
        enabled: true,
        running: false,
        events: [reminder],
        feedback: [
          feedback('allow'),
          feedback('allow'),
          feedback('PRIVATE_ACTION'),
        ],
        observations: [
          observation(),
          observation(),
          observation(package: forbidden),
          observation(kind: 'unknown', package: forbidden),
          observation(
            kind: 'screenOff',
            package: null,
            session: 'SECOND_SESSION',
          ),
          observation(kind: 'serviceStopped', package: allowed),
        ],
      );
      final facts = buildAiPolicyContextFacts(value, {allowed, 'org.unseen'});
      expect(facts, {
        'schemaVersion': 1,
        'scope': 'retained_snapshot',
        'supervisionEnabled': true,
        'serviceRunning': false,
        'retainedReminderCount': 1,
        'retainedFeedbackCount': 3,
        'retainedObservationCount': 6,
        'retainedSessionCount': 2,
        'unknownObservationCount': 1,
        'screenOffObservationCount': 1,
        'foregroundChangesByAllowedPackage': {allowed: 2},
        'feedbackActionCounts': {
          'complete': 0,
          'snooze': 0,
          'allow': 2,
          'resume': 0,
        },
        'coverageLimited': true,
        'approximateSamplingMs': 5000,
        'observationRetentionLimit': 200,
      });
      final encoded = jsonEncode(facts);
      for (final privateValue in [
        forbidden,
        'PRIVATE_',
        '87654321',
        'SECOND_SESSION',
        'org.unseen',
      ]) {
        expect(encoded, isNot(contains(privateValue)));
      }
      expect(value.observations.length, 6);
      expect(value.feedback.last.action, 'PRIVATE_ACTION');
    },
  );

  test('caps source collections and freezes nested counts independently', () {
    final source = List.generate(
      205,
      (index) => observation(
        package: index < 200 ? allowed : forbidden,
        session: index < 200 ? 'one' : 'overflow',
      ),
    );
    final facts = buildAiPolicyContextFacts(
      snapshot(
        observations: source,
        events: List.filled(105, reminder),
        feedback: List.generate(
          105,
          (index) => feedback(index < 100 ? 'resume' : 'allow'),
        ),
      ),
      {allowed, forbidden},
    );
    expect(facts['retainedObservationCount'], 200);
    expect(facts['retainedSessionCount'], 1);
    expect(facts['retainedReminderCount'], 100);
    expect(facts['retainedFeedbackCount'], 100);
    expect(facts['foregroundChangesByAllowedPackage'], {allowed: 200});
    expect((facts['feedbackActionCounts'] as Map)['resume'], 100);
    expect(() => facts['scope'] = 'changed', throwsUnsupportedError);
    expect(
      () => (facts['foregroundChangesByAllowedPackage'] as Map)[allowed] = 0,
      throwsUnsupportedError,
    );
    expect(
      () => (facts['feedbackActionCounts'] as Map)['resume'] = 0,
      throwsUnsupportedError,
    );
    source.clear();
    expect(facts['retainedObservationCount'], 200);
    expect((facts['foregroundChangesByAllowedPackage'] as Map)[allowed], 200);
  });

  test(
    'empty facts preserve limited coverage and no assumed package usage',
    () {
      final facts = buildAiPolicyContextFacts(snapshot(), {allowed});
      expect(facts['retainedObservationCount'], 0);
      expect(facts['retainedSessionCount'], 0);
      expect(facts['foregroundChangesByAllowedPackage'], isEmpty);
      expect(facts['coverageLimited'], true);
    },
  );

  test(
    'default off omits context; opt-in does not read, send or persist',
    () async {
      final supervision = CountingSupervision()
        ..value = snapshot(observations: [observation()]);
      final transport = fixtures.FakeTransport();
      final store = RecordingStore();
      final controller = await fixtures.ready(
        supervision: supervision,
        transport: transport,
        store: store,
      );
      expect(controller.includeLocalContext, false);
      expect(
        jsonDecode(controller.sendingPreview)
            .containsKey('retainedContextFacts'),
        false,
      );
      await controller.generate();
      expect(userBody(transport).containsKey('retainedContextFacts'), false);
      final readsBefore = supervision.reads;
      controller.setIncludeLocalContext(true);
      expect(controller.draft, isNull);
      expect(supervision.reads, readsBefore);
      expect(transport.calls, 1);
      expect(store.saves, 0);
      final preview = jsonDecode(
        controller.sendingPreview,
      )['retainedContextFacts'];
      await controller.generate();
      expect(userBody(transport)['retainedContextFacts'], preview);
      expect(jsonEncode(transport.sent), isNot(contains('PRIVATE_')));
      expect(jsonEncode(transport.sent), isNot(contains(forbidden)));
      expect(controller.sendingPreview, isNot(contains(fixtures.secret)));
      await controller.saveConfig();
      expect(store.value.toMap().keys.toSet(), {'fullEndpointUrl', 'model'});
      controller.setIncludeLocalContext(false);
      expect(controller.draft, isNull);
      await controller.generate();
      expect(userBody(transport).containsKey('retainedContextFacts'), false);
    },
  );

  test(
      'off ignores changed observation, feedback and service facts on refresh and response',
      () async {
    final supervision = fixtures.FakeSupervision();
    final transport = fixtures.FakeTransport()..gate = Completer<String>();
    final controller = await fixtures.ready(
      supervision: supervision,
      transport: transport,
    );
    final pending = controller.generate();
    supervision.value = snapshot(
      enabled: true,
      running: true,
      observations: [observation()],
      events: [reminder],
      feedback: [feedback('complete')],
    );
    await controller.refreshRules();
    expect(transport.token!.cancelled, false);
    transport.gate!.complete(fixtures.draftJson());
    await pending;
    final draft = controller.draft;
    expect(draft, isNotNull);
    supervision.value = snapshot();
    await controller.refreshRules();
    expect(controller.draft, same(draft));
  });

  test(
      'on invalidates when selected foreground count changes despite equal totals',
      () async {
    final supervision = fixtures.FakeSupervision()
      ..value = snapshot(observations: [observation(package: forbidden)]);
    final controller = await fixtures.ready(supervision: supervision);
    controller.setIncludeLocalContext(true);
    await controller.generate();
    expect(controller.draft, isNotNull);
    supervision.value = snapshot(observations: [observation()]);
    await controller.refreshRules();
    expect(controller.draft, isNull);
    expect(controller.error, contains('摘要已变化'));
  });

  test(
      'raw IDs, clocks, session renaming and unallowed package changes keep equal projection',
      () async {
    final supervision = fixtures.FakeSupervision()
      ..value = snapshot(
        observations: [
          observation(package: forbidden),
          observation(),
        ],
      );
    final controller = await fixtures.ready(supervision: supervision);
    controller.setIncludeLocalContext(true);
    await controller.generate();
    final draft = controller.draft;
    final before = controller.sendingPreview;
    supervision.value = snapshot(
      observations: [
        observation(id: 'NEW_ID', session: 'NEW_SESSION', at: 1),
        observation(
          id: 'OTHER_ID',
          session: 'NEW_SESSION',
          package: 'org.other.private',
          at: 0,
        ),
      ],
    );
    await controller.refreshRules();
    expect(controller.draft, same(draft));
    expect(controller.sendingPreview, before);
  });

  test(
      'on service change, feedback action change and session count change invalidate',
      () async {
    final supervision = fixtures.FakeSupervision()
      ..value = snapshot(
        observations: [observation()],
        feedback: [feedback('allow')],
      );
    final controller = await fixtures.ready(supervision: supervision);
    controller.setIncludeLocalContext(true);
    for (final next in [
      snapshot(
        running: true,
        observations: [observation()],
        feedback: [feedback('allow')],
      ),
      snapshot(
        running: true,
        observations: [observation()],
        feedback: [feedback('resume')],
      ),
      snapshot(
        running: true,
        observations: [
          observation(),
          observation(session: 'new'),
        ],
        feedback: [feedback('resume')],
      ),
    ]) {
      await controller.generate();
      expect(controller.draft, isNotNull);
      supervision.value = next;
      await controller.refreshRules();
      expect(controller.draft, isNull);
      expect(controller.error, contains('stale_draft'));
    }
  });

  test(
      'response rereads facts without periodic poll and rejects changed projection',
      () async {
    final supervision = fixtures.FakeSupervision();
    final transport = fixtures.FakeTransport()..gate = Completer<String>();
    final controller = await fixtures.ready(
      supervision: supervision,
      transport: transport,
    );
    controller.setIncludeLocalContext(true);
    final pending = controller.generate();
    final sent = jsonEncode(userBody(transport)['retainedContextFacts']);
    supervision.value = snapshot(observations: [observation(kind: 'unknown')]);
    transport.gate!.complete(fixtures.draftJson());
    await pending;
    expect(controller.draft, isNull);
    expect(controller.error, contains('stale_draft'));
    expect(jsonEncode(userBody(transport)['retainedContextFacts']), sent);
  });

  test(
      'programmatic toggle cancels busy request and does not accept late response',
      () async {
    final transport = fixtures.FakeTransport()..gate = Completer<String>();
    final controller = await fixtures.ready(transport: transport);
    controller.setIncludeLocalContext(true);
    final pending = controller.generate();
    controller.setIncludeLocalContext(false);
    controller.setIncludeLocalContext(true);
    expect(transport.token!.cancelled, true);
    await controller.generate();
    expect(transport.calls, 1);
    transport.gate!.complete(fixtures.draftJson());
    await pending;
    expect(controller.draft, isNull);
    expect(controller.busy, false);
  });

  test('toggle in busy notification prevents sending an obsolete opt-in',
      () async {
    final transport = fixtures.FakeTransport();
    final controller = await fixtures.ready(transport: transport);
    controller.setIncludeLocalContext(true);
    controller.addListener(() {
      if (controller.busy && controller.includeLocalContext) {
        controller.setIncludeLocalContext(false);
      }
    });
    await controller.generate();
    expect(transport.calls, 0);
    expect(controller.busy, false);
    expect(controller.draft, isNull);
  });

  test(
      'superseded post-response read cannot publish a draft before newer read finishes',
      () async {
    final supervision = fixtures.FakeSupervision();
    final transport = fixtures.FakeTransport()..gate = Completer<String>();
    final controller = await fixtures.ready(
      supervision: supervision,
      transport: transport,
    );
    controller.setIncludeLocalContext(true);
    final responseRead = Completer<SupervisionSnapshot>();
    final newerRead = Completer<SupervisionSnapshot>();
    final entered = Completer<void>();
    final pending = controller.generate();
    supervision.read = () {
      entered.complete();
      return responseRead.future;
    };
    transport.gate!.complete(fixtures.draftJson());
    await entered.future;
    supervision.read = () => newerRead.future;
    final refresh = controller.refreshRules();
    responseRead.complete(snapshot());
    await pending;
    expect(controller.draft, isNull);
    newerRead.complete(snapshot(observations: [observation()]));
    await refresh;
    expect(controller.draft, isNull);
  });

  test(
      'confirmation rereads context and refuses changed facts without native write',
      () async {
    final supervision = fixtures.FakeSupervision();
    final api = fixtures.FakeCommit();
    final controller = await fixtures.ready(supervision: supervision, api: api);
    controller.setIncludeLocalContext(true);
    await controller.generate();
    supervision.value = snapshot(events: [reminder]);
    await controller.confirmDraft();
    expect(controller.draft, isNull);
    expect(controller.error, contains('摘要已变化'));
    expect(api.calls, isEmpty);
  });

  test(
      'uncertain confirmation keeps exact retry payload despite changed retained facts',
      () async {
    final supervision = fixtures.FakeSupervision();
    final api = fixtures.FakeCommit()
      ..failure = PlatformException(code: 'empty_snapshot');
    final controller = await fixtures.ready(supervision: supervision, api: api);
    controller.setIncludeLocalContext(true);
    await controller.generate();
    await controller.confirmDraft();
    expect(controller.error, contains('未核实'));
    supervision.value = snapshot(events: [reminder]);
    api.failure = null;
    await controller.confirmDraft();
    expect(api.calls.length, 2);
    expect(api.calls.last, api.calls.first);
    expect(controller.notice, contains('已新增'));
  });

  test(
      'context toggle during native commit preserves uncertainty and ignores late success',
      () async {
    final api = fixtures.FakeCommit()..gate = Completer<SupervisionSnapshot>();
    final controller = await fixtures.ready(api: api);
    controller.setIncludeLocalContext(true);
    await controller.generate();
    final pending = controller.confirmDraft();
    await Future<void>.delayed(Duration.zero);
    expect(api.calls.length, 1);
    controller.setIncludeLocalContext(false);
    expect(controller.notice, contains('未核实'));
    api.gate!.complete(snapshot());
    await pending;
    expect(controller.draft, isNull);
    expect(controller.notice, contains('未核实'));
  });

  testWidgets(
    'page opt-in has accurate scope, busy disabled control and resets on close',
    (tester) async {
      final supervision = CountingSupervision()
        ..value = snapshot(observations: [observation()]);
      final transport = fixtures.FakeTransport()..gate = Completer<String>();
      final store = RecordingStore();
      final controller = AiPolicyController(
        supervisionApi: supervision,
        transport: transport,
        configStore: store,
      );
      await tester.pumpWidget(
        MaterialApp(home: AiPolicyScreen(controller: controller)),
      );
      await tester.pumpAndSettle();
      final toggle = find.byKey(const Key('ai-include-local-context'));
      await tester.scrollUntilVisible(
        toggle,
        150,
        scrollable: find.byType(Scrollable).first,
      );
      expect(tester.widget<CheckboxListTile>(toggle).value, false);
      // The default-scope sentence sits below the toggle; the ListView lazily
      // builds it only once scrolled into view.
      await tester.scrollUntilVisible(
        find.textContaining('不发送观察、提醒、反馈、聊天'),
        150,
        scrollable: find.byType(Scrollable).first,
      );
      expect(find.textContaining('不发送观察、提醒、反馈、聊天'), findsOneWidget);
      final readsBefore = supervision.reads;
      await tester.tap(toggle);
      await tester.pump();
      expect(controller.includeLocalContext, true);
      expect(supervision.reads, readsBefore);
      expect(transport.calls, 0);
      expect(store.saves, 0);
      expect(find.textContaining('不发送观察、提醒、反馈、聊天'), findsNothing);
      expect(find.textContaining('次数不代表时长或全天统计'), findsOneWidget);
      await tester.scrollUntilVisible(
        find.text('查看将发送的目标与规则'),
        100,
        scrollable: find.byType(Scrollable).first,
      );
      await tester.tap(find.text('查看将发送的目标与规则'));
      await tester.pumpAndSettle();
      expect(find.textContaining('retainedContextFacts'), findsOneWidget);
      controller.updateConfig(fixtures.config, fixtures.secret);
      controller.updateInput('学习', {allowed});
      final pending = controller.generate();
      await tester.pump();
      await tester.ensureVisible(toggle);
      expect(tester.widget<CheckboxListTile>(toggle).onChanged, isNull);
      await tester.pumpWidget(const SizedBox());
      expect(controller.includeLocalContext, false);
      expect(transport.token!.cancelled, true);
      transport.gate!.complete(fixtures.draftJson());
      await pending;
      expect(controller.draft, isNull);
      final reopened = AiPolicyController(
        supervisionApi: fixtures.FakeSupervision(),
        transport: fixtures.FakeTransport(),
        configStore: store,
      );
      await tester.pumpWidget(
        MaterialApp(home: AiPolicyScreen(controller: reopened)),
      );
      await tester.pumpAndSettle();
      expect(reopened.includeLocalContext, false);
      await tester.pumpWidget(const SizedBox());
      expect(tester.takeException(), isNull);
    },
  );
}
