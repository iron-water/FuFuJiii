import 'dart:async';
import 'dart:convert';

import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/ai_policy/ai_policy_models.dart';
import 'package:mindful/features/ai_review/ai_review_controller.dart';
import 'package:mindful/features/supervision/supervision_api.dart';

import 'ai_review_fakes.dart';

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();

  test(
      'no automatic request; successful pre/post reads and exact preview with opt-in',
      () async {
    final supervision = ReviewSupervision()
      ..value = reviewSnapshot(observations: [reviewObservation()]);
    final transport = ReviewTransport();
    final store = ReviewStore();
    var tick = 100;
    final controller = await readyReview(
        supervision: supervision,
        transport: transport,
        store: store,
        clock: () => DateTime.fromMillisecondsSinceEpoch(tick++, isUtc: true));
    addTearDown(controller.dispose);
    expect(transport.requests, isEmpty);
    expect(supervision.reads, 1);
    expect(controller.includeLocalContext, false);
    expect(
        requestUser(
                jsonDecode(controller.sendingPreview).cast<String, Object>())
            .containsKey('retainedContextFacts'),
        false);
    controller.setIncludeLocalContext(true);
    expect(supervision.reads, 1);
    expect(store.saves, 0);
    await controller.analyze();
    expect(supervision.reads, 3);
    expect(controller.result, isNotNull);
    expect(jsonDecode(controller.sendingPreview), transport.requests.single);
    expect(
        requestUser(transport.requests.single)['retainedContextFacts']
            ['retainedObservationCount'],
        1);
    expect(controller.sendingPreview, isNot(contains(sessionKey)));
    expect(supervision.writes, 0);
    await controller.saveConfig();
    expect(store.saves, 1);
    expect(store.value.toMap().keys.toSet(), {'fullEndpointUrl', 'model'});
    controller.setIncludeLocalContext(false);
    expect(controller.result, isNull);
    await controller.analyze();
    expect(
        requestUser(transport.requests.last)
            .containsKey('retainedContextFacts'),
        false);
  });

  test('missing config/key or invalid input never reaches transport', () async {
    final supervision = ReviewSupervision();
    final transport = ReviewTransport();
    final controller =
        await readyReview(supervision: supervision, transport: transport);
    addTearDown(controller.dispose);
    final initialReads = supervision.reads;
    controller.updateConfig(const AiPolicyConfig(), sessionKey);
    await controller.analyze();
    expect(controller.error, contains('HTTPS'));
    controller.updateConfig(reviewConfig, '');
    await controller.analyze();
    expect(controller.error, contains('密钥'));
    controller.updateConfig(reviewConfig, sessionKey);
    controller.updateInput('goal', {'invalid'});
    await controller.analyze();
    expect(controller.error, contains('合法应用包名'));
    controller.updateInput('g' * 4001, {});
    await controller.analyze();
    expect(transport.requests, isEmpty);
    expect(supervision.reads, initialReads);
  });

  test(
      'preflight read failure prevents request and post-response read failure hides result',
      () async {
    final supervision = ReviewSupervision();
    final transport = ReviewTransport();
    final controller =
        await readyReview(supervision: supervision, transport: transport);
    addTearDown(controller.dispose);
    supervision.fail = true;
    await controller.analyze();
    expect(transport.requests, isEmpty);
    expect(controller.snapshot, isNull);
    expect(controller.error, contains('无法读取当前安排'));
    supervision.fail = false;
    final response = Completer<String>();
    transport.gates.add(response);
    final pending = controller.analyze();
    await Future<void>.delayed(Duration.zero);
    expect(transport.requests.length, 1);
    supervision.fail = true;
    response.complete(reviewJson());
    await pending;
    expect(controller.result, isNull);
    expect(controller.error, isNot(contains(sessionKey)));
    expect(controller.busy, false);
  });

  test(
      'off keeps results for observation and service changes; hidden rule change still invalidates',
      () async {
    final supervision = ReviewSupervision();
    final controller = await readyReview(supervision: supervision);
    addTearDown(controller.dispose);
    await controller.analyze();
    final result = controller.result;
    supervision.value = reviewSnapshot(
        enabled: true, running: true, observations: [reviewObservation()]);
    await controller.refreshSnapshot();
    expect(controller.result, same(result));
    supervision.value = reviewSnapshot(
        rules: [reviewRule(kind: 'avoidApp', package: hiddenPackage)]);
    await controller.refreshSnapshot();
    expect(controller.result, isNull);
    expect(controller.error, contains('过时'));
  });

  test(
      'on compares projected facts, ignoring raw IDs/time/unallowed substitutions',
      () async {
    final supervision = ReviewSupervision()
      ..value = reviewSnapshot(observations: [
        reviewObservation(),
        reviewObservation(package: hiddenPackage)
      ]);
    final controller = await readyReview(supervision: supervision);
    addTearDown(controller.dispose);
    controller.setIncludeLocalContext(true);
    await controller.analyze();
    final result = controller.result;
    supervision.value = reviewSnapshot(observations: [
      reviewObservation(id: 'other-id', session: 'renamed', at: 1),
      reviewObservation(package: 'org.other.hidden', session: 'renamed', at: 0),
    ]);
    await controller.refreshSnapshot();
    expect(controller.result, same(result));
    supervision.value = reviewSnapshot(
        observations: [reviewObservation(), reviewObservation()]);
    await controller.refreshSnapshot();
    expect(controller.result, isNull);
    expect(controller.error, contains('过时'));
  });

  test(
      'post-response changes reject result without any poll and raw source mutation cannot rewrite baseline',
      () async {
    final rules = <SupervisionRule>[];
    final supervision = ReviewSupervision()
      ..value = reviewSnapshot(rules: rules);
    final transport = ReviewTransport();
    final response = Completer<String>();
    transport.gates.add(response);
    final controller =
        await readyReview(supervision: supervision, transport: transport);
    addTearDown(controller.dispose);
    final pending = controller.analyze();
    await Future<void>.delayed(Duration.zero);
    expect(transport.requests.length, 1);
    rules.add(reviewRule());
    response.complete(reviewJson());
    await pending;
    expect(controller.result, isNull);
    expect(controller.error, contains('过时'));
    expect(requestUser(transport.requests.single)['baseRules'], isEmpty);
  });

  test(
      'changed opted-in facts in flight invalidate but off count changes do not',
      () async {
    for (final include in [false, true]) {
      final supervision = ReviewSupervision();
      final transport = ReviewTransport();
      final response = Completer<String>();
      transport.gates.add(response);
      final controller =
          await readyReview(supervision: supervision, transport: transport);
      addTearDown(controller.dispose);
      controller.setIncludeLocalContext(include);
      final pending = controller.analyze();
      await Future<void>.delayed(Duration.zero);
      supervision.value =
          reviewSnapshot(observations: [reviewObservation(kind: 'unknown')]);
      response.complete(reviewJson());
      await pending;
      expect(controller.result == null, include);
    }
  });

  test(
      'input/config/scope changes cancel old work, which cannot clear new busy or publish stale errors',
      () async {
    final transport = ReviewTransport();
    final oldResponse = Completer<String>();
    final newResponse = Completer<String>();
    transport.gates.addAll([oldResponse, newResponse]);
    final controller = await readyReview(transport: transport);
    addTearDown(controller.dispose);
    final old = controller.analyze();
    await Future<void>.delayed(Duration.zero);
    controller.updateInput('新安排', {allowedPackage});
    expect(transport.cancellations.first.cancelled, true);
    final newer = controller.analyze();
    await Future<void>.delayed(Duration.zero);
    oldResponse.completeError(StateError(sessionKey));
    await old;
    expect(controller.busy, true);
    expect(controller.error, isNull);
    newResponse.complete(reviewJson());
    await newer;
    expect(controller.result, isNotNull);
    controller.updateConfig(reviewConfig, 'changed-key');
    expect(controller.result, isNull);
    await controller.analyze();
    controller.setIncludeLocalContext(true);
    expect(controller.result, isNull);
  });

  test(
      'double analyze is ignored; cancel permits a new request and late output stays discarded',
      () async {
    final transport = ReviewTransport();
    final response = Completer<String>();
    transport.gates.add(response);
    final controller = await readyReview(transport: transport);
    addTearDown(controller.dispose);
    final pending = controller.analyze();
    await controller.analyze();
    await Future<void>.delayed(Duration.zero);
    expect(transport.requests.length, 1);
    controller.cancel();
    expect(transport.cancellations.single.cancelled, true);
    await controller.analyze();
    final result = controller.result;
    response.complete(reviewJson(empty: true));
    await pending;
    expect(controller.result, same(result));
    expect(controller.busy, false);
  });

  test(
      'latest snapshot read wins and an older read cannot invalidate a fresh result',
      () async {
    final supervision = ReviewSupervision();
    final controller = await readyReview(supervision: supervision);
    addTearDown(controller.dispose);
    await controller.analyze();
    final result = controller.result;
    final older = Completer<SupervisionSnapshot>();
    final newer = Completer<SupervisionSnapshot>();
    supervision.read = () => older.future;
    final first = controller.refreshSnapshot();
    supervision.read = () => newer.future;
    final second = controller.refreshSnapshot();
    newer.complete(reviewSnapshot());
    await second;
    older.complete(reviewSnapshot(rules: [reviewRule()]));
    await first;
    expect(controller.snapshot!.rules, isEmpty);
    expect(controller.result, same(result));
  });

  test('superseded preflight read cannot dispatch a request', () async {
    final supervision = ReviewSupervision();
    final transport = ReviewTransport();
    final controller =
        await readyReview(supervision: supervision, transport: transport);
    addTearDown(controller.dispose);
    final before = Completer<SupervisionSnapshot>();
    final newer = Completer<SupervisionSnapshot>();
    supervision.read = () => before.future;
    final pending = controller.analyze();
    supervision.read = () => newer.future;
    final refresh = controller.refreshSnapshot();
    before.complete(reviewSnapshot());
    await pending;
    expect(transport.requests, isEmpty);
    expect(controller.result, isNull);
    newer.complete(reviewSnapshot());
    await refresh;
  });

  test('superseded post-response read cannot publish an adoptable result',
      () async {
    final supervision = ReviewSupervision();
    final transport = ReviewTransport();
    final response = Completer<String>();
    transport.gates.add(response);
    final controller =
        await readyReview(supervision: supervision, transport: transport);
    addTearDown(controller.dispose);
    final pending = controller.analyze();
    await Future<void>.delayed(Duration.zero);
    final after = Completer<SupervisionSnapshot>();
    final newer = Completer<SupervisionSnapshot>();
    final entered = Completer<void>();
    supervision.read = () {
      entered.complete();
      return after.future;
    };
    response.complete(reviewJson());
    await entered.future;
    supervision.read = () => newer.future;
    final refresh = controller.refreshSnapshot();
    after.complete(reviewSnapshot());
    await pending;
    expect(controller.result, isNull);
    newer.complete(reviewSnapshot());
    await refresh;
  });

  test('disposal during read/request prevents late writes and notifications',
      () async {
    for (final waitingForRead in [false, true]) {
      final supervision = ReviewSupervision();
      final transport = ReviewTransport();
      final response = Completer<String>();
      final read = Completer<SupervisionSnapshot>();
      transport.gates.add(response);
      final controller =
          await readyReview(supervision: supervision, transport: transport);
      controller.setIncludeLocalContext(true);
      if (waitingForRead) supervision.read = () => read.future;
      final pending = controller.analyze();
      await Future<void>.delayed(Duration.zero);
      var notifications = 0;
      controller.addListener(() => notifications++);
      controller.dispose();
      expect(controller.includeLocalContext, false);
      if (waitingForRead) {
        read.complete(reviewSnapshot());
      } else {
        expect(transport.cancellations.single.cancelled, true);
        response.complete(reviewJson());
      }
      await pending;
      expect(controller.result, isNull);
      expect(notifications, 0);
      expect(supervision.writes, 0);
    }
  });

  test(
      'late configuration load cannot overwrite edits; key never enters saved config or errors',
      () async {
    final store = ReviewStore()..loadGate = Completer<AiPolicyConfig>();
    final transport = ReviewTransport();
    final controller = AiReviewController(
        configStore: store,
        supervisionApi: ReviewSupervision(),
        transport: transport);
    addTearDown(controller.dispose);
    final initializing = controller.initialize();
    const edited = AiPolicyConfig(
        fullEndpointUrl: 'https://edited.invalid/api', model: 'edited');
    controller.updateConfig(edited, sessionKey);
    store.loadGate!.complete(reviewConfig);
    await initializing;
    expect(controller.config, same(edited));
    store.failure = StateError(sessionKey);
    await controller.saveConfig();
    expect(controller.error, isNot(contains(sessionKey)));
    transport.failure = const AiPolicyException('http_error', sessionKey);
    controller.updateInput('goal', {});
    await controller.analyze();
    expect(controller.error, isNot(contains(sessionKey)));
    expect(transport.requests.length, 1);
    expect(jsonEncode(store.value.toMap()), isNot(contains(sessionKey)));
  });

  test(
      'adoption rereads current facts, callback is one-shot and receives no secret',
      () async {
    final supervision = ReviewSupervision();
    final controller = await readyReview(supervision: supervision);
    addTearDown(controller.dispose);
    await controller.analyze();
    final callbackDone = Completer<void>();
    var calls = 0;
    String? goal;
    Set<String>? packages;
    Future<void> callback(String nextGoal, Set<String> allowed) async {
      calls++;
      goal = nextGoal;
      packages = allowed;
      await callbackDone.future;
    }

    final use = controller.useSuggestion(0, callback);
    expect(await controller.useSuggestion(0, callback), false);
    await Future<void>.delayed(Duration.zero);
    expect(calls, 1);
    expect(goal, '明天安排20分钟学习');
    expect(packages, {allowedPackage});
    expect(() => packages!.add('org.other'), throwsUnsupportedError);
    callbackDone.complete();
    expect(await use, true);
    expect(await controller.useSuggestion(0, callback), false);
    expect(supervision.writes, 0);
    await controller.analyze();
    supervision.value = reviewSnapshot(rules: [reviewRule()]);
    expect(await controller.useSuggestion(0, callback), false);
    expect(calls, 1);
    expect(controller.result, isNull);
  });

  test(
      'missing or failed callback never reports success; empty suggestions cannot be adopted',
      () async {
    final transport = ReviewTransport();
    final controller = await readyReview(transport: transport);
    addTearDown(controller.dispose);
    await controller.analyze();
    expect(await controller.useSuggestion(0, null), false);
    expect(controller.notice, contains('尚未接入'));
    expect(
        await controller.useSuggestion(
            0, (_, __) => throw StateError(sessionKey)),
        false);
    expect(controller.error, isNot(contains(sessionKey)));
    expect(controller.suggestionUsed, false);
    transport.response = reviewJson(empty: true);
    await controller.analyze();
    expect(controller.result!.suggestions, isEmpty);
    expect(await controller.useSuggestion(0, (_, __) => fail('must not call')),
        false);
  });
}
