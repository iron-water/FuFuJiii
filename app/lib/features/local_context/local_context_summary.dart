import 'package:mindful/features/supervision/supervision_api.dart';

/// Classification of a rule's time window at [nowMs], using the
/// `[startsAtMs, endsAtMs)` half-open interval from the protocol.
enum LocalContextRulePhase {
  notStarted,
  inWindow,
  ended,
}

/// Immutable per-rule summary produced by [buildLocalContextSummary].
class LocalContextRuleSummary {
  const LocalContextRuleSummary({
    required this.rule,
    required this.phase,
    required this.currentState,
    required this.completed,
    required this.suppressedUntilMs,
    required this.suppressionActive,
    required this.currentFeedback,
  });

  /// The rule as stored in the snapshot; never mutated.
  final SupervisionRule rule;

  /// Window classification at the supplied `nowMs`.
  final LocalContextRulePhase phase;

  /// Current native rule state matched by `ruleId`, or null when the
  /// native side has not provided a state for this rule. Rules do not carry
  /// their own version, so this state is the authoritative current version.
  final SupervisionRuleState? currentState;

  /// True when the current state reports the task completed.
  final bool completed;

  /// Current suppressed-until timestamp, may be in the past.
  final int? suppressedUntilMs;

  /// True only when [suppressedUntilMs] is still ahead of `nowMs`.
  final bool suppressionActive;

  /// Latest feedback entry whose `ruleId` matches the rule and whose
  /// `ruleVersion` exactly equals [currentState]'s version. Feedback for
  /// older versions or other rules is never applied to the current state.
  /// List order of `snapshot.feedback` is respected (newest first).
  final SupervisionFeedback? currentFeedback;
}

/// Counts of retained observation records grouped by their stored `kind`.
/// Counts describe the retained record list, never a real usage duration
/// or a per-day total.
class LocalContextObservationKinds {
  const LocalContextObservationKinds({
    required this.foreground,
    required this.unknown,
    required this.screenOff,
    required this.serviceStarted,
    required this.serviceStopped,
    required this.other,
  });

  final int foreground;
  final int unknown;
  final int screenOff;
  final int serviceStarted;
  final int serviceStopped;
  final int other;

  int get total =>
      foreground +
      unknown +
      screenOff +
      serviceStarted +
      serviceStopped +
      other;
}

/// Immutable local-context summary built purely from a
/// [SupervisionSnapshot] and an explicit `nowMs`. No network, storage,
/// permissions, timers, or extra reads are involved.
class LocalContextSummary {
  const LocalContextSummary({
    required this.nowMs,
    required this.supervisionEnabled,
    required this.serviceRunning,
    required this.rules,
    required this.ruleCount,
    required this.activeRuleCount,
    required this.eventCount,
    required this.feedbackCount,
    required this.observationCount,
    required this.observationKinds,
    required this.sessionCount,
    required this.latestEvent,
    required this.latestFeedback,
    required this.latestObservation,
    required this.hasRetainedRecords,
  });

  /// The `nowMs` the summary was computed against.
  final int nowMs;

  /// Raw `snapshot.enabled`; independent from per-rule `enabled`.
  final bool supervisionEnabled;

  /// Raw `snapshot.serviceRunning`.
  final bool serviceRunning;

  /// Per-rule summaries in the original snapshot rule order.
  final List<LocalContextRuleSummary> rules;

  /// Total number of configured rules.
  final int ruleCount;

  /// Rules that are enabled *and* inside their `[start, end)` window
  /// *and* whose current state is not completed and not still suppressed.
  /// A disabled or finished rule is never reported as active; a rule
  /// whose native state has not been delivered yet is not counted either,
  /// because completion/suppression cannot be known without it. Nothing
  /// counts as active while global supervision is disabled or the service
  /// is not running: a configured-but-not-running rule is not executing.
  final int activeRuleCount;

  /// Number of retained reminder events (max 100 per protocol).
  final int eventCount;

  /// Number of retained feedback operations (max 100 per protocol).
  final int feedbackCount;

  /// Number of retained observations (max 200 per protocol).
  final int observationCount;

  /// Per-kind breakdown of the retained observations.
  final LocalContextObservationKinds observationKinds;

  /// Count of distinct `sessionId` values inside the retained
  /// observations. It describes retained records only.
  final int sessionCount;

  /// First element of `snapshot.events`; the list keeps append order
  /// (newest first) and is never re-sorted by wall clock.
  final SupervisionEvent? latestEvent;

  /// First element of `snapshot.feedback` in original list order.
  final SupervisionFeedback? latestFeedback;

  /// First element of `snapshot.observations` in original list order.
  final SupervisionObservation? latestObservation;

  /// True when at least one retained record exists. Empty record lists do
  /// not prove there was no usage.
  final bool hasRetainedRecords;
}

/// Builds a fact-only [LocalContextSummary] from [snapshot] at [nowMs].
///
/// The function is pure: it does not read the clock, network, storage, or
/// device state, and it does not mutate the input. List order of events,
/// feedback, and observations is preserved exactly as provided so local
/// clock rollback cannot reorder facts.
LocalContextSummary buildLocalContextSummary(
  SupervisionSnapshot snapshot,
  int nowMs,
) {
  final statesByRuleId = <String, SupervisionRuleState>{
    for (final state in snapshot.ruleStates) state.ruleId: state,
  };

  final rules = <LocalContextRuleSummary>[
    for (final rule in snapshot.rules)
      _summarizeRule(rule, nowMs, statesByRuleId[rule.id], snapshot.feedback),
  ];

  final kinds = _countObservationKinds(snapshot.observations);
  final sessions = <String>{
    for (final observation in snapshot.observations) observation.sessionId,
  };

  return LocalContextSummary(
    nowMs: nowMs,
    supervisionEnabled: snapshot.enabled,
    serviceRunning: snapshot.serviceRunning,
    rules: List.unmodifiable(rules),
    ruleCount: snapshot.rules.length,
    activeRuleCount: rules
        .where(
          (rule) => _isActive(
            rule,
            supervisionActive: snapshot.enabled && snapshot.serviceRunning,
          ),
        )
        .length,
    eventCount: snapshot.events.length,
    feedbackCount: snapshot.feedback.length,
    observationCount: snapshot.observations.length,
    observationKinds: kinds,
    sessionCount: sessions.length,
    latestEvent: snapshot.events.isEmpty ? null : snapshot.events.first,
    latestFeedback: snapshot.feedback.isEmpty ? null : snapshot.feedback.first,
    latestObservation:
        snapshot.observations.isEmpty ? null : snapshot.observations.first,
    hasRetainedRecords: snapshot.events.isNotEmpty ||
        snapshot.feedback.isNotEmpty ||
        snapshot.observations.isNotEmpty,
  );
}

LocalContextRuleSummary _summarizeRule(
  SupervisionRule rule,
  int nowMs,
  SupervisionRuleState? state,
  List<SupervisionFeedback> feedback,
) {
  final phase = nowMs < rule.startsAtMs
      ? LocalContextRulePhase.notStarted
      : nowMs < rule.endsAtMs
          ? LocalContextRulePhase.inWindow
          : LocalContextRulePhase.ended;
  final suppressedUntil = state?.suppressedUntilMs;
  final suppressionActive = suppressedUntil != null && suppressedUntil > nowMs;
  return LocalContextRuleSummary(
    rule: rule,
    phase: phase,
    currentState: state,
    completed: state?.completed ?? false,
    suppressedUntilMs: suppressedUntil,
    suppressionActive: suppressionActive,
    currentFeedback: _matchFeedback(rule.id, state, feedback),
  );
}

bool _isActive(
  LocalContextRuleSummary summary, {
  required bool supervisionActive,
}) =>
    supervisionActive &&
    summary.rule.enabled &&
    summary.phase == LocalContextRulePhase.inWindow &&
    summary.currentState != null &&
    !summary.completed &&
    !summary.suppressionActive;

SupervisionFeedback? _matchFeedback(
  String ruleId,
  SupervisionRuleState? state,
  List<SupervisionFeedback> feedback,
) {
  if (state == null) return null;
  for (final entry in feedback) {
    if (entry.ruleId == ruleId && entry.ruleVersion == state.ruleVersion) {
      return entry;
    }
  }
  return null;
}

LocalContextObservationKinds _countObservationKinds(
  List<SupervisionObservation> observations,
) {
  var foreground = 0;
  var unknown = 0;
  var screenOff = 0;
  var serviceStarted = 0;
  var serviceStopped = 0;
  var other = 0;
  for (final observation in observations) {
    switch (observation.kind) {
      case 'foreground':
        foreground++;
      case 'unknown':
        unknown++;
      case 'screenOff':
        screenOff++;
      case 'serviceStarted':
        serviceStarted++;
      case 'serviceStopped':
        serviceStopped++;
      default:
        other++;
    }
  }
  return LocalContextObservationKinds(
    foreground: foreground,
    unknown: unknown,
    screenOff: screenOff,
    serviceStarted: serviceStarted,
    serviceStopped: serviceStopped,
    other: other,
  );
}
