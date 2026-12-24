import 'package:flutter/services.dart';

/// Immutable status returned by `fufujiii.sandbox.v1` `getStatus`/`installRuntime`.
///
/// Native is the only source of truth; this type never infers readiness, and
/// [runtimeVersion]/[error] remain null unless native supplied a string.
class SandboxStatus {
  const SandboxStatus._({
    required this.schemaVersion,
    required this.state,
    required this.runtimeVersion,
    required this.error,
    required this.strongIsolation,
    required this.networkIsolation,
  });

  factory SandboxStatus.fromMap(Map<dynamic, dynamic> map) {
    _requireExactKeys(map, _keys);
    final schemaVersion = _requireInt(map, 'schemaVersion');
    if (schemaVersion != 1) {
      throw const FormatException('沙箱状态 schemaVersion 仅支持 1。');
    }
    return SandboxStatus._(
      schemaVersion: schemaVersion,
      state: _requireEnum(map, 'state', _states),
      runtimeVersion: _optionalString(map, 'runtimeVersion'),
      error: _optionalString(map, 'error'),
      strongIsolation: _requireFalse(map, 'strongIsolation'),
      networkIsolation: _requireFalse(map, 'networkIsolation'),
    );
  }

  static const Set<String> _states = {
    'notInstalled',
    'installing',
    'ready',
    'unsupported',
    'error',
  };

  static const Set<String> _keys = {
    'schemaVersion',
    'state',
    'runtimeVersion',
    'error',
    'strongIsolation',
    'networkIsolation',
  };

  final int schemaVersion;
  final String state;
  final String? runtimeVersion;
  final String? error;
  final bool strongIsolation;
  final bool networkIsolation;

  /// True only for a verified ready runtime; other states must not be read as success.
  bool get isReady => state == 'ready';

  Map<String, Object?> toMap() => {
    'schemaVersion': schemaVersion,
    'state': state,
    'runtimeVersion': runtimeVersion,
    'error': error,
    'strongIsolation': strongIsolation,
    'networkIsolation': networkIsolation,
  };
}

/// Immutable receipt returned by execution methods.
///
/// [exitCode] is preserved as reported, including null and nonzero codes.
/// Cancellation or timeout can still have a real observed process exit code;
/// neither state nor missing evidence is converted into a zero exit code.
class SandboxExecution {
  const SandboxExecution._({
    required this.schemaVersion,
    required this.executionId,
    required this.state,
    required this.exitCode,
    required this.output,
    required this.totalOutputBytes,
    required this.truncated,
    required this.startedAtMs,
    required this.finishedAtMs,
    required this.cleanup,
    required this.error,
  });

  factory SandboxExecution.fromMap(Map<dynamic, dynamic> map) {
    _requireExactKeys(map, _keys);
    final schemaVersion = _requireInt(map, 'schemaVersion');
    if (schemaVersion != 1) {
      throw const FormatException('沙箱执行回执 schemaVersion 仅支持 1。');
    }
    final state = _requireEnum(map, 'state', _states);
    final exitCode = _optionalInt(map, 'exitCode');
    final output = _requireString(map, 'output');
    if (!_isValidUtf16(output)) {
      throw const FormatException('沙箱执行输出不是合法 UTF-8 文本。');
    }
    final totalOutputBytes = _requireNonNegativeInt(map, 'totalOutputBytes');
    return SandboxExecution._(
      schemaVersion: schemaVersion,
      executionId: _requireString(map, 'executionId'),
      state: state,
      exitCode: exitCode,
      output: output,
      totalOutputBytes: totalOutputBytes,
      truncated: _requireBool(map, 'truncated'),
      startedAtMs: _optionalNonNegativeInt(map, 'startedAtMs'),
      finishedAtMs: _optionalNonNegativeInt(map, 'finishedAtMs'),
      cleanup: _requireEnum(map, 'cleanup', _cleanupStates),
      error: _optionalString(map, 'error'),
    );
  }

  static const Set<String> _states = {
    'queued',
    'starting',
    'running',
    'cancelling',
    'exited',
    'timedOut',
    'cancelled',
    'failed',
    'interrupted',
    'unknown',
  };

  static const Set<String> _cleanupStates = {'pending', 'complete', 'unknown'};

  static const Set<String> _keys = {
    'schemaVersion',
    'executionId',
    'state',
    'exitCode',
    'output',
    'totalOutputBytes',
    'truncated',
    'startedAtMs',
    'finishedAtMs',
    'cleanup',
    'error',
  };

  final int schemaVersion;
  final String executionId;
  final String state;
  final int? exitCode;
  final String output;
  final int totalOutputBytes;
  final bool truncated;
  final int? startedAtMs;
  final int? finishedAtMs;
  final String cleanup;
  final String? error;

  /// A terminal receipt can never return to a running state.
  bool get isTerminal => _terminalStates.contains(state);

  static const Set<String> _terminalStates = {
    'exited',
    'timedOut',
    'cancelled',
    'failed',
    'interrupted',
    'unknown',
  };

  Map<String, Object?> toMap() => {
    'schemaVersion': schemaVersion,
    'executionId': executionId,
    'state': state,
    'exitCode': exitCode,
    'output': output,
    'totalOutputBytes': totalOutputBytes,
    'truncated': truncated,
    'startedAtMs': startedAtMs,
    'finishedAtMs': finishedAtMs,
    'cleanup': cleanup,
    'error': error,
  };
}

/// Flutter client for `fufujiii.sandbox.v1`.
///
/// Session and execution IDs are host-generated UUIDs. They are never model
/// arguments. Every response is parsed strictly; null, malformed or
/// contradictory payloads throw instead of becoming a success fallback.
class SandboxApi {
  SandboxApi({MethodChannel? channel})
    : _channel = channel ?? const MethodChannel('fufujiii.sandbox.v1');

  final MethodChannel _channel;

  Future<SandboxStatus> getStatus() async => SandboxStatus.fromMap(
    await _invokeMap('getStatus') ??
        (throw const FormatException('原生沙箱接口未返回状态。')),
  );

  Future<SandboxStatus> installRuntime() async => SandboxStatus.fromMap(
    await _invokeMap('installRuntime') ??
        (throw const FormatException('原生沙箱接口未返回安装状态。')),
  );

  Future<SandboxExecution> startExecution({
    required String sessionId,
    required String executionId,
    required List<String> argv,
    String cwd = '.',
    int timeoutMs = 60000,
  }) async {
    _validateIdentity(sessionId, executionId);
    _validateArgv(argv);
    _validateCwd(cwd);
    if (timeoutMs < 1000 || timeoutMs > 300000) {
      throw ArgumentError.value(timeoutMs, 'timeoutMs', '超时须为 1000 到 300000 毫秒。');
    }
    final result = SandboxExecution.fromMap(
      await _invokeMap('startExecution', {
            'sessionId': sessionId,
            'executionId': executionId,
            'argv': List<String>.unmodifiable(argv),
            'cwd': cwd,
            'timeoutMs': timeoutMs,
          }) ??
          (throw const FormatException('原生沙箱接口未返回启动回执。')),
    );
    if (result.executionId != executionId) {
      throw const FormatException('原生沙箱回执与请求的执行 ID 不一致。');
    }
    return result;
  }

  Future<SandboxExecution> getExecution({
    required String sessionId,
    required String executionId,
  }) async {
    _validateIdentity(sessionId, executionId);
    final result = SandboxExecution.fromMap(
      await _invokeMap('getExecution', {
            'sessionId': sessionId,
            'executionId': executionId,
          }) ??
          (throw const FormatException('原生沙箱接口未返回执行回执。')),
    );
    if (result.executionId != executionId) {
      throw const FormatException('原生沙箱回执与请求的执行 ID 不一致。');
    }
    return result;
  }

  Future<SandboxExecution> cancelExecution({
    required String sessionId,
    required String executionId,
  }) async {
    _validateIdentity(sessionId, executionId);
    final result = SandboxExecution.fromMap(
      await _invokeMap('cancelExecution', {
            'sessionId': sessionId,
            'executionId': executionId,
          }) ??
          (throw const FormatException('原生沙箱接口未返回取消回执。')),
    );
    if (result.executionId != executionId) {
      throw const FormatException('原生沙箱回执与请求的执行 ID 不一致。');
    }
    return result;
  }

  Future<void> cancelSession(String sessionId) async {
    if (!_isUuid(sessionId)) {
      throw ArgumentError.value(sessionId, 'sessionId', '会话 ID 必须为 UUID。');
    }
    final result = await _channel.invokeMethod<Object?>(
      'cancelSession',
      {'sessionId': sessionId},
    );
    if (result != null) {
      throw const FormatException('cancelSession 必须返回 null。');
    }
  }

  Future<Map<dynamic, dynamic>?> _invokeMap(
    String method, [
    Map<String, Object?>? arguments,
  ]) async {
    final result = await _channel.invokeMethod<Object?>(method, arguments);
    if (result == null) return null;
    if (result is! Map) {
      throw const FormatException('原生沙箱接口返回值必须为 Map。');
    }
    return result;
  }
}

const int _maxArgvCount = 128;
const int _maxArgvUtf8Bytes = 8192;
const int _maxCwdLength = 512;

void _validateIdentity(String sessionId, String executionId) {
  if (!_isUuid(sessionId)) {
    throw ArgumentError.value(sessionId, 'sessionId', '会话 ID 必须为 UUID。');
  }
  if (!_isUuid(executionId)) {
    throw ArgumentError.value(executionId, 'executionId', '执行 ID 必须为 UUID。');
  }
}

void _validateArgv(List<String> argv) {
  if (argv.isEmpty || argv.length > _maxArgvCount) {
    throw ArgumentError.value(argv.length, 'argv', 'argv 须为 1 到 128 项。');
  }
  var totalBytes = 0;
  for (final argument in argv) {
    if (!_isValidUtf16(argument) || argument.contains('\u0000')) {
      throw ArgumentError.value(argument, 'argv', 'argv 须为合法 UTF-8 且不能包含 NUL。');
    }
    totalBytes += _utf8Length(argument);
  }
  if (totalBytes > _maxArgvUtf8Bytes) {
    throw ArgumentError.value(totalBytes, 'argv', 'argv UTF-8 总量不能超过 8192 字节。');
  }
}

void _validateCwd(String cwd) {
  if (cwd.isEmpty || cwd.length > _maxCwdLength) {
    throw ArgumentError.value(cwd, 'cwd', 'cwd 长度须为 1 到 512。');
  }
  if (!_isValidUtf16(cwd) || cwd.contains('\u0000')) {
    throw ArgumentError.value(cwd, 'cwd', 'cwd 须为合法 UTF-8 且不能包含 NUL。');
  }
  if (cwd.codeUnitAt(0) == 0x2f ||
      cwd.contains('\\') ||
      cwd.contains(':') ||
      cwd.split('/').contains('..')) {
    throw ArgumentError.value(cwd, 'cwd', 'cwd 须为无上溯的 POSIX 相对路径。');
  }
}

bool _isUuid(String value) => value.length == 36 && RegExp(
  r'^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$',
).hasMatch(value);

void _requireExactKeys(Map<dynamic, dynamic> map, Set<String> expected) {
  for (final key in map.keys) {
    if (key is! String || !expected.contains(key)) {
      throw FormatException('原生沙箱回执包含未知字段：$key');
    }
  }
  for (final key in expected) {
    if (!map.containsKey(key)) {
      throw FormatException('原生沙箱回执缺少字段：$key');
    }
  }
}

int _requireInt(Map<dynamic, dynamic> map, String key) {
  final value = map[key];
  if (value is int) return value;
  if (value is double && value.isFinite && value == value.truncateToDouble()) {
    throw FormatException('沙箱字段 $key 必须以整数传输，不能使用浮点数。');
  }
  throw FormatException('沙箱字段 $key 必须为整数。');
}

int _requireNonNegativeInt(Map<dynamic, dynamic> map, String key) {
  final value = _requireInt(map, key);
  if (value < 0) {
    throw FormatException('沙箱字段 $key 不能为负数。');
  }
  return value;
}

int? _optionalInt(Map<dynamic, dynamic> map, String key) {
  final value = map[key];
  if (value == null) return null;
  return _requireInt(map, key);
}

int? _optionalNonNegativeInt(Map<dynamic, dynamic> map, String key) {
  final value = _optionalInt(map, key);
  if (value != null && value < 0) {
    throw FormatException('沙箱字段 $key 不能为负数。');
  }
  return value;
}

String _requireString(Map<dynamic, dynamic> map, String key) {
  final value = map[key];
  if (value is String) return value;
  throw FormatException('沙箱字段 $key 必须为字符串。');
}

String? _optionalString(Map<dynamic, dynamic> map, String key) {
  final value = map[key];
  if (value == null) return null;
  if (value is String) return value;
  throw FormatException('沙箱字段 $key 必须为字符串或 null。');
}

bool _requireBool(Map<dynamic, dynamic> map, String key) {
  final value = map[key];
  if (value is bool) return value;
  throw FormatException('沙箱字段 $key 必须为布尔值。');
}

bool _requireFalse(Map<dynamic, dynamic> map, String key) {
  if (_requireBool(map, key)) {
    throw FormatException('v1 契约要求沙箱字段 $key 为 false。');
  }
  return false;
}

String _requireEnum(Map<dynamic, dynamic> map, String key, Set<String> allowed) {
  final value = _requireString(map, key);
  if (!allowed.contains(value)) {
    throw FormatException('沙箱字段 $key 取值未知：$value');
  }
  return value;
}

bool _isValidUtf16(String value) {
  for (var i = 0; i < value.length; i++) {
    final unit = value.codeUnitAt(i);
    if (unit >= 0xD800 && unit <= 0xDBFF) {
      if (i + 1 >= value.length) return false;
      final next = value.codeUnitAt(i + 1);
      if (next < 0xDC00 || next > 0xDFFF) return false;
      i++;
    } else if (unit >= 0xDC00 && unit <= 0xDFFF) {
      return false;
    }
  }
  return true;
}

int _utf8Length(String value) {
  var length = 0;
  for (final rune in value.runes) {
    if (rune <= 0x7F) {
      length += 1;
    } else if (rune <= 0x7FF) {
      length += 2;
    } else if (rune <= 0xFFFF) {
      length += 3;
    } else {
      length += 4;
    }
  }
  return length;
}
