import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/supervision/supervision_api.dart';

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();

  test('rule map preserves every v1 field and trims the title', () {
    const rule = SupervisionRule(
      id: 'r1',
      title: '  Read  ',
      kind: 'task',
      packageName: '',
      startsAtMs: 100,
      endsAtMs: 200,
      enabled: true,
      cooldownMinutes: 10,
    );

    expect(rule.toMap(), {
      'id': 'r1',
      'title': 'Read',
      'kind': 'task',
      'packageName': '',
      'startsAtMs': 100,
      'endsAtMs': 200,
      'enabled': true,
      'cooldownMinutes': 10,
    });
  });

  test('snapshot decodes status, observations, rules, and events', () {
    final snapshot = SupervisionSnapshot.fromMap({
      'schemaVersion': 1,
      'enabled': true,
      'rules': [
        {
          'id': 'r1',
          'title': 'Read',
          'kind': 'task',
          'packageName': '',
          'startsAtMs': 100,
          'endsAtMs': 200,
          'enabled': true,
          'cooldownMinutes': 10,
        },
      ],
      'events': [
        {
          'id': 'e1',
          'ruleId': 'r1',
          'atMs': 150,
          'title': 'Read',
          'message': 'Time to read',
          'packageName': '',
        },
      ],
      'usageAccess': true,
      'notificationsAllowed': false,
      'serviceRunning': false,
      'lastObservedPackage': null,
      'lastObservedAtMs': null,
      'error': null,
    });

    expect(snapshot.schemaVersion, 1);
    expect(snapshot.enabled, isTrue);
    expect(snapshot.rules.single.id, 'r1');
    expect(snapshot.events.single.message, 'Time to read');
    expect(snapshot.usageAccess, isTrue);
    expect(snapshot.notificationsAllowed, isFalse);
    expect(snapshot.serviceRunning, isFalse);
    expect(snapshot.lastObservedPackage, isNull);
    expect(snapshot.ruleStates, isEmpty);
    expect(snapshot.feedback, isEmpty);
    expect(snapshot.observations, isEmpty);
  });

  test('snapshot decodes observation timeline entries', () {
    final snapshot = SupervisionSnapshot.fromMap({
      'schemaVersion': 1,
      'enabled': true,
      'rules': [],
      'events': [],
      'usageAccess': true,
      'notificationsAllowed': true,
      'serviceRunning': true,
      'lastObservedPackage': 'com.example.app',
      'lastObservedAtMs': 1000,
      'observations': [
        {
          'id': 'o1',
          'sessionId': 's1',
          'atMs': 900,
          'elapsedMs': 12000,
          'kind': 'serviceStarted',
          'packageName': null,
          'reason': 'service_started',
        },
        {
          'id': 'o2',
          'sessionId': 's1',
          'atMs': 1000,
          'elapsedMs': 17500,
          'kind': 'foreground',
          'packageName': 'com.example.app',
          'reason': 'usage_event',
        },
      ],
    });

    expect(snapshot.observations, hasLength(2));
    expect(snapshot.observations.first.kind, 'serviceStarted');
    expect(snapshot.observations.first.packageName, isNull);
    expect(snapshot.observations.last.packageName, 'com.example.app');
    expect(snapshot.observations.last.elapsedMs, 17500);
  });

  test('snapshot decodes rule feedback state and operation history', () {
    final snapshot = SupervisionSnapshot.fromMap({
      'schemaVersion': 1,
      'enabled': false,
      'rules': [],
      'events': [],
      'ruleStates': [
        {
          'ruleId': 'r1',
          'ruleVersion': 'version-1',
          'suppressedUntilMs': 1234,
          'completed': false,
        },
      ],
      'feedback': [
        {
          'operationId': 'op-1',
          'ruleId': 'r1',
          'ruleVersion': 'version-1',
          'action': 'snooze',
          'atMs': 1000,
          'untilMs': 1234,
        },
      ],
      'usageAccess': false,
      'notificationsAllowed': false,
      'serviceRunning': false,
      'lastObservedPackage': null,
      'lastObservedAtMs': null,
    });

    expect(snapshot.ruleStates.single.ruleVersion, 'version-1');
    expect(snapshot.ruleStates.single.suppressedUntilMs, 1234);
    expect(snapshot.feedback.single.action, 'snooze');
    expect(snapshot.feedback.single.untilMs, 1234);
  });

  test('API invokes channel with the Map/List protocol', () async {
    const channel = MethodChannel('test.supervision');
    final calls = <MethodCall>[];
    TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger
        .setMockMethodCallHandler(channel, (call) async {
          calls.add(call);
          return {
            'schemaVersion': 1,
            'enabled': false,
            'rules': [],
            'events': [],
            'usageAccess': false,
            'notificationsAllowed': false,
            'serviceRunning': false,
            'lastObservedPackage': null,
            'lastObservedAtMs': null,
            'error': null,
          };
        });
    final api = SupervisionApi(channel: channel);
    const rule = SupervisionRule(
      id: 'r1',
      title: 'Do it',
      kind: 'task',
      packageName: '',
      startsAtMs: 1,
      endsAtMs: 2,
      enabled: true,
      cooldownMinutes: 10,
    );

    await api.saveRules([rule]);
    await api.setEnabled(true);
    await api.applyFeedback(
      operationId: '00000000-0000-4000-8000-000000000001',
      ruleId: 'r1',
      ruleVersion: 'v1',
      action: 'snooze',
      minutes: 10,
    );
    await api.applyFeedback(
      operationId: '00000000-0000-4000-8000-000000000002',
      ruleId: 'r1',
      ruleVersion: 'v1',
      action: 'complete',
    );

    expect(calls.map((call) => call.method), [
      'saveRules',
      'setEnabled',
      'applyFeedback',
      'applyFeedback',
    ]);
    expect(calls.first.arguments, {
      'rules': [rule.toMap()],
    });
    expect(calls[1].arguments, {'enabled': true});
    expect(calls[2].arguments, {
      'operationId': '00000000-0000-4000-8000-000000000001',
      'ruleId': 'r1',
      'ruleVersion': 'v1',
      'action': 'snooze',
      'minutes': 10,
    });
    expect(calls[3].arguments, {
      'operationId': '00000000-0000-4000-8000-000000000002',
      'ruleId': 'r1',
      'ruleVersion': 'v1',
      'action': 'complete',
    });
    TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger
        .setMockMethodCallHandler(channel, null);
  });

  test('operation IDs are random version 4 UUIDs', () {
    final id = createFeedbackOperationId();
    expect(
      id,
      matches(
        RegExp(
          r'^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$',
        ),
      ),
    );
  });

  test(
    'timed feedback validates minutes and untimed actions omit them',
    () async {
      const channel = MethodChannel('test.supervision.validation');
      TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger
          .setMockMethodCallHandler(
            channel,
            (call) async => {
              'schemaVersion': 1,
              'enabled': false,
              'rules': [],
              'events': [],
              'usageAccess': false,
              'notificationsAllowed': false,
              'serviceRunning': false,
              'lastObservedPackage': null,
              'lastObservedAtMs': null,
            },
          );
      final api = SupervisionApi(channel: channel);
      await expectLater(
        api.applyFeedback(
          operationId: 'op',
          ruleId: 'r',
          ruleVersion: 'v',
          action: 'snooze',
        ),
        throwsArgumentError,
      );
      await expectLater(
        api.applyFeedback(
          operationId: 'op',
          ruleId: 'r',
          ruleVersion: 'v',
          action: 'complete',
          minutes: 10,
        ),
        throwsArgumentError,
      );
      TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger
          .setMockMethodCallHandler(channel, null);
    },
  );
}
