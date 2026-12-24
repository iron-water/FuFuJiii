// R4-NATIVE R1: fake generation transport -> real native commitDraft through
// the MainActivity-registered fufujiii.supervision.v1 MethodChannel.
// No real network/key/provider: endpoint is example.invalid and the fake
// transport never performs HTTP. Fixture rules stay disabled and are kept.
// app.main() is intentionally not called: the harness already owns the engine
// that registers the MethodChannel; starting the widget tree leaves providers
// that throw "used after dispose" at teardown.

import 'dart:convert';

import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:integration_test/integration_test.dart';
import 'package:mindful/features/ai_policy/ai_policy_api.dart';
import 'package:mindful/features/ai_policy/ai_policy_config_store.dart';
import 'package:mindful/features/ai_policy/ai_policy_controller.dart';
import 'package:mindful/features/ai_policy/ai_policy_models.dart';
import 'package:mindful/features/ai_policy/ai_policy_transport.dart';
import 'package:mindful/features/supervision/supervision_api.dart';

/// Completes when the `configureFlutterEngine` listener in MainActivity has
/// registered the MethodChannel (i.e. the native side is ready). We do NOT call
/// `app.main()`: it starts the widget tree and background providers, which
/// register listeners that outlive a testWidgets body and throw
/// "used after dispose" at suite teardown. The channel itself only needs the
/// engine, which the test harness already owns.

const _config = AiPolicyConfig(
    fullEndpointUrl: 'https://example.invalid/v1/chat/completions',
    model: 'r4-fixture-model');
const _fixtureKey = 'r4-fixture-session-string';

class _MemoryConfigStore implements AiPolicyConfigStore {
  AiPolicyConfig value = _config;
  @override
  Future<AiPolicyConfig> load() async => value;
  @override
  Future<void> save(AiPolicyConfig config) async => value = config;
}

class _FakeTransport implements AiPolicyTransport {
  _FakeTransport(this.rules);
  final List<Map<String, Object>> rules;
  int calls = 0;
  @override
  Future<String> generate(
      {required AiPolicyConfig config,
      required String apiKey,
      required Map<String, Object> body,
      required AiPolicyCancellation cancellation}) async {
    calls++;
    return jsonEncode({
      'schemaVersion': 1,
      'summary': 'R4 fixture draft',
      'rules': rules,
    });
  }
}

Map<String, Object> _ruleMap(
        {required String kind,
        required String package,
        required int start,
        required int end}) =>
    {
      'title': 'R4Fixture',
      'kind': kind,
      'packageName': package,
      'startsAtMs': start,
      'endsAtMs': end,
      'cooldownMinutes': 10,
    };

Future<void> _waitIdle() => Future.delayed(const Duration(milliseconds: 300));

void main() {
  IntegrationTestWidgetsFlutterBinding.ensureInitialized();

  final api = SupervisionApi();
  final commitApi = AiPolicyApi();

  Future<AiPolicyController> makeController(
      List<Map<String, Object>> draftRules) async {
    final controller = AiPolicyController(
        supervisionApi: api,
        api: commitApi,
        transport: _FakeTransport(draftRules),
        configStore: _MemoryConfigStore());
    await controller.initialize();
    controller.updateConfig(_config, _fixtureKey);
    controller.updateInput('R4 fixture goal', <String>{'com.android.settings'});
    return controller;
  }

  testWidgets('preview and cancel never write rules', (tester) async {
    await _waitIdle();

    final before = await api.getSnapshot();
    final draftRule = _ruleMap(
        kind: 'task', package: '', start: 1792015000000, end: 1792018600000);
    final controller = await makeController([draftRule]);

    await controller.generate();
    expect(controller.error, isNull);
    expect(controller.draft, isNotNull);
    expect(controller.draft!.rules.single.enabled, isFalse);
    final draftId = controller.draft!.rules.single.id;

    final mid = await api.getSnapshot();
    expect(mid.rules.length, before.rules.length,
        reason: 'preview must not write');

    controller.cancelDraft();
    final after = await api.getSnapshot();
    expect(after.rules.length, before.rules.length,
        reason: 'cancel must not write');
    expect(after.rules.any((r) => r.id == draftId), isFalse);
    controller.dispose();
  });

  testWidgets('controller.confirmDraft writes disabled fixture via native',
      (tester) async {
    await _waitIdle();

    final before = await api.getSnapshot();
    expect(before.enabled, isFalse);
    expect(before.rules.length, lessThanOrEqualTo(48));

    final r1 = _ruleMap(
        kind: 'task', package: '', start: 1792020000000, end: 1792023600000);
    final r2 = _ruleMap(
        kind: 'avoidApp',
        package: 'com.android.settings',
        start: 1792020000000,
        end: 1792023600000);
    final controller = await makeController([r1, r2]);

    await controller.generate();
    expect(controller.error, isNull);
    final draftIds = controller.draft!.rules.map((r) => r.id).toList();

    // Real UI-level confirm path: controller.refresh->commitDraft.
    await controller.confirmDraft();
    expect(controller.error, isNull);
    expect(controller.draft, isNull);
    expect(controller.notice, contains('2'));

    final committed = await api.getSnapshot();
    expect(committed.rules.length, before.rules.length + 2);
    for (var i = 0; i < before.rules.length; i++) {
      expect(committed.rules[i].toMap(), before.rules[i].toMap(),
          reason: 'existing rule $i must keep full fields and order');
    }
    final added = committed.rules.skip(before.rules.length).toList();
    expect(added.map((r) => r.id), containsAll(draftIds));
    expect(added.every((r) => !r.enabled), isTrue,
        reason: 'fixtures must stay disabled');
    expect(committed.enabled, isFalse);
    expect(committed.ruleStates.length, before.ruleStates.length + 2);
    expect(committed.feedback.length, before.feedback.length);
    controller.dispose();
  });

  testWidgets('direct native retry is idempotent and stale CAS rejects',
      (tester) async {
    await _waitIdle();

    final before = await api.getSnapshot();
    final r = _ruleMap(
        kind: 'task', package: '', start: 1792040000000, end: 1792043600000);
    final draft = AiPolicyDraft.parse(
        jsonEncode({'schemaVersion': 1, 'summary': 'x', 'rules': [r]}),
        <String>{});
    final operationId = createFeedbackOperationId();

    final committed = await commitApi.commitDraft(
        operationId: operationId,
        baseRules: before.rules,
        rules: draft.rules);
    expect(committed.rules.length, before.rules.length + 1);
    final added = committed.rules.skip(before.rules.length).toList();
    expect(added.single.enabled, isFalse);
    final fixtureId = added.single.id;

    // Same id + identical complete args: no duplicate.
    final retried = await commitApi.commitDraft(
        operationId: operationId,
        baseRules: before.rules,
        rules: draft.rules);
    expect(retried.rules.length, before.rules.length + 1);
    expect(retried.rules.where((x) => x.id == fixtureId).length, 1);

    // Same id, different args -> operation_conflict.
    final other = AiPolicyDraft.parse(
        jsonEncode({
          'schemaVersion': 1,
          'summary': 'x',
          'rules': [
            _ruleMap(
                kind: 'task',
                package: '',
                start: 1792050000000,
                end: 1792053600000)
          ]
        }),
        <String>{});
    expect(
        () => commitApi.commitDraft(
            operationId: operationId,
            baseRules: before.rules,
            rules: other.rules),
        throwsA(isA<PlatformException>()
            .having((e) => e.code, 'code', 'operation_conflict')));

    // Mutated baseline -> stale_draft.
    final staleBase = List<SupervisionRule>.of(before.rules)
      ..add(SupervisionRule(
          id: createFeedbackOperationId(),
          title: 'phantom',
          kind: 'task',
          packageName: '',
          startsAtMs: 0,
          endsAtMs: 1,
          enabled: false,
          cooldownMinutes: 10));
    expect(
        () => commitApi.commitDraft(
            operationId: createFeedbackOperationId(),
            baseRules: staleBase,
            rules: other.rules),
        throwsA(isA<PlatformException>()
            .having((e) => e.code, 'code', 'stale_draft')));
  });
}
