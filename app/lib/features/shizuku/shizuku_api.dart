import 'package:flutter/services.dart';

const shizukuCapabilities = [
  'notifications',
  'usageAccess',
  'overlay',
  'exactAlarms'
];

class ShizukuPermission {
  const ShizukuPermission(this.supported, this.granted);
  final bool supported;
  final bool? granted;
}

class ShizukuSnapshot {
  ShizukuSnapshot._(
      this.state,
      this.binderAlive,
      this.permissionGranted,
      this.managerInstalled,
      this.backendUid,
      this.backendVersion,
      this.permissions);
  final String state;
  final bool binderAlive;
  final bool permissionGranted;
  final bool managerInstalled;
  final int? backendUid;
  final int? backendVersion;
  final Map<String, ShizukuPermission> permissions;

  factory ShizukuSnapshot.fromMap(Object? value) {
    final map = _exactMap(value, const {
      'schemaVersion',
      'state',
      'binderAlive',
      'permissionGranted',
      'managerInstalled',
      'backendUid',
      'backendVersion',
      'permissions'
    });
    final state = map['state'];
    if (map['schemaVersion'] is! int ||
        map['schemaVersion'] != 1 ||
        !const {
          'notInstalled',
          'notRunning',
          'permissionRequired',
          'ready',
          'unsupported',
          'error'
        }.contains(state) ||
        map['binderAlive'] is! bool ||
        map['permissionGranted'] is! bool ||
        map['managerInstalled'] is! bool ||
        !_optionalNonnegativeInt(map['backendUid']) ||
        !_optionalNonnegativeInt(map['backendVersion']) ||
        (state == 'ready' &&
            (map['binderAlive'] != true ||
                map['permissionGranted'] != true ||
                !const {0, 2000}.contains(map['backendUid']) ||
                map['backendVersion'] is! int ||
                (map['backendVersion'] as int) < 13))) {
      throw const FormatException('权限状态格式无效');
    }
    final raw = _exactMap(map['permissions'], shizukuCapabilities.toSet());
    final permissions = <String, ShizukuPermission>{};
    for (final key in shizukuCapabilities) {
      final entry = _exactMap(raw[key], const {'supported', 'granted'});
      if (entry['supported'] is! bool ||
          (entry['granted'] != null && entry['granted'] is! bool)) {
        throw const FormatException('权限状态格式无效');
      }
      permissions[key] = ShizukuPermission(
          entry['supported'] as bool, entry['granted'] as bool?);
    }
    return ShizukuSnapshot._(
        state as String,
        map['binderAlive'] as bool,
        map['permissionGranted'] as bool,
        map['managerInstalled'] as bool,
        map['backendUid'] as int?,
        map['backendVersion'] as int?,
        Map.unmodifiable(permissions));
  }
}

class ShizukuGrantResult {
  ShizukuGrantResult._(this.capability, this.outcome, this.snapshot);
  final String capability;
  final String outcome;
  final ShizukuSnapshot snapshot;
  factory ShizukuGrantResult.fromMap(Object? value, String expected) {
    final map = _exactMap(value, const {'capability', 'outcome', 'snapshot'});
    if (map['capability'] != expected ||
        !const {
          'alreadyGranted',
          'granted',
          'unconfirmed',
          'unsupported',
          'unavailable',
          'failed'
        }.contains(map['outcome'])) {
      throw const FormatException('未确认操作结果');
    }
    final snapshot = ShizukuSnapshot.fromMap(map['snapshot']);
    if (const {'granted', 'alreadyGranted'}.contains(map['outcome']) &&
        snapshot.permissions[expected]?.granted != true) {
      throw const FormatException('未确认权限已生效');
    }
    return ShizukuGrantResult._(expected, map['outcome'] as String, snapshot);
  }
}

class ShizukuApi {
  static const _channel = MethodChannel('fufujiii.shizuku.v1');
  Future<ShizukuSnapshot> getSnapshot() async => ShizukuSnapshot.fromMap(
      await _channel.invokeMethod<Object?>('getSnapshot'));
  Future<ShizukuSnapshot> requestPermission() async => ShizukuSnapshot.fromMap(
      await _channel.invokeMethod<Object?>('requestPermission'));
  Future<ShizukuGrantResult> grantPermission(String capability) async {
    if (!shizukuCapabilities.contains(capability)) {
      throw const FormatException('不支持此权限');
    }
    return ShizukuGrantResult.fromMap(
        await _channel.invokeMethod<Object?>(
            'grantPermission', {'capability': capability}),
        capability);
  }
}

bool _optionalNonnegativeInt(Object? value) =>
    value == null || (value is int && value >= 0);
Map<dynamic, dynamic> _exactMap(Object? value, Set<String> keys) {
  if (value is! Map ||
      value.length != keys.length ||
      !value.keys.every(keys.contains)) {
    throw const FormatException('权限状态格式无效');
  }
  return value;
}
