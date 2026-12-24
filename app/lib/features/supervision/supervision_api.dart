import 'dart:math';

import 'package:flutter/services.dart';

/// Typed view of the `fufujiii.supervision.v1` snapshot.
class SupervisionSnapshot {
  const SupervisionSnapshot({
    required this.schemaVersion,
    required this.enabled,
    required this.rules,
    required this.events,
    required this.usageAccess,
    required this.notificationsAllowed,
    required this.serviceRunning,
    required this.lastObservedPackage,
    required this.lastObservedAtMs,
    this.ruleStates = const [],
    this.feedback = const [],
    this.observations = const [],
    this.error,
  });

  final int schemaVersion;
  final bool enabled;
  final List<SupervisionRule> rules;
  final List<SupervisionEvent> events;
  final bool usageAccess;
  final bool notificationsAllowed;
  final bool serviceRunning;
  final String? lastObservedPackage;
  final int? lastObservedAtMs;
  final List<SupervisionRuleState> ruleStates;
  final List<SupervisionFeedback> feedback;
  final List<SupervisionObservation> observations;
  final String? error;

  factory SupervisionSnapshot.fromMap(Map<dynamic, dynamic> map) {
    return SupervisionSnapshot(
      schemaVersion: _int(map, 'schemaVersion'),
      enabled: _bool(map, 'enabled'),
      rules: _list(map, 'rules').map(SupervisionRule.fromMap).toList(),
      events: _list(map, 'events').map(SupervisionEvent.fromMap).toList(),
      ruleStates: _optionalList(
        map,
        'ruleStates',
      ).map(SupervisionRuleState.fromMap).toList(),
      feedback: _optionalList(
        map,
        'feedback',
      ).map(SupervisionFeedback.fromMap).toList(),
      observations: _optionalList(
        map,
        'observations',
      ).map(SupervisionObservation.fromMap).toList(),
      usageAccess: _bool(map, 'usageAccess'),
      notificationsAllowed: _bool(map, 'notificationsAllowed'),
      serviceRunning: _bool(map, 'serviceRunning'),
      lastObservedPackage: map['lastObservedPackage'] as String?,
      lastObservedAtMs: map['lastObservedAtMs'] as int?,
      error: map['error'] as String?,
    );
  }

  static int _int(Map<dynamic, dynamic> map, String key) => map[key] as int;
  static bool _bool(Map<dynamic, dynamic> map, String key) => map[key] as bool;
  static List<Map<dynamic, dynamic>> _list(
    Map<dynamic, dynamic> map,
    String key,
  ) => (map[key] as List).cast<Map<dynamic, dynamic>>();

  static List<Map<dynamic, dynamic>> _optionalList(
    Map<dynamic, dynamic> map,
    String key,
  ) => ((map[key] as List?) ?? const []).cast<Map<dynamic, dynamic>>();
}

/// One sampled observation from the native supervision timeline (M2b).
class SupervisionObservation {
  const SupervisionObservation({
    required this.id,
    required this.sessionId,
    required this.atMs,
    required this.elapsedMs,
    required this.kind,
    required this.packageName,
    required this.reason,
  });

  final String id;
  final String sessionId;
  final int atMs;
  final int elapsedMs;
  final String kind;
  final String? packageName;
  final String reason;

  factory SupervisionObservation.fromMap(Map<dynamic, dynamic> map) =>
      SupervisionObservation(
        id: map['id'] as String,
        sessionId: map['sessionId'] as String,
        atMs: map['atMs'] as int,
        elapsedMs: map['elapsedMs'] as int,
        kind: map['kind'] as String,
        packageName: map['packageName'] as String?,
        reason: map['reason'] as String,
      );
}

class SupervisionRuleState {
  const SupervisionRuleState({
    required this.ruleId,
    required this.ruleVersion,
    required this.suppressedUntilMs,
    required this.completed,
  });

  final String ruleId;
  final String ruleVersion;
  final int? suppressedUntilMs;
  final bool completed;

  factory SupervisionRuleState.fromMap(Map<dynamic, dynamic> map) =>
      SupervisionRuleState(
        ruleId: map['ruleId'] as String,
        ruleVersion: map['ruleVersion'] as String,
        suppressedUntilMs: map['suppressedUntilMs'] as int?,
        completed: map['completed'] as bool,
      );
}

class SupervisionFeedback {
  const SupervisionFeedback({
    required this.operationId,
    required this.ruleId,
    required this.ruleVersion,
    required this.action,
    required this.atMs,
    required this.untilMs,
  });

  final String operationId;
  final String ruleId;
  final String ruleVersion;
  final String action;
  final int atMs;
  final int? untilMs;

  factory SupervisionFeedback.fromMap(Map<dynamic, dynamic> map) =>
      SupervisionFeedback(
        operationId: map['operationId'] as String,
        ruleId: map['ruleId'] as String,
        ruleVersion: map['ruleVersion'] as String,
        action: map['action'] as String,
        atMs: map['atMs'] as int,
        untilMs: map['untilMs'] as int?,
      );
}

class SupervisionRule {
  const SupervisionRule({
    required this.id,
    required this.title,
    required this.kind,
    required this.packageName,
    required this.startsAtMs,
    required this.endsAtMs,
    required this.enabled,
    required this.cooldownMinutes,
  });

  final String id;
  final String title;
  final String kind;
  final String packageName;
  final int startsAtMs;
  final int endsAtMs;
  final bool enabled;
  final int cooldownMinutes;

  Map<String, Object> toMap() => {
    'id': id,
    'title': title.trim(),
    'kind': kind,
    'packageName': packageName,
    'startsAtMs': startsAtMs,
    'endsAtMs': endsAtMs,
    'enabled': enabled,
    'cooldownMinutes': cooldownMinutes,
  };

  factory SupervisionRule.fromMap(Map<dynamic, dynamic> map) => SupervisionRule(
    id: map['id'] as String,
    title: map['title'] as String,
    kind: map['kind'] as String,
    packageName: map['packageName'] as String,
    startsAtMs: map['startsAtMs'] as int,
    endsAtMs: map['endsAtMs'] as int,
    enabled: map['enabled'] as bool,
    cooldownMinutes: map['cooldownMinutes'] as int,
  );
}

class SupervisionEvent {
  const SupervisionEvent({
    required this.id,
    required this.ruleId,
    required this.atMs,
    required this.title,
    required this.message,
    required this.packageName,
  });

  final String id;
  final String ruleId;
  final int atMs;
  final String title;
  final String message;
  final String packageName;

  factory SupervisionEvent.fromMap(Map<dynamic, dynamic> map) =>
      SupervisionEvent(
        id: map['id'] as String,
        ruleId: map['ruleId'] as String,
        atMs: map['atMs'] as int,
        title: map['title'] as String,
        message: map['message'] as String,
        packageName: map['packageName'] as String,
      );
}

/// Flutter client for the native supervision channel. No local persistence is used.
class SupervisionApi {
  SupervisionApi({MethodChannel? channel})
    : _channel = channel ?? const MethodChannel('fufujiii.supervision.v1');

  final MethodChannel _channel;

  Future<SupervisionSnapshot> getSnapshot() async =>
      SupervisionSnapshot.fromMap(
        await _channel.invokeMapMethod<dynamic, dynamic>('getSnapshot') ??
            (throw PlatformException(
              code: 'empty_snapshot',
              message: '原生监督服务未返回状态。',
            )),
      );

  Future<SupervisionSnapshot> saveRules(List<SupervisionRule> rules) async =>
      SupervisionSnapshot.fromMap(
        await _channel.invokeMapMethod<dynamic, dynamic>('saveRules', {
              'rules': rules.map((rule) => rule.toMap()).toList(),
            }) ??
            (throw PlatformException(
              code: 'empty_snapshot',
              message: '规则保存后未返回最新状态。',
            )),
      );

  Future<SupervisionSnapshot> setEnabled(bool enabled) async =>
      SupervisionSnapshot.fromMap(
        await _channel.invokeMapMethod<dynamic, dynamic>('setEnabled', {
              'enabled': enabled,
            }) ??
            (throw PlatformException(
              code: 'empty_snapshot',
              message: '监督状态更新后未返回最新状态。',
            )),
      );

  Future<SupervisionSnapshot> applyFeedback({
    required String operationId,
    required String ruleId,
    required String ruleVersion,
    required String action,
    int? minutes,
  }) async {
    const timedActions = {'snooze', 'allow'};
    const actions = {'complete', 'snooze', 'allow', 'resume'};
    if (!actions.contains(action)) {
      throw ArgumentError.value(action, 'action', '不支持的反馈操作');
    }
    if (timedActions.contains(action)) {
      if (minutes == null || minutes < 1 || minutes > 1440) {
        throw ArgumentError.value(minutes, 'minutes', '必须为 1 到 1440 分钟');
      }
    } else if (minutes != null) {
      throw ArgumentError.value(minutes, 'minutes', '此操作不能包含分钟数');
    }

    final arguments = <String, Object?>{
      'operationId': operationId,
      'ruleId': ruleId,
      'ruleVersion': ruleVersion,
      'action': action,
    };
    if (minutes != null) arguments['minutes'] = minutes;
    final result = await _channel.invokeMapMethod<dynamic, dynamic>(
      'applyFeedback',
      arguments,
    );
    if (result == null) {
      throw PlatformException(code: 'empty_snapshot', message: '反馈操作后未返回最新状态。');
    }
    return SupervisionSnapshot.fromMap(result);
  }

  Future<void> openUsageAccess() => _channel.invokeMethod('openUsageAccess');

  Future<void> requestNotifications() =>
      _channel.invokeMethod('requestNotifications');
}

String createFeedbackOperationId() {
  final random = Random.secure();
  final bytes = List<int>.generate(16, (_) => random.nextInt(256));
  bytes[6] = (bytes[6] & 0x0f) | 0x40;
  bytes[8] = (bytes[8] & 0x3f) | 0x80;
  final hex = bytes.map((value) => value.toRadixString(16).padLeft(2, '0'));
  final value = hex.join();
  return '${value.substring(0, 8)}-${value.substring(8, 12)}-'
      '${value.substring(12, 16)}-${value.substring(16, 20)}-'
      '${value.substring(20)}';
}
