import 'package:mindful/features/supervision/supervision_api.dart';

/// A bounded, immutable projection of retained samples, never a usage duration.
/// Do not serialize source records here: every outgoing field is allow-listed.
Map<String, Object> buildAiPolicyContextFacts(
  SupervisionSnapshot snapshot,
  Set<String> allowedPackages,
) {
  final observations = snapshot.observations.take(200).toList(growable: false);
  final feedback = snapshot.feedback.take(100).toList(growable: false);
  final foreground = <String, int>{};
  final actions = <String, int>{
    'complete': 0,
    'snooze': 0,
    'allow': 0,
    'resume': 0,
  };
  for (final observation in observations) {
    final package = observation.packageName;
    if (observation.kind == 'foreground' &&
        package != null &&
        allowedPackages.contains(package)) {
      foreground.update(package, (count) => count + 1, ifAbsent: () => 1);
    }
  }
  for (final entry in feedback) {
    if (actions.containsKey(entry.action)) {
      actions[entry.action] = actions[entry.action]! + 1;
    }
  }
  // Stable key order makes equal projections equal even after record reordering.
  final packages = foreground.keys.toList()..sort();
  return Map<String, Object>.unmodifiable({
    'schemaVersion': 1,
    'scope': 'retained_snapshot',
    'supervisionEnabled': snapshot.enabled,
    'serviceRunning': snapshot.serviceRunning,
    'retainedReminderCount': snapshot.events.take(100).length,
    'retainedFeedbackCount': feedback.length,
    'retainedObservationCount': observations.length,
    'retainedSessionCount':
        observations.map((entry) => entry.sessionId).toSet().length,
    'unknownObservationCount':
        observations.where((entry) => entry.kind == 'unknown').length,
    'screenOffObservationCount':
        observations.where((entry) => entry.kind == 'screenOff').length,
    'foregroundChangesByAllowedPackage': Map<String, int>.unmodifiable({
      for (final package in packages) package: foreground[package]!,
    }),
    'feedbackActionCounts': Map<String, int>.unmodifiable(actions),
    'coverageLimited': true,
    'approximateSamplingMs': 5000,
    'observationRetentionLimit': 200,
  });
}
