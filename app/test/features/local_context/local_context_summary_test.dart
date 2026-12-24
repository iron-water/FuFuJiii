import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/local_context/local_context_summary.dart';
import 'package:mindful/features/supervision/supervision_api.dart';

SupervisionRule _rule({
  String id = 'r1',
  String kind = 'task',
  String packageName = '',
  int startsAtMs = 1000,
  int endsAtMs = 2000,
  bool enabled = true,
}) =>
    SupervisionRule(
      id: id,
      title: 'Rule $id',
      kind: kind,
      packageName: packageName,
      startsAtMs: startsAtMs,
      endsAtMs: endsAtMs,
      enabled: enabled,
      cooldownMinutes: 10,
    );

SupervisionObservation _observation({
  required String id,
  String sessionId = 's1',
  int atMs = 500,
  int elapsedMs = 100,
  String kind = 'foreground',
  String? packageName = 'com.example.app',
  String reason = 'usage_event',
}) =>
    SupervisionObservation(
      id: id,
      sessionId: sessionId,
      atMs: atMs,
      elapsedMs: elapsedMs,
      kind: kind,
      packageName: packageName,
      reason: reason,
    );

SupervisionSnapshot _snapshot({
  bool enabled = false,
  bool serviceRunning = false,
  List<SupervisionRule> rules = const [],
  List<SupervisionEvent> events = const [],
  List<SupervisionRuleState> ruleStates = const [],
  List<SupervisionFeedback> feedback = const [],
  List<SupervisionObservation> observations = const [],
}) =>
    SupervisionSnapshot(
      schemaVersion: 1,
      enabled: enabled,
      rules: rules,
      events: events,
      usageAccess: true,
      notificationsAllowed: true,
      serviceRunning: serviceRunning,
      lastObservedPackage: null,
      lastObservedAtMs: null,
      ruleStates: ruleStates,
      feedback: feedback,
      observations: observations,
    );

void main() {
  group('buildLocalContextSummary', () {
    test('empty snapshot produces empty facts without implying no usage', () {
      final summary = buildLocalContextSummary(_snapshot(), 1500);

      expect(summary.nowMs, 1500);
      expect(summary.ruleCount, 0);
      expect(summary.activeRuleCount, 0);
      expect(summary.eventCount, 0);
      expect(summary.feedbackCount, 0);
      expect(summary.observationCount, 0);
      expect(summary.sessionCount, 0);
      expect(summary.hasRetainedRecords, isFalse);
      expect(summary.latestEvent, isNull);
      expect(summary.latestFeedback, isNull);
      expect(summary.latestObservation, isNull);
      expect(summary.rules, isEmpty);
    });

    test('classifies [startsAtMs, endsAtMs) boundaries exactly', () {
      final snapshot = _snapshot(rules: [
        _rule(id: 'pending', startsAtMs: 2000, endsAtMs: 3000),
        _rule(id: 'at-start', startsAtMs: 1500, endsAtMs: 3000),
        _rule(id: 'at-end', startsAtMs: 1000, endsAtMs: 1500),
        _rule(id: 'inside', startsAtMs: 1000, endsAtMs: 2000),
      ]);

      final summary = buildLocalContextSummary(snapshot, 1500);

      expect(
        summary.rules.map((item) => (item.rule.id, item.phase)),
        [
          ('pending', LocalContextRulePhase.notStarted),
          ('at-start', LocalContextRulePhase.inWindow),
          ('at-end', LocalContextRulePhase.ended),
          ('inside', LocalContextRulePhase.inWindow),
        ],
      );
    });

    test('disabled rules are never reported as active', () {
      final snapshot = _snapshot(
        enabled: true,
        serviceRunning: true,
        rules: [
          _rule(id: 'on'),
          _rule(id: 'off', enabled: false),
          _rule(id: 'ended', startsAtMs: 0, endsAtMs: 100),
        ],
        ruleStates: const [
          SupervisionRuleState(
            ruleId: 'on',
            ruleVersion: 'v1',
            suppressedUntilMs: null,
            completed: false,
          ),
        ],
      );

      final summary = buildLocalContextSummary(snapshot, 1500);

      // 'on' has a delivered state and is enabled in-window: active=1.
      // 'off' is disabled; 'ended' finished. Neither counts.
      expect(summary.activeRuleCount, 1);
      expect(summary.rules[1].rule.enabled, isFalse);
      expect(summary.rules[1].phase, LocalContextRulePhase.inWindow);
      expect(summary.rules[2].phase, LocalContextRulePhase.ended);
    });

    test('ruleStates match by ruleId without fabricated rule versions', () {
      final snapshot = _snapshot(
        rules: [_rule(id: 'r1'), _rule(id: 'r2')],
        ruleStates: const [
          SupervisionRuleState(
            ruleId: 'r1',
            ruleVersion: 'version-a',
            suppressedUntilMs: null,
            completed: true,
          ),
          SupervisionRuleState(
            ruleId: 'other-rule',
            ruleVersion: 'version-b',
            suppressedUntilMs: null,
            completed: false,
          ),
        ],
      );

      final summary = buildLocalContextSummary(snapshot, 1500);

      expect(summary.rules[0].currentState?.ruleVersion, 'version-a');
      expect(summary.rules[0].completed, isTrue);
      expect(summary.rules[0].phase, LocalContextRulePhase.inWindow);
      // r1 completed; r2 has no state and cannot be confirmed active.
      expect(summary.activeRuleCount, 0);
      expect(summary.rules[1].currentState, isNull);
      expect(summary.rules[1].completed, isFalse);
    });

    test('active suppression hides the rule from active count', () {
      final snapshot = _snapshot(
        enabled: true,
        serviceRunning: true,
        rules: [_rule(id: 'r1')],
        ruleStates: const [
          SupervisionRuleState(
            ruleId: 'r1',
            ruleVersion: 'v1',
            suppressedUntilMs: 1600,
            completed: false,
          ),
        ],
      );

      final suppressed = buildLocalContextSummary(snapshot, 1500);
      expect(suppressed.rules.single.suppressionActive, isTrue);
      expect(suppressed.activeRuleCount, 0);

      // Same suppressedUntilMs in the past no longer suppresses.
      final resumed = buildLocalContextSummary(snapshot, 1700);
      expect(resumed.rules.single.suppressionActive, isFalse);
      expect(resumed.activeRuleCount, 1);
    });

    test('feedback applies only on exact ruleVersion match', () {
      const current = SupervisionFeedback(
        operationId: 'op-new',
        ruleId: 'r1',
        ruleVersion: 'v2',
        action: 'snooze',
        atMs: 1400,
        untilMs: 1600,
      );
      const stale = SupervisionFeedback(
        operationId: 'op-old',
        ruleId: 'r1',
        ruleVersion: 'v1',
        action: 'complete',
        atMs: 1300,
        untilMs: null,
      );
      const otherRule = SupervisionFeedback(
        operationId: 'op-other',
        ruleId: 'r2',
        ruleVersion: 'v2',
        action: 'allow',
        atMs: 1450,
        untilMs: 1800,
      );
      final snapshot = _snapshot(
        rules: [_rule(id: 'r1')],
        ruleStates: const [
          SupervisionRuleState(
            ruleId: 'r1',
            ruleVersion: 'v2',
            suppressedUntilMs: 1600,
            completed: false,
          ),
        ],
        // Newest first per protocol.
        feedback: const [current, stale, otherRule],
      );

      final summary = buildLocalContextSummary(snapshot, 1500);
      final rule = summary.rules.single;

      expect(rule.currentFeedback?.operationId, 'op-new');
      expect(rule.completed, isFalse);
      // Stale feedback must not leak into the current version state.
      expect(
        rule.currentFeedback?.operationId == 'op-old' ||
            rule.currentFeedback?.operationId == 'op-other',
        isFalse,
      );
    });

    test('feedback is null when there is no current rule state', () {
      final snapshot = _snapshot(
        rules: [_rule(id: 'r1')],
        feedback: const [
          SupervisionFeedback(
            operationId: 'op',
            ruleId: 'r1',
            ruleVersion: 'v1',
            action: 'complete',
            atMs: 100,
            untilMs: null,
          ),
        ],
      );

      final summary = buildLocalContextSummary(snapshot, 1500);

      expect(summary.rules.single.currentState, isNull);
      expect(summary.rules.single.currentFeedback, isNull);
      expect(summary.rules.single.completed, isFalse);
    });

    test('counts describe retained records, kinds, and distinct sessions', () {
      final observations = [
        _observation(id: 'o1', sessionId: 's1'),
        _observation(
            id: 'o2',
            sessionId: 's1',
            kind: 'unknown',
            packageName: null,
            reason: 'foreground_unknown'),
        _observation(
            id: 'o3',
            sessionId: 's1',
            kind: 'screenOff',
            packageName: null,
            reason: 'screen_off'),
        _observation(
            id: 'o4',
            sessionId: 's2',
            kind: 'serviceStarted',
            packageName: null,
            reason: 'service_started'),
        _observation(
            id: 'o5',
            sessionId: 's2',
            kind: 'serviceStopped',
            packageName: null,
            reason: 'service_disabled'),
        _observation(
            id: 'o6',
            sessionId: 's2',
            kind: 'futureKind',
            reason: 'new_reason'),
      ];
      final snapshot = _snapshot(
        events: const [
          SupervisionEvent(
            id: 'e1',
            ruleId: 'r1',
            atMs: 1100,
            title: 't',
            message: 'm',
            packageName: '',
          ),
          SupervisionEvent(
            id: 'e2',
            ruleId: 'r1',
            atMs: 1000,
            title: 't',
            message: 'm',
            packageName: '',
          ),
        ],
        feedback: const [
          SupervisionFeedback(
            operationId: 'op',
            ruleId: 'r1',
            ruleVersion: 'v1',
            action: 'resume',
            atMs: 1200,
            untilMs: null,
          ),
        ],
        observations: observations,
      );

      final summary = buildLocalContextSummary(snapshot, 1500);

      expect(summary.eventCount, 2);
      expect(summary.feedbackCount, 1);
      expect(summary.observationCount, 6);
      expect(summary.sessionCount, 2);
      expect(summary.observationKinds.foreground, 1);
      expect(summary.observationKinds.unknown, 1);
      expect(summary.observationKinds.screenOff, 1);
      expect(summary.observationKinds.serviceStarted, 1);
      expect(summary.observationKinds.serviceStopped, 1);
      expect(summary.observationKinds.other, 1);
      expect(summary.observationKinds.total, 6);
      expect(summary.hasRetainedRecords, isTrue);
    });

    test('latest records follow append order, not wall-clock reordering', () {
      // Clock rollback: the appended-newest record has an *earlier* atMs.
      final observations = [
        _observation(id: 'newest-appended', atMs: 400),
        _observation(id: 'older-appended', atMs: 900),
      ];
      final snapshot = _snapshot(
        events: const [
          SupervisionEvent(
            id: 'e-new',
            ruleId: 'r1',
            atMs: 500,
            title: 't',
            message: 'm',
            packageName: '',
          ),
          SupervisionEvent(
            id: 'e-old',
            ruleId: 'r1',
            atMs: 2000,
            title: 't',
            message: 'm',
            packageName: '',
          ),
        ],
        observations: observations,
      );

      final summary = buildLocalContextSummary(snapshot, 1500);

      expect(summary.latestObservation?.id, 'newest-appended');
      expect(summary.latestEvent?.id, 'e-new');
      // Order is unchanged: the list is not re-sorted by atMs.
      expect(
        summary.rules,
        isEmpty,
      );
    });

    test('summary is immutable and input lists are not mutated', () {
      final rules = [_rule(id: 'r1')];
      final observations = [
        _observation(id: 'o1'),
        _observation(
            id: 'o2',
            kind: 'unknown',
            packageName: null,
            reason: 'keyguard_locked'),
      ];
      final snapshot = _snapshot(rules: rules, observations: observations);
      final rulesLength = snapshot.rules.length;
      final observationsLength = snapshot.observations.length;

      final summary = buildLocalContextSummary(snapshot, 1500);

      expect(snapshot.rules.length, rulesLength);
      expect(snapshot.observations.length, observationsLength);
      expect(() => summary.rules.clear(), throwsUnsupportedError);
    });

    test('unknown observations are facts, never absence of usage', () {
      final snapshot = _snapshot(
        enabled: true,
        serviceRunning: true,
        observations: [
          _observation(
            id: 'o1',
            kind: 'unknown',
            packageName: null,
            reason: 'foreground_unknown',
          ),
        ],
      );

      final summary = buildLocalContextSummary(snapshot, 1500);

      expect(summary.observationKinds.unknown, 1);
      expect(summary.observationKinds.foreground, 0);
      expect(summary.hasRetainedRecords, isTrue);
      expect(summary.supervisionEnabled, isTrue);
      expect(summary.serviceRunning, isTrue);
    });

    test('elapsedMs is not aggregated across sessions', () {
      final snapshot = _snapshot(
        observations: [
          _observation(id: 'o1', sessionId: 's1', elapsedMs: 5000),
          _observation(id: 'o2', sessionId: 's2', elapsedMs: 100),
        ],
      );

      final summary = buildLocalContextSummary(snapshot, 1500);

      // No duration field exists: elapsed values are never summed or
      // compared across sessions.
      expect(summary.sessionCount, 2);
      expect(summary.observationCount, 2);
    });

    test('global disabled or stopped service never counts active rules', () {
      SupervisionSnapshot withGlobal({
        required bool enabled,
        required bool serviceRunning,
      }) =>
          _snapshot(
            enabled: enabled,
            serviceRunning: serviceRunning,
            rules: [_rule(id: 'r1')],
            ruleStates: const [
              SupervisionRuleState(
                ruleId: 'r1',
                ruleVersion: 'v1',
                suppressedUntilMs: null,
                completed: false,
              ),
            ],
          );

      // Rule is enabled, inside its window, state delivered and not
      // completed/suppressed: only the global gate decides activity.
      final normal = buildLocalContextSummary(
        withGlobal(enabled: true, serviceRunning: true),
        1500,
      );
      expect(normal.activeRuleCount, 1);

      final globalOff = buildLocalContextSummary(
        withGlobal(enabled: false, serviceRunning: false),
        1500,
      );
      expect(globalOff.activeRuleCount, 0);

      // Enabled configuration without a running service cannot be
      // confirmed active either.
      final serviceDown = buildLocalContextSummary(
        withGlobal(enabled: true, serviceRunning: false),
        1500,
      );
      expect(serviceDown.activeRuleCount, 0);
    });
  });
}
