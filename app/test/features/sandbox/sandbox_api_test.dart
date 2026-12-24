import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/sandbox/sandbox_api.dart';

const String sessionId = '11111111-2222-4333-8444-555555555555';
const String executionId = 'aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee';

Map<String, Object?> statusMap({
  Object? schemaVersion = 1,
  Object? state = 'ready',
  Object? runtimeVersion = 'runtime-1',
  Object? error,
  Object? strongIsolation = false,
  Object? networkIsolation = false,
}) => {
  'schemaVersion': schemaVersion,
  'state': state,
  'runtimeVersion': runtimeVersion,
  'error': error,
  'strongIsolation': strongIsolation,
  'networkIsolation': networkIsolation,
};

Map<String, Object?> executionMap({
  Object? schemaVersion = 1,
  Object? id = executionId,
  Object? state = 'exited',
  Object? exitCode = 0,
  Object? output = 'hello\n',
  Object? totalOutputBytes = 6,
  Object? truncated = false,
  Object? startedAtMs = 1000,
  Object? finishedAtMs = 1200,
  Object? cleanup = 'complete',
  Object? error,
}) => {
  'schemaVersion': schemaVersion,
  'executionId': id,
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

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();
  const channel = MethodChannel('fufujiii.sandbox.v1');
  final messenger =
      TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger;
  tearDown(() => messenger.setMockMethodCallHandler(channel, null));

  test('getStatus uses the contract channel and parses every field', () async {
    final calls = <MethodCall>[];
    messenger.setMockMethodCallHandler(channel, (call) async {
      calls.add(call);
      return statusMap(error: 'runtime probe failed');
    });

    final status = await SandboxApi().getStatus();

    expect(calls.single.method, 'getStatus');
    expect(calls.single.arguments, isNull);
    expect(status.schemaVersion, 1);
    expect(status.state, 'ready');
    expect(status.runtimeVersion, 'runtime-1');
    expect(status.error, 'runtime probe failed');
    expect(status.strongIsolation, isFalse);
    expect(status.networkIsolation, isFalse);
    expect(status.isReady, isTrue);
    expect(status.toMap(), {
      'schemaVersion': 1,
      'state': 'ready',
      'runtimeVersion': 'runtime-1',
      'error': 'runtime probe failed',
      'strongIsolation': false,
      'networkIsolation': false,
    });
  });

  test('installRuntime returns status and notInstalled is not ready', () async {
    messenger.setMockMethodCallHandler(
      channel,
      (call) async => call.method == 'installRuntime'
          ? statusMap(state: 'notInstalled', runtimeVersion: null)
          : throw PlatformException(code: 'unexpected', message: 'wrong method'),
    );

    final status = await SandboxApi().installRuntime();

    expect(status.state, 'notInstalled');
    expect(status.runtimeVersion, isNull);
    expect(status.isReady, isFalse);
    expect(status.toMap()['runtimeVersion'], isNull);
  });

  test('startExecution sends exact arguments and returns the receipt', () async {
    final calls = <MethodCall>[];
    messenger.setMockMethodCallHandler(channel, (call) async {
      calls.add(call);
      return executionMap(
        output: '你好\n',
        totalOutputBytes: 7,
        exitCode: null,
        state: 'timedOut',
        cleanup: 'unknown',
        error: 'timeout',
      );
    });

    final result = await SandboxApi().startExecution(
      sessionId: sessionId,
      executionId: executionId,
      argv: const ['/bin/sh', '-c', 'echo hi'],
    );

    final call = calls.single;
    expect(call.method, 'startExecution');
    expect(call.arguments, {
      'sessionId': sessionId,
      'executionId': executionId,
      'argv': ['/bin/sh', '-c', 'echo hi'],
      'cwd': '.',
      'timeoutMs': 60000,
    });
    expect(result.executionId, executionId);
    expect(result.state, 'timedOut');
    expect(result.exitCode, isNull);
    expect(result.output, '你好\n');
    expect(result.totalOutputBytes, 7);
    expect(result.cleanup, 'unknown');
    expect(result.isTerminal, isTrue);
  });

  test('getExecution and cancelExecution send named identity maps', () async {
    final calls = <MethodCall>[];
    messenger.setMockMethodCallHandler(channel, (call) async {
      calls.add(call);
      final arguments = call.arguments as Map;
      return executionMap(
        id: arguments['executionId'],
        state: call.method == 'cancelExecution' ? 'cancelled' : 'running',
        exitCode: null,
        startedAtMs: 1000,
        finishedAtMs: call.method == 'cancelExecution' ? 1100 : null,
        cleanup: 'pending',
      );
    });
    final api = SandboxApi();

    final running = await api.getExecution(
      sessionId: sessionId,
      executionId: executionId,
    );
    final cancelled = await api.cancelExecution(
      sessionId: sessionId,
      executionId: executionId,
    );

    expect(calls.map((call) => call.method), [
      'getExecution',
      'cancelExecution',
    ]);
    expect(calls.first.arguments, {
      'sessionId': sessionId,
      'executionId': executionId,
    });
    expect(calls.last.arguments, {
      'sessionId': sessionId,
      'executionId': executionId,
    });
    expect(running.isTerminal, isFalse);
    expect(cancelled.state, 'cancelled');
    expect(cancelled.isTerminal, isTrue);
  });

  test('cancelSession requires a null result and sends only the session', () async {
    final calls = <MethodCall>[];
    messenger.setMockMethodCallHandler(channel, (call) async {
      calls.add(call);
      return null;
    });
    await SandboxApi().cancelSession(sessionId);

    expect(calls.single.method, 'cancelSession');
    expect(calls.single.arguments, {'sessionId': sessionId});

    messenger.setMockMethodCallHandler(channel, (_) async => 'unexpected');
    await expectLater(
      SandboxApi().cancelSession(sessionId),
      throwsFormatException,
    );
  });

  test('null or non-map native responses are failures, never fallback success', () async {
    for (final response in <Object?>[null, [], 'ready', 1]) {
      messenger.setMockMethodCallHandler(channel, (_) async => response);
      final api = SandboxApi();
      await expectLater(api.getStatus(), throwsFormatException);
      await expectLater(api.installRuntime(), throwsFormatException);
      await expectLater(
        api.startExecution(
          sessionId: sessionId,
          executionId: executionId,
          argv: const ['true'],
        ),
        throwsFormatException,
      );
      await expectLater(
        api.getExecution(sessionId: sessionId, executionId: executionId),
        throwsFormatException,
      );
      await expectLater(
        api.cancelExecution(sessionId: sessionId, executionId: executionId),
        throwsFormatException,
      );
    }
  });

  test('status rejects unknown, missing, extra, wrongly typed or unsupported fields', () async {
    final invalid = <Map<String, Object?>>[
      statusMap(state: 'running'),
      statusMap(schemaVersion: 2),
      statusMap(schemaVersion: 1.0),
      statusMap(runtimeVersion: 7),
      statusMap(error: false),
      statusMap(strongIsolation: true),
      statusMap(networkIsolation: true),
      statusMap(strongIsolation: 'false'),
      {...statusMap()}..remove('runtimeVersion'),
      {...statusMap(), 'unknownKey': 'x'},
    ];
    for (final map in invalid) {
      messenger.setMockMethodCallHandler(channel, (_) async => map);
      await expectLater(SandboxApi().getStatus(), throwsFormatException);
    }
  });

  test('execution rejects unknown states, bad cleanup, bad output and byte counts', () async {
    final invalid = <Map<String, Object?>>[
      executionMap(state: 'done'),
      executionMap(cleanup: 'partial'),
      executionMap(output: 42),
      executionMap(totalOutputBytes: -1),
      executionMap(exitCode: 0.0),
      executionMap(exitCode: '0'),
      executionMap(startedAtMs: -5),
      executionMap(finishedAtMs: 1.5),
      executionMap(truncated: 0),
      executionMap(id: 5),
      executionMap(error: 1),
      {...executionMap()}..remove('cleanup'),
      {...executionMap(), 'extra': null},
    ];
    for (final map in invalid) {
      messenger.setMockMethodCallHandler(channel, (_) async => map);
      await expectLater(
        SandboxApi().getExecution(
          sessionId: sessionId,
          executionId: executionId,
        ),
        throwsFormatException,
      );
    }
  });

  test('unpaired UTF-16 surrogates cannot masquerade as UTF-8 output', () {
    for (final output in [
      String.fromCharCode(0xD800),
      String.fromCharCode(0xDC00),
      '${String.fromCharCode(0xD800)}x',
    ]) {
      // Test before the codec, which may replace malformed string code units.
      expect(
        () => SandboxExecution.fromMap(executionMap(output: output)),
        throwsFormatException,
      );
    }
  });

  test('receipt must belong to the requested execution', () async {
    messenger.setMockMethodCallHandler(
      channel,
      (_) async => executionMap(id: '99999999-9999-4999-8999-999999999999'),
    );
    final api = SandboxApi();
    await expectLater(
      api.getExecution(sessionId: sessionId, executionId: executionId),
      throwsFormatException,
    );
    await expectLater(
      api.startExecution(
        sessionId: sessionId,
        executionId: executionId,
        argv: const ['true'],
      ),
      throwsFormatException,
    );
  });

  test('isTerminal only covers final receipt states', () {
    const terminal = {
      'exited',
      'timedOut',
      'cancelled',
      'failed',
      'interrupted',
      'unknown',
    };
    const nonTerminal = {'queued', 'starting', 'running', 'cancelling'};
    for (final state in terminal) {
      expect(
        SandboxExecution.fromMap(executionMap(state: state)).isTerminal,
        isTrue,
        reason: state,
      );
    }
    for (final state in nonTerminal) {
      expect(
        SandboxExecution.fromMap(
          executionMap(state: state, exitCode: null, finishedAtMs: null),
        ).isTerminal,
        isFalse,
        reason: state,
      );
    }
  });

  test('invalid host input is rejected before the channel is invoked', () async {
    var calls = 0;
    messenger.setMockMethodCallHandler(channel, (_) async {
      calls++;
      return executionMap();
    });
    final api = SandboxApi();

    for (final invalid in ['', 'oops', '$sessionId\n', '1111-2222']) {
      await expectLater(
        api.startExecution(
          sessionId: invalid,
          executionId: executionId,
          argv: const ['true'],
        ),
        throwsArgumentError,
      );
      await expectLater(
        api.getExecution(sessionId: sessionId, executionId: invalid),
        throwsArgumentError,
      );
      await expectLater(
        api.cancelExecution(sessionId: invalid, executionId: executionId),
        throwsArgumentError,
      );
      await expectLater(api.cancelSession(invalid), throwsArgumentError);
    }

    for (final argv in <List<String>>[
      [],
      ['a\u0000b'],
      ['a${String.fromCharCode(0xDC00)}b'],
      List<String>.filled(129, 'x'),
      ['中' * 3000, '中' * 3000],
    ]) {
      await expectLater(
        api.startExecution(
          sessionId: sessionId,
          executionId: executionId,
          argv: argv,
        ),
        throwsArgumentError,
      );
    }

    for (final cwd in [
      '',
      '/workspace',
      'a\\b',
      'C:/workspace',
      '../workspace',
      'a/../b',
      'a/..',
      'a\u0000b',
      String.fromCharCode(0xD800),
      'x' * 513,
    ]) {
      await expectLater(
        api.startExecution(
          sessionId: sessionId,
          executionId: executionId,
          argv: const ['true'],
          cwd: cwd,
        ),
        throwsArgumentError,
      );
    }

    for (final timeoutMs in [999, 300001]) {
      await expectLater(
        api.startExecution(
          sessionId: sessionId,
          executionId: executionId,
          argv: const ['true'],
          timeoutMs: timeoutMs,
        ),
        throwsArgumentError,
      );
    }

    expect(calls, 0);
  });

  test('injected channel preserves native failures and actual exit codes', () async {
    const injected = MethodChannel('sandbox.test.injected');
    addTearDown(() => messenger.setMockMethodCallHandler(injected, null));
    messenger.setMockMethodCallHandler(injected, (_) async {
      throw PlatformException(code: 'runtime_unavailable', message: 'missing');
    });
    final api = SandboxApi(channel: injected);
    await expectLater(
      api.installRuntime(),
      throwsA(isA<PlatformException>().having(
        (error) => error.code,
        'code',
        'runtime_unavailable',
      )),
    );
    for (final code in <int?>[null, 0, 7, -1]) {
      messenger.setMockMethodCallHandler(
        injected,
        (_) async => executionMap(exitCode: code),
      );
      final receipt = await api.getExecution(
        sessionId: sessionId,
        executionId: executionId,
      );
      expect(receipt.exitCode, code);
      expect(SandboxExecution.fromMap(receipt.toMap()).toMap(), receipt.toMap());
    }
  });

  test('UTF-8 argv boundary and explicit options are preserved', () async {
    final calls = <MethodCall>[];
    messenger.setMockMethodCallHandler(channel, (call) async {
      calls.add(call);
      return executionMap();
    });
    final api = SandboxApi();
    final text = '\u{1F600}' * 2048;
    await api.startExecution(
      sessionId: sessionId,
      executionId: executionId,
      argv: [text],
      cwd: 'scripts/subdir',
      timeoutMs: 300000,
    );
    expect(calls.single.arguments, {
      'sessionId': sessionId,
      'executionId': executionId,
      'argv': [text],
      'cwd': 'scripts/subdir',
      'timeoutMs': 300000,
    });
    await expectLater(
      api.startExecution(
        sessionId: sessionId,
        executionId: executionId,
        argv: ['${text}x'],
      ),
      throwsArgumentError,
    );
    expect(calls, hasLength(1));
  });

  test('models are immutable snapshots and toMap cannot alias them', () async {
    messenger.setMockMethodCallHandler(channel, (_) async => statusMap());
    final status = await SandboxApi().getStatus();
    final map = status.toMap();
    map['state'] = 'error';
    map['strongIsolation'] = true;

    expect(status.state, 'ready');
    expect(status.strongIsolation, isFalse);
    expect(status.toMap()['state'], 'ready');

    messenger.setMockMethodCallHandler(channel, (_) async => executionMap());
    final execution = await SandboxApi().getExecution(
      sessionId: sessionId,
      executionId: executionId,
    );
    final receipt = execution.toMap();
    receipt['output'] = 'tampered';
    receipt['exitCode'] = 9;

    expect(execution.output, 'hello\n');
    expect(execution.exitCode, 0);
    expect(execution.toMap()['output'], 'hello\n');
  });
}
