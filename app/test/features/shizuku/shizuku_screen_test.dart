import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/shizuku/shizuku_api.dart';
import 'package:mindful/features/shizuku/shizuku_screen.dart';

/// Injectable fake — no channel, no device, no permission writes.
class FakeShizukuApi extends ShizukuApi {
  Map<String, Object?> snapshotMap = _snapshot(state: 'notRunning');
  Object? snapshotError;
  Map<String, Object?> requestMap = _snapshot(state: 'permissionRequired');
  Object? requestError;
  Map<String, Object?> grantMap = _grant('notifications', 'granted');
  Object? grantError;
  int getCalls = 0;
  int requestCalls = 0;
  int grantCalls = 0;
  Completer<void>? getGate;
  Completer<void>? requestGate;

  @override
  Future<ShizukuSnapshot> getSnapshot() async {
    getCalls++;
    await getGate?.future;
    if (snapshotError != null) throw snapshotError!;
    return ShizukuSnapshot.fromMap(snapshotMap);
  }

  @override
  Future<ShizukuSnapshot> requestPermission() async {
    requestCalls++;
    await requestGate?.future;
    if (requestError != null) throw requestError!;
    return ShizukuSnapshot.fromMap(requestMap);
  }

  @override
  Future<ShizukuGrantResult> grantPermission(String capability) async {
    grantCalls++;
    if (grantError != null) throw grantError!;
    return ShizukuGrantResult.fromMap(grantMap, capability);
  }
}

Map<String, Object?> _perm(bool supported, bool? granted) =>
    {'supported': supported, 'granted': granted};

Map<String, Object?> _snapshot({
  required String state,
  bool binderAlive = true,
  bool permissionGranted = true,
  int? backendUid = 2000,
  int? backendVersion = 13,
  Map<String, Object?>? permissions,
}) => {
      'schemaVersion': 1,
      'state': state,
      'binderAlive': binderAlive,
      'permissionGranted': permissionGranted,
      'managerInstalled': true,
      'backendUid': backendUid,
      'backendVersion': backendVersion,
      'permissions': permissions ??
          {
            'notifications': _perm(true, false),
            'usageAccess': _perm(true, false),
            'overlay': _perm(true, false),
            'exactAlarms': _perm(true, false),
          },
    };

Map<String, Object?> _grant(String capability, String outcome,
        {Map<String, Object?>? snapshot}) =>
    {
      'capability': capability,
      'outcome': outcome,
      'snapshot': snapshot ?? _snapshot(state: 'ready', permissions: {
        'notifications': _perm(true, true),
        'usageAccess': _perm(true, false),
        'overlay': _perm(true, false),
        'exactAlarms': _perm(true, false),
      }),
    };

/// Drives enough frames for the entrance animation + async settle without
/// hanging pumpAndSettle on the always-on flutter_animate timeline.
/// The entrance timeline is delay(100ms) + index*interval(100ms) +
/// FadeEffect(1000ms); with ~15 slivers the last one lands around 2.6s.
/// 80 frames x 40ms = 3.2s of fake time, which clears every pending
/// animation timer left by flutter_animate.
Future<void> _settle(WidgetTester tester, [int frames = 80]) async {
  for (var i = 0; i < frames; i++) {
    await tester.pump(const Duration(milliseconds: 40));
  }
}

Future<void> show(WidgetTester tester, FakeShizukuApi api,
    {FutureOr<void> Function()? onSettings}) async {
  tester.view.physicalSize = const Size(1000, 2200);
  tester.view.devicePixelRatio = 1;
  addTearDown(tester.view.resetPhysicalSize);
  addTearDown(tester.view.resetDevicePixelRatio);
  await tester.pumpWidget(
    ProviderScope(
      child: MaterialApp(
        home: ShizukuScreen(api: api, onOpenSystemSettings: onSettings),
      ),
    ),
  );
  await _settle(tester);
}

final _error = find.byKey(const Key('shizuku-error'));
final _authorize = find.text('授权 FuFuJiii 使用 Shizuku');
final _refresh = find.byTooltip('刷新状态');

void main() {
  testWidgets('shows real snapshot state and unsupported keeps grant off',
      (tester) async {
    final api = FakeShizukuApi()
      ..snapshotMap = _snapshot(state: 'ready', permissions: {
        'notifications': _perm(true, false),
        'usageAccess': _perm(true, false),
        'overlay': _perm(false, null),
        'exactAlarms': _perm(true, null),
      });
    await show(tester, api);
    expect(find.text('Shizuku 已连接并授权'), findsOneWidget);
    // supported=false no longer masks grant; it adds an accurate path note.
    expect(
        find.text('无需或无法通过 Shizuku 授予，请使用系统设置核对'), findsOneWidget);
    expect(find.textContaining('当前系统不支持此权限项'), findsNothing);
    expect(find.text('未开启'), findsNWidgets(2));
    // overlay granted==null + exactAlarms granted==null → two unknown states.
    expect(find.text('状态未确认'), findsNWidgets(2));
  });

  testWidgets(
      'supported=false shows real grant state plus path note; settings still works',
      (tester) async {
    var opens = 0;
    // API<33 notifications: supported=false from Shizuku path but the actual
    // grant can be true — the granted state must not be masked.
    final api = FakeShizukuApi()
      ..snapshotMap = _snapshot(state: 'ready', permissions: {
        'notifications': _perm(false, true),
        'usageAccess': _perm(false, null),
        'overlay': _perm(true, false),
        'exactAlarms': _perm(true, false),
      });
    await show(tester, api, onSettings: () => opens++);
    // Real grant state is shown independently, not covered by "unsupported".
    expect(find.text('已开启'), findsOneWidget);
    expect(find.text('状态未确认'), findsOneWidget);
    expect(find.text('未开启'), findsNWidgets(2));
    // The path note is accurate: it says the Shizuku grant path cannot be
    // used — never claims the Android feature itself is unsupported.
    expect(
      find.text('无需或无法通过 Shizuku 授予，请使用系统设置核对'),
      findsNWidgets(2),
    );
    expect(find.textContaining('当前系统不支持此权限项'), findsNothing);
    expect(find.textContaining('当前系统不支持'), findsNothing);
    // System settings entry remains reachable while unsupported items exist.
    await tester.ensureVisible(find.text('系统权限设置'));
    await tester.tap(find.text('系统权限设置'));
    await _settle(tester);
    expect(opens, 1);
  });

  testWidgets('stale request from replaced api cannot overwrite new snapshot',
      (tester) async {
    final oldApi = FakeShizukuApi()
      ..snapshotMap = _snapshot(state: 'permissionRequired', permissionGranted: false)
      ..requestGate = Completer<void>();
    final newApi = FakeShizukuApi()
      ..snapshotMap = _snapshot(state: 'ready');
    tester.view.physicalSize = const Size(1000, 2200);
    tester.view.devicePixelRatio = 1;
    addTearDown(tester.view.resetPhysicalSize);
    addTearDown(tester.view.resetDevicePixelRatio);
    await tester.pumpWidget(
      ProviderScope(child: MaterialApp(home: ShizukuScreen(api: oldApi))),
    );
    await _settle(tester);
    await tester.tap(_authorize); // in-flight on the old api
    await tester.pump();
    await tester.pumpWidget(
      ProviderScope(child: MaterialApp(home: ShizukuScreen(api: newApi))),
    );
    await _settle(tester);
    // Old api's late authorize result lands after the swap and must be dropped.
    oldApi.requestGate!.complete();
    await _settle(tester);
    expect(find.text('Shizuku 已连接并授权'), findsOneWidget);
    expect(find.text('等待你授权 FuFuJiii'), findsNothing);
    expect(tester.takeException(), isNull);
  });

  testWidgets('load error shows safe message; refresh re-reads and clears',
      (tester) async {
    final api = FakeShizukuApi()..snapshotError = StateError('boom');
    await show(tester, api);
    expect(_error, findsOneWidget);
    expect(find.textContaining('未能确认操作结果'), findsOneWidget);
    api.snapshotError = null;
    api.snapshotMap = _snapshot(state: 'ready');
    await tester.tap(_refresh);
    await _settle(tester);
    expect(find.text('Shizuku 已连接并授权'), findsOneWidget);
    expect(_error, findsNothing);
  });

  testWidgets('authorize is busy-guarded and not re-enterable',
      (tester) async {
    final api = FakeShizukuApi()
      ..snapshotMap = _snapshot(state: 'permissionRequired', permissionGranted: false)
      ..requestGate = Completer<void>();
    await show(tester, api);
    await tester.tap(_authorize);
    await tester.pump();
    await tester.tap(_authorize, warnIfMissed: false);
    await tester.pump();
    expect(api.requestCalls, 1);
    api.requestGate!.complete();
    await _settle(tester);
  });

  testWidgets('late authorize result after dispose is ignored', (tester) async {
    final api = FakeShizukuApi()
      ..snapshotMap = _snapshot(state: 'permissionRequired', permissionGranted: false)
      ..requestGate = Completer<void>();
    await show(tester, api);
    await tester.tap(_authorize);
    await tester.pump();
    await tester.pumpWidget(const SizedBox()); // unmount
    api.requestGate!.complete();
    await tester.pump();
    expect(tester.takeException(), isNull);
  });

  testWidgets('system settings entry is reachable and busy-safe',
      (tester) async {
    var opens = 0;
    final api = FakeShizukuApi()..snapshotMap = _snapshot(state: 'ready');
    await show(tester, api, onSettings: () => opens++);
    await tester.ensureVisible(find.text('系统权限设置'));
    await tester.tap(find.text('系统权限设置'));
    await _settle(tester);
    expect(opens, 1);
  });
}
