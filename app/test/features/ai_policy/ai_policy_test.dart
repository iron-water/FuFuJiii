import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/ai_policy/ai_policy_api.dart';
import 'package:mindful/features/ai_policy/ai_policy_config_store.dart';
import 'package:mindful/features/ai_policy/ai_policy_controller.dart';
import 'package:mindful/features/ai_policy/ai_policy_models.dart';
import 'package:mindful/features/ai_policy/ai_policy_screen.dart';
import 'package:mindful/features/ai_policy/ai_policy_transport.dart';
import 'package:mindful/features/supervision/supervision_api.dart';

const config = AiPolicyConfig(
    fullEndpointUrl: 'https://example.invalid/v1/chat/completions',
    model: 'test-model');
const secret = 'test-session-secret';
Map<String, Object> rawRule({String kind = 'task', String package = ''}) => {
      'title': '学习',
      'kind': kind,
      'packageName': package,
      'startsAtMs': 1000,
      'endsAtMs': 2000,
      'cooldownMinutes': 10,
    };
String draftJson([List<Map<String, Object>>? rules]) => jsonEncode({
      'schemaVersion': 1,
      'summary': '仅单次时段',
      'rules': rules ?? [rawRule()],
    });
SupervisionSnapshot snapshot([List<SupervisionRule> rules = const []]) =>
    SupervisionSnapshot(
      schemaVersion: 1,
      enabled: false,
      rules: rules,
      events: const [],
      usageAccess: false,
      notificationsAllowed: false,
      serviceRunning: false,
      lastObservedPackage: null,
      lastObservedAtMs: null,
    );

class MemoryStore implements AiPolicyConfigStore {
  AiPolicyConfig value = config;
  bool fail = false;
  @override
  Future<AiPolicyConfig> load() async => value;
  @override
  Future<void> save(AiPolicyConfig config) async {
    if (fail) throw StateError(secret);
    value = config;
  }
}

class FakeSupervision extends SupervisionApi {
  SupervisionSnapshot value = snapshot();
  bool fail = false;
  Future<SupervisionSnapshot> Function()? read;
  @override
  Future<SupervisionSnapshot> getSnapshot() async {
    if (fail) throw StateError(secret);
    return read == null ? value : await read!();
  }

  @override
  Future<SupervisionSnapshot> saveRules(List<SupervisionRule> rules) =>
      throw StateError('saveRules must never be called');
}

class FakeTransport implements AiPolicyTransport {
  int calls = 0;
  Map<String, Object>? sent;
  Completer<String>? gate;
  AiPolicyCancellation? token;
  @override
  Future<String> generate(
      {required AiPolicyConfig config,
      required String apiKey,
      required Map<String, Object> body,
      required AiPolicyCancellation cancellation}) async {
    calls++;
    sent = body;
    token = cancellation;
    return gate == null ? draftJson() : await gate!.future;
  }
}

class FakeCommit extends AiPolicyApi {
  final calls = <Map<String, Object>>[];
  Object? failure;
  Completer<SupervisionSnapshot>? gate;
  @override
  Future<SupervisionSnapshot> commitDraft(
      {required String operationId,
      required List<SupervisionRule> baseRules,
      required List<SupervisionRule> rules}) async {
    calls.add({
      'operationId': operationId,
      'baseRules': canonicalRules(baseRules),
      'rules': canonicalRules(rules)
    });
    if (failure != null) throw failure!;
    return gate == null
        ? snapshot([...baseRules, ...rules])
        : await gate!.future;
  }
}

Future<AiPolicyController> ready(
    {FakeSupervision? supervision,
    FakeTransport? transport,
    FakeCommit? api,
    MemoryStore? store}) async {
  final controller = AiPolicyController(
      supervisionApi: supervision ?? FakeSupervision(),
      api: api ?? FakeCommit(),
      transport: transport ?? FakeTransport(),
      configStore: store ?? MemoryStore(),
      clock: () => DateTime.fromMillisecondsSinceEpoch(12345, isUtc: true));
  await controller.initialize();
  controller.updateConfig(config, secret);
  controller.updateInput('我要学习', {'org.example.app'});
  addTearDown(controller.dispose);
  return controller;
}

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();
  group('strict schema', () {
    test('valid rules create unique disabled UUIDs and normalize title', () {
      final result = AiPolicyDraft.parse(
          draftJson([
            {...rawRule(), 'title': ' 学习 '},
            rawRule(kind: 'avoidApp', package: 'org.example.app'),
          ]),
          {'org.example.app'});
      expect(result.rules.every((rule) => !rule.enabled), isTrue);
      expect(result.rules.first.title, '学习');
      expect(result.rules.map((rule) => rule.id).toSet().length, 2);
      expect(result.rules.first.id, matches(RegExp(r'^[a-f0-9-]{36}$')));
    });
    test('rejects envelopes, schema types, counts and unknown root fields', () {
      final bad = [
        '```json\n${draftJson()}\n```',
        '[]',
        jsonEncode({
          'schemaVersion': 1.0,
          'summary': '',
          'rules': [rawRule()]
        }),
        jsonEncode({
          'schemaVersion': 2,
          'summary': '',
          'rules': [rawRule()]
        }),
        jsonEncode({
          'schemaVersion': 1,
          'summary': 's' * 501,
          'rules': [rawRule()]
        }),
        jsonEncode({
          'schemaVersion': 1,
          'summary': '',
          'rules': [rawRule()],
          'other': true
        }),
        draftJson([]),
        draftJson(List.generate(11, (i) => {...rawRule(), 'title': '$i'})),
      ];
      for (final input in bad) {
        expect(() => AiPolicyDraft.parse(input, {}),
            throwsA(isA<AiPolicyException>()));
      }
    });
    test(
        'rejects invalid fields, types, times, unknown packages and duplicates',
        () {
      final mutations = <Map<String, Object>>[
        {'title': ''},
        {'title': 'x' * 121},
        {'kind': 'repeat'},
        {'packageName': 'guess'},
        {'startsAtMs': -1},
        {'startsAtMs': 1.5},
        {'endsAtMs': 1000},
        {'cooldownMinutes': 0},
        {'cooldownMinutes': 1441},
        {'cooldownMinutes': true},
        {'enabled': false},
        {'kind': 'avoidApp', 'packageName': 'not.allowed'},
        {'kind': 'avoidApp', 'packageName': ''},
      ];
      for (final mutation in mutations) {
        expect(
            () => AiPolicyDraft.parse(
                draftJson([
                  {...rawRule(), ...mutation}
                ]),
                {}),
            throwsA(isA<AiPolicyException>()));
      }
      expect(
          () => AiPolicyDraft.parse(
              draftJson([
                rawRule(),
                {...rawRule(), 'title': ' 学习 '}
              ]),
              {}),
          throwsA(isA<AiPolicyException>()));
      final missing = rawRule()..remove('endsAtMs');
      expect(() => AiPolicyDraft.parse(draftJson([missing]), {}),
          throwsA(isA<AiPolicyException>()));
    });
    test('endpoint requires https, host, model and no userinfo or fragment',
        () {
      for (final endpoint in [
        'http://example.invalid',
        'https:///path',
        'https://user:pass@example.invalid',
        'https://example.invalid/#fragment'
      ]) {
        expect(
            () => AiPolicyConfig(fullEndpointUrl: endpoint, model: 'model')
                .validatedEndpoint(),
            throwsA(isA<AiPolicyException>()));
      }
      expect(config.validatedEndpoint().path, '/v1/chat/completions');
    });
  });

  group('session and CAS', () {
    test('request sends only explicit inputs, time and rule fields', () async {
      final transport = FakeTransport();
      final controller = await ready(transport: transport);
      await controller.generate();
      final body = transport.sent!;
      expect(body['stream'], false);
      expect(body['response_format'], {'type': 'json_object'});
      final messages = body['messages'] as List;
      final user = jsonDecode(messages[1]['content']);
      expect(user.keys.toSet(), {
        'goal',
        'nowEpochMs',
        'timezoneOffsetMinutes',
        'allowedPackageNames',
        'baseRules'
      });
      expect(user['nowEpochMs'], 12345);
      expect(jsonEncode(body), isNot(contains(secret)));
      expect(controller.draft, isNotNull);
    });
    test('input/config/new request invalidate drafts; busy rejects concurrency',
        () async {
      final transport = FakeTransport()..gate = Completer<String>();
      final controller = await ready(transport: transport);
      final generating = controller.generate();
      await controller.generate();
      expect(transport.calls, 1);
      controller.updateInput('新目标', {});
      expect(transport.token!.cancelled, isTrue);
      transport.gate!.complete(draftJson());
      await generating;
      expect(controller.draft, isNull);
      transport.gate = null;
      await controller.generate();
      expect(controller.draft, isNotNull);
      controller.updateConfig(config, 'new-key');
      expect(controller.draft, isNull);
    });
    test('rules changed in flight discard result; latest read wins', () async {
      final supervision = FakeSupervision();
      final transport = FakeTransport()..gate = Completer<String>();
      final controller =
          await ready(supervision: supervision, transport: transport);
      final generating = controller.generate();
      supervision.value = snapshot(AiPolicyDraft.parse(draftJson(), {}).rules);
      transport.gate!.complete(draftJson());
      await generating;
      expect(controller.draft, isNull);
      expect(controller.error, contains('stale_draft'));
      final old = Completer<SupervisionSnapshot>();
      supervision.read = () => old.future;
      final reading = controller.refreshRules();
      supervision.read = () async => snapshot();
      await controller.refreshRules();
      old.complete(supervision.value);
      await reading;
      expect(controller.snapshot!.rules, isEmpty);
    });
    test(
        'confirmation rereads ordered full baseline and refuses stale without write',
        () async {
      final supervision = FakeSupervision();
      final api = FakeCommit();
      final controller = await ready(supervision: supervision, api: api);
      await controller.generate();
      supervision.value = snapshot(AiPolicyDraft.parse(draftJson(), {}).rules);
      await controller.confirmDraft();
      expect(controller.error, contains('stale_draft'));
      expect(controller.draft, isNull);
      expect(api.calls, isEmpty);
      final two = AiPolicyDraft.parse(
          draftJson([
            rawRule(),
            {...rawRule(), 'title': 'second'}
          ]),
          {}).rules;
      expect(sameRules(two, two.reversed.toList()), isFalse);
    });
    test(
        'uncertain commit retries same operation and payload; clears only on success',
        () async {
      final api = FakeCommit()
        ..failure = PlatformException(code: 'storage_error', message: secret);
      final controller = await ready(api: api);
      await controller.generate();
      await controller.confirmDraft();
      expect(controller.draft, isNotNull);
      expect(controller.error, isNot(contains(secret)));
      api.failure = null;
      await controller.confirmDraft();
      expect(api.calls[1], api.calls[0]);
      expect(controller.draft, isNull);
      expect(controller.notice, contains('已新增 1 条停用规则'));
      expect(controller.snapshot!.rules.single.enabled, isFalse);
    });
    test('missing native method does not fallback; cancel never writes',
        () async {
      final api = FakeCommit()..failure = MissingPluginException(secret);
      final controller = await ready(api: api);
      await controller.generate();
      await controller.confirmDraft();
      expect(controller.error, contains('当前版本不支持原子确认'));
      expect(controller.error, isNot(contains(secret)));
      controller.cancelDraft();
      expect(controller.draft, isNull);
      expect(api.calls.length, 1);
    });
    test('rule read failure and config storage failure remain visible',
        () async {
      final supervision = FakeSupervision();
      final store = MemoryStore();
      final controller = await ready(supervision: supervision, store: store);
      await controller.generate();
      supervision.fail = true;
      await controller.refreshRules();
      expect(controller.draft, isNull);
      expect(controller.snapshot, isNull);
      expect(controller.error, isNot(contains(secret)));
      store.fail = true;
      await controller.saveConfig();
      expect(controller.error, isNotNull);
      expect(controller.notice, isNull);
    });
    test('configuration change during request drops old response', () async {
      final transport = FakeTransport()..gate = Completer<String>();
      final controller = await ready(transport: transport);
      final pending = controller.generate();
      controller.updateConfig(
          const AiPolicyConfig(
              fullEndpointUrl: 'https://example.invalid/new', model: 'changed'),
          'changed-key');
      transport.gate!.complete(draftJson());
      await pending;
      expect(controller.draft, isNull);
      expect(transport.token!.cancelled, isTrue);
    });

    test(
        'confirm busy prevents duplicate commit and ignores concurrent refresh',
        () async {
      final api = FakeCommit()..gate = Completer<SupervisionSnapshot>();
      final supervision = FakeSupervision();
      final controller = await ready(api: api, supervision: supervision);
      await controller.generate();
      final rules = controller.draft!.rules;
      final pending = controller.confirmDraft();
      await Future<void>.delayed(Duration.zero);
      expect(api.calls.length, 1);
      await controller.confirmDraft();
      supervision.value = snapshot(rules);
      await controller.refreshRules();
      api.gate!.complete(snapshot(rules));
      await pending;
      expect(api.calls.length, 1);
      expect(controller.notice, contains('已新增'));
    });

    test(
        'cancel uncertain commit states uncertainty instead of asserting no write',
        () async {
      final api = FakeCommit()
        ..failure = PlatformException(code: 'empty_snapshot');
      final controller = await ready(api: api);
      await controller.generate();
      await controller.confirmDraft();
      expect(controller.notice, isNull);
      controller.cancelDraft();
      expect(controller.notice, contains('未核实'));
    });

    test('close cancels request and late result cannot notify or restore draft',
        () async {
      final transport = FakeTransport()..gate = Completer<String>();
      final controller = AiPolicyController(
          supervisionApi: FakeSupervision(),
          transport: transport,
          configStore: MemoryStore());
      await controller.initialize();
      controller.updateConfig(config, secret);
      controller.updateInput('学习', {});
      final pending = controller.generate();
      var notifications = 0;
      controller.addListener(() => notifications++);
      controller.dispose();
      expect(transport.token!.cancelled, isTrue);
      transport.gate!.complete(draftJson());
      await pending;
      expect(controller.draft, isNull);
      expect(notifications, 0);
    });

    test('native bridge uses commitDraft only, with disabled UUID rules',
        () async {
      const channel = MethodChannel('u4.test');
      final methods = <MethodCall>[];
      TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger
          .setMockMethodCallHandler(channel, (call) async {
        methods.add(call);
        throw PlatformException(code: 'stale_draft', message: secret);
      });
      addTearDown(() => TestDefaultBinaryMessengerBinding
          .instance.defaultBinaryMessenger
          .setMockMethodCallHandler(channel, null));
      final rules = AiPolicyDraft.parse(draftJson(), {}).rules;
      await expectLater(
          AiPolicyApi(channel: channel).commitDraft(
              operationId: createFeedbackOperationId(),
              baseRules: [],
              rules: rules),
          throwsA(isA<PlatformException>()));
      expect(methods.single.method, 'commitDraft');
      expect(methods.single.arguments['rules'][0]['enabled'], false);
      expect(methods.single.arguments['baseRules'], isEmpty);
    });
  });

  test(
      'configuration file contains endpoint/model only and reports storage failures',
      () async {
    final directory = await Directory.systemTemp.createTemp('fufujiii-u4-');
    addTearDown(() => directory.delete(recursive: true));
    final file = File('${directory.path}/config.json');
    final store = FileAiPolicyConfigStore(file: () async => file);
    await store.save(config);
    await store.save(const AiPolicyConfig(
        fullEndpointUrl: 'https://example.invalid/other', model: 'other'));
    final saved = jsonDecode(await file.readAsString()) as Map;
    expect(saved.keys.toSet(), {'fullEndpointUrl', 'model'});
    expect(await file.readAsString(), isNot(contains(secret)));
    expect((await store.load()).model, 'other');
    await file.writeAsString('{"apiKey":"$secret"}');
    await expectLater(store.load(), throwsA(isA<AiPolicyException>()));
    final failing =
        FileAiPolicyConfigStore(file: () async => throw StateError(secret));
    await expectLater(
        failing.save(config),
        throwsA(isA<AiPolicyException>().having(
            (e) => e.toString(), 'safe error', isNot(contains(secret)))));
  });

  testWidgets('suggestion prefill stays local until explicit generation',
      (tester) async {
    final api = FakeCommit();
    final transport = FakeTransport();
    final allowed = <String>{'org.example.z', 'org.example.a'};
    final controller = AiPolicyController(
        supervisionApi: FakeSupervision(),
        api: api,
        transport: transport,
        configStore: MemoryStore());
    await tester.pumpWidget(MaterialApp(
        home: AiPolicyScreen(
            controller: controller,
            initialGoal: '先完成阅读，再短暂休息',
            initialAllowedPackages: allowed)));
    await tester.pumpAndSettle();
    allowed.add('org.example.later');
    final preview = jsonDecode(controller.sendingPreview) as Map;
    expect(preview['goal'], '先完成阅读，再短暂休息');
    expect(preview['allowedPackageNames'], ['org.example.a', 'org.example.z']);
    expect(controller.includeLocalContext, isFalse);
    expect(controller.draft, isNull);
    expect(transport.calls, 0);
    expect(api.calls, isEmpty);
    await tester.pumpWidget(const SizedBox());
  });

  testWidgets(
      'screen exposes sending scope and preview; cancellation makes no write',
      (tester) async {
    final api = FakeCommit();
    final transport = FakeTransport();
    final controller = AiPolicyController(
        supervisionApi: FakeSupervision(),
        api: api,
        transport: transport,
        configStore: MemoryStore());
    await tester
        .pumpWidget(MaterialApp(home: AiPolicyScreen(controller: controller)));
    await tester.pumpAndSettle();
    expect(transport.calls, 0);
    await tester.enterText(
        find.widgetWithText(TextField, 'API 密钥（仅本次页面会话）'), secret);
    await tester.enterText(find.widgetWithText(TextField, '希望安排的目标'), '学习');
    // The added app-picker widgets push this button below the fold; the
    // ListView lazily builds it, so scroll it into view instead of
    // ensureVisible on a not-yet-inflated element.
    await tester.scrollUntilVisible(find.text('向上述端点生成草案'), 200,
        scrollable: find.byType(Scrollable).first);
    await tester.pumpAndSettle();
    await tester.tap(find.text('向上述端点生成草案'));
    await tester.pumpAndSettle();
    expect(controller.draft, isNotNull);
    await tester.scrollUntilVisible(find.text('取消草案'), 200,
        scrollable: find.byType(Scrollable).first);
    await tester.pumpAndSettle();
    expect(controller.notice, contains('草案尚未写入'));
    await tester.tap(find.text('取消草案'));
    await tester.pumpAndSettle();
    expect(api.calls, isEmpty);
    expect(find.text('草案预览 · 尚未生效'), findsNothing);
    await tester.pumpWidget(const SizedBox());
  });
}
