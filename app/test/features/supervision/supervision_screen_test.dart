import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/supervision/supervision_api.dart';
import 'package:mindful/features/supervision/supervision_screen.dart';

class _FakeSupervisionApi extends SupervisionApi {
  @override
  Future<SupervisionSnapshot> getSnapshot() async => _emptySnapshot;

  @override
  Future<SupervisionSnapshot> saveRules(List<SupervisionRule> rules) async {
    throw PlatformException(code: 'save_failed', message: '保存失败');
  }
}

class _RaceSupervisionApi extends SupervisionApi {
  _RaceSupervisionApi(this.reads);

  final List<Future<SupervisionSnapshot> Function()> reads;
  int readCount = 0;

  @override
  Future<SupervisionSnapshot> getSnapshot() => reads[readCount++]();

  @override
  Future<SupervisionSnapshot> setEnabled(bool enabled) async =>
      _snapshot(enabled: enabled, observedPackage: 'write-result');
}

class _FeedbackSupervisionApi extends SupervisionApi {
  _FeedbackSupervisionApi(this.snapshot);

  SupervisionSnapshot snapshot;
  final calls = <Map<String, Object?>>[];
  bool failFeedback = false;
  Completer<void>? feedbackGate;

  @override
  Future<SupervisionSnapshot> getSnapshot() async => snapshot;

  @override
  Future<SupervisionSnapshot> applyFeedback({
    required String operationId,
    required String ruleId,
    required String ruleVersion,
    required String action,
    int? minutes,
  }) async {
    calls.add({
      'operationId': operationId,
      'ruleId': ruleId,
      'ruleVersion': ruleVersion,
      'action': action,
      if (minutes != null) 'minutes': minutes,
    });
    if (failFeedback) {
      throw PlatformException(code: 'feedback_failed', message: '反馈保存失败');
    }
    await feedbackGate?.future;

    final ruleState = snapshot.ruleStates.single;
    final now = DateTime.now().millisecondsSinceEpoch;
    final untilMs = minutes == null
        ? null
        : (now + minutes * 60000)
            .clamp(0, snapshot.rules.single.endsAtMs)
            .toInt();
    final updatedState = SupervisionRuleState(
      ruleId: ruleState.ruleId,
      ruleVersion: ruleState.ruleVersion,
      suppressedUntilMs: switch (action) {
        'snooze' || 'allow' => untilMs,
        _ => null,
      },
      completed: action == 'complete',
    );
    final feedback = SupervisionFeedback(
      operationId: operationId,
      ruleId: ruleId,
      ruleVersion: ruleVersion,
      action: action,
      atMs: now,
      untilMs: untilMs,
    );
    snapshot = SupervisionSnapshot(
      schemaVersion: snapshot.schemaVersion,
      enabled: snapshot.enabled,
      rules: snapshot.rules,
      events: snapshot.events,
      usageAccess: snapshot.usageAccess,
      notificationsAllowed: snapshot.notificationsAllowed,
      serviceRunning: snapshot.serviceRunning,
      lastObservedPackage: snapshot.lastObservedPackage,
      lastObservedAtMs: snapshot.lastObservedAtMs,
      ruleStates: [updatedState],
      feedback: [feedback, ...snapshot.feedback],
    );
    return snapshot;
  }
}

const _emptySnapshot = SupervisionSnapshot(
  schemaVersion: 1,
  enabled: false,
  rules: [],
  events: [],
  usageAccess: false,
  notificationsAllowed: false,
  serviceRunning: false,
  lastObservedPackage: null,
  lastObservedAtMs: null,
);

SupervisionSnapshot _snapshot({
  bool enabled = false,
  String? observedPackage,
}) =>
    SupervisionSnapshot(
      schemaVersion: 1,
      enabled: enabled,
      rules: const [],
      events: const [],
      usageAccess: true,
      notificationsAllowed: true,
      serviceRunning: false,
      lastObservedPackage: observedPackage,
      lastObservedAtMs: null,
    );

SupervisionRule _feedbackRule({String kind = 'task'}) {
  final now = DateTime.now().millisecondsSinceEpoch;
  return SupervisionRule(
    id: 'feedback-rule',
    title: kind == 'task' ? 'Study block' : 'Avoid games',
    kind: kind,
    packageName: kind == 'task' ? '' : 'com.example.game',
    startsAtMs: now - 3600000,
    endsAtMs: now + 3600000,
    enabled: true,
    cooldownMinutes: 10,
  );
}

SupervisionSnapshot _feedbackSnapshot({
  String kind = 'task',
  bool includeRuleState = true,
}) {
  final rule = _feedbackRule(kind: kind);
  return SupervisionSnapshot(
    schemaVersion: 1,
    enabled: false,
    rules: [rule],
    events: const [
      SupervisionEvent(
        id: 'event-1',
        ruleId: 'feedback-rule',
        atMs: 1000,
        title: 'Sent reminder',
        message: 'A real native reminder',
        packageName: '',
      ),
    ],
    usageAccess: true,
    notificationsAllowed: true,
    serviceRunning: false,
    lastObservedPackage: null,
    lastObservedAtMs: null,
    ruleStates: includeRuleState
        ? const [
            SupervisionRuleState(
              ruleId: 'feedback-rule',
              ruleVersion: '0c1c8bd3-6149-4993-8ee5-19d22ccbb521',
              suppressedUntilMs: null,
              completed: false,
            ),
          ]
        : const [],
  );
}

Future<void> _scrollRuleMenuIntoView(WidgetTester tester) async {
  await tester.drag(find.byType(ListView).first, const Offset(0, -360));
  await tester.pumpAndSettle();
  await tester.ensureVisible(find.byType(PopupMenuButton<String>));
}

SupervisionSnapshot _timelineSnapshot() {
  final base = _feedbackSnapshot();
  return SupervisionSnapshot(
    schemaVersion: base.schemaVersion,
    enabled: base.enabled,
    rules: base.rules,
    events: base.events,
    usageAccess: base.usageAccess,
    notificationsAllowed: base.notificationsAllowed,
    serviceRunning: base.serviceRunning,
    lastObservedPackage: base.lastObservedPackage,
    lastObservedAtMs: base.lastObservedAtMs,
    ruleStates: base.ruleStates,
    feedback: base.feedback,
    observations: const [
      SupervisionObservation(
        id: 'o1',
        sessionId: 's1',
        atMs: 1000,
        elapsedMs: 5000,
        kind: 'serviceStarted',
        packageName: null,
        reason: 'service_started',
      ),
      SupervisionObservation(
        id: 'o2',
        sessionId: 's1',
        atMs: 2000,
        elapsedMs: 10000,
        kind: 'foreground',
        packageName: 'com.example.game',
        reason: 'usage_event',
      ),
      SupervisionObservation(
        id: 'o3',
        sessionId: 's1',
        atMs: 3000,
        elapsedMs: 15000,
        kind: 'screenOff',
        packageName: null,
        reason: 'screen_off',
      ),
      SupervisionObservation(
        id: 'o4',
        sessionId: 's1',
        atMs: 4000,
        elapsedMs: 20000,
        kind: 'unknown',
        packageName: null,
        reason: 'keyguard_locked',
      ),
    ],
  );
}

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();

  testWidgets('failed save leaves the editor and entered title intact', (
    tester,
  ) async {
    final api = _FakeSupervisionApi();
    await tester.pumpWidget(MaterialApp(home: SupervisionScreen(api: api)));
    await tester.pumpAndSettle();
    await tester.tap(find.text('添加规则'));
    await tester.pumpAndSettle();

    await tester.enterText(find.byType(TextField).first, 'Keep this input');
    await tester.tap(find.text('保存'));
    await tester.pump();
    await tester.pump(const Duration(milliseconds: 400));

    expect(find.text('新建规则'), findsOneWidget);
    expect(find.text('Keep this input'), findsOneWidget);
    expect(find.text('保存失败'), findsOneWidget);
  });

  testWidgets('an older snapshot response cannot replace a newer read', (
    tester,
  ) async {
    final older = Completer<SupervisionSnapshot>();
    final newer = Completer<SupervisionSnapshot>();
    final api = _RaceSupervisionApi([() => older.future, () => newer.future]);
    await tester.pumpWidget(MaterialApp(home: SupervisionScreen(api: api)));
    await tester.pump();

    tester.binding.handleAppLifecycleStateChanged(AppLifecycleState.paused);
    tester.binding.handleAppLifecycleStateChanged(AppLifecycleState.resumed);
    await tester.pump();
    expect(api.readCount, 2);

    newer.complete(_snapshot(observedPackage: 'newer-read'));
    await tester.pump();
    await tester.pumpAndSettle();
    expect(find.text('newer-read'), findsOneWidget);

    older.complete(_snapshot(observedPackage: 'older-read'));
    await tester.pump();
    await tester.pumpAndSettle();
    expect(find.text('newer-read'), findsOneWidget);
    expect(find.text('older-read'), findsNothing);
    await tester.pumpWidget(const SizedBox.shrink());
  });

  testWidgets('a read started before a write cannot overwrite its result', (
    tester,
  ) async {
    final staleRead = Completer<SupervisionSnapshot>();
    final api = _RaceSupervisionApi([
      () async => _emptySnapshot,
      () => staleRead.future,
    ]);
    await tester.pumpWidget(MaterialApp(home: SupervisionScreen(api: api)));
    await tester.pumpAndSettle();

    await tester.pump(const Duration(seconds: 5));
    expect(api.readCount, 2);

    await tester.tap(find.byType(SwitchListTile).first);
    await tester.pumpAndSettle();
    expect(find.text('已开启配置，服务当前未运行'), findsOneWidget);

    staleRead.complete(_snapshot(observedPackage: 'stale-read'));
    await tester.pump();
    await tester.pumpAndSettle();
    expect(find.text('已开启配置，服务当前未运行'), findsOneWidget);
    expect(find.text('stale-read'), findsNothing);
    await tester.pumpWidget(const SizedBox.shrink());
  });

  testWidgets(
    'task feedback snoozes with ten minute default and records action',
    (tester) async {
      final api = _FeedbackSupervisionApi(_feedbackSnapshot());
      await tester.pumpWidget(MaterialApp(home: SupervisionScreen(api: api)));
      await tester.pumpAndSettle();
      await _scrollRuleMenuIntoView(tester);

      await tester.tap(find.byType(PopupMenuButton<String>));
      await tester.pumpAndSettle();
      await tester.tap(find.text('延期提醒'));
      await tester.pumpAndSettle();
      await tester.tap(find.text('10 分钟（默认）'));
      await tester.pumpAndSettle();

      expect(api.calls, hasLength(1));
      expect(api.calls.single['action'], 'snooze');
      expect(api.calls.single['minutes'], 10);
      expect(
        api.calls.single['ruleVersion'],
        '0c1c8bd3-6149-4993-8ee5-19d22ccbb521',
      );
      expect(
        api.calls.single['operationId'],
        matches(RegExp(r'^[0-9a-f-]{36}$')),
      );
      expect(find.textContaining('暂停至'), findsOneWidget);
      expect(find.text('延期提醒 · feedback-rule'), findsOneWidget);
      expect(find.text('Sent reminder'), findsOneWidget);
      expect(find.textContaining('A real native reminder'), findsOneWidget);
      expect(api.snapshot.enabled, isFalse);
    },
  );

  testWidgets('task can be completed and resumed', (tester) async {
    final api = _FeedbackSupervisionApi(_feedbackSnapshot());
    await tester.pumpWidget(MaterialApp(home: SupervisionScreen(api: api)));
    await tester.pumpAndSettle();
    await _scrollRuleMenuIntoView(tester);

    await tester.tap(find.byType(PopupMenuButton<String>));
    await tester.pumpAndSettle();
    await tester.tap(find.text('完成任务'));
    await tester.pumpAndSettle();
    expect(find.textContaining('任务已完成'), findsOneWidget);

    await tester.tap(find.byType(PopupMenuButton<String>));
    await tester.pumpAndSettle();
    await tester.tap(find.text('恢复提醒'));
    await tester.pumpAndSettle();

    expect(api.calls.map((call) => call['action']), ['complete', 'resume']);
    expect(find.textContaining('当前生效'), findsOneWidget);
  });

  testWidgets('avoid app supports temporary allow and resume', (tester) async {
    final api = _FeedbackSupervisionApi(_feedbackSnapshot(kind: 'avoidApp'));
    await tester.pumpWidget(MaterialApp(home: SupervisionScreen(api: api)));
    await tester.pumpAndSettle();
    await _scrollRuleMenuIntoView(tester);

    await tester.tap(find.byType(PopupMenuButton<String>));
    await tester.pumpAndSettle();
    await tester.tap(find.text('临时放行'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('10 分钟（默认）'));
    await tester.pumpAndSettle();
    expect(find.textContaining('暂停至'), findsOneWidget);

    await tester.tap(find.byType(PopupMenuButton<String>));
    await tester.pumpAndSettle();
    await tester.tap(find.text('恢复提醒'));
    await tester.pumpAndSettle();

    expect(api.calls.map((call) => call['action']), ['allow', 'resume']);
    expect(api.calls.first['minutes'], 10);
    expect(find.textContaining('当前生效'), findsOneWidget);
  });

  testWidgets('legacy snapshot without rule states hides versioned actions', (
    tester,
  ) async {
    final api = _FeedbackSupervisionApi(
      _feedbackSnapshot(includeRuleState: false),
    );
    await tester.pumpWidget(MaterialApp(home: SupervisionScreen(api: api)));
    await tester.pumpAndSettle();
    await _scrollRuleMenuIntoView(tester);
    expect(find.textContaining('等待原生状态'), findsOneWidget);

    await tester.tap(find.byType(PopupMenuButton<String>));
    await tester.pumpAndSettle();
    expect(find.text('完成任务'), findsNothing);
    expect(find.text('延期提醒'), findsNothing);
    await tester.tapAt(const Offset(20, 20));
    await tester.pumpAndSettle();
  });

  testWidgets('failed feedback preserves state and reports the error', (
    tester,
  ) async {
    final api = _FeedbackSupervisionApi(_feedbackSnapshot())
      ..failFeedback = true;
    await tester.pumpWidget(MaterialApp(home: SupervisionScreen(api: api)));
    await tester.pumpAndSettle();
    await _scrollRuleMenuIntoView(tester);
    await tester.tap(find.byType(PopupMenuButton<String>));
    await tester.pumpAndSettle();
    await tester.tap(find.text('完成任务'));
    await tester.pump();
    await tester.pump(const Duration(milliseconds: 400));

    expect(find.textContaining('当前生效'), findsOneWidget);
    expect(find.text('反馈保存失败'), findsOneWidget);
    expect(find.text('任务已完成'), findsNothing);
    expect(find.text('尚无反馈操作记录。'), findsOneWidget);
  });

  testWidgets('feedback busy state prevents duplicate operations', (
    tester,
  ) async {
    final api = _FeedbackSupervisionApi(_feedbackSnapshot())
      ..feedbackGate = Completer<void>();
    await tester.pumpWidget(MaterialApp(home: SupervisionScreen(api: api)));
    await tester.pumpAndSettle();
    await _scrollRuleMenuIntoView(tester);
    await tester.tap(find.byType(PopupMenuButton<String>));
    await tester.pumpAndSettle();
    await tester.tap(find.text('完成任务'));
    await tester.pump();

    expect(api.calls, hasLength(1));
    expect(
      tester
          .widget<PopupMenuButton<String>>(find.byType(PopupMenuButton<String>))
          .enabled,
      isFalse,
    );

    api.feedbackGate!.complete();
    await tester.pumpAndSettle();
    expect(api.snapshot.enabled, isFalse);
    expect(api.calls, hasLength(1));
  });

  testWidgets(
    'observation timeline shows kinds reasons and packages in Chinese',
    (tester) async {
      final api = _FeedbackSupervisionApi(_timelineSnapshot());
      await tester.pumpWidget(MaterialApp(home: SupervisionScreen(api: api)));
      await tester.pumpAndSettle();
      await tester.scrollUntilVisible(
        find.text('观察时间线'),
        400,
        scrollable: find.byType(Scrollable).first,
      );

      expect(
        find.textContaining('约每 5 秒抽样记录一次前台状态变化'),
        findsOneWidget,
      );
      expect(find.text('观察时间线'), findsOneWidget);
      expect(find.text('监督服务已启动'), findsOneWidget);
      expect(find.textContaining('前台应用 · com.example.game'), findsOneWidget);
      expect(find.textContaining('使用情况事件'), findsOneWidget);
      await tester.scrollUntilVisible(
        find.text('熄屏/锁屏'),
        200,
        scrollable: find.byType(Scrollable).first,
      );
      await tester.scrollUntilVisible(
        find.text('无法确定前台应用'),
        200,
        scrollable: find.byType(Scrollable).first,
      );
      expect(find.textContaining('锁屏未解锁'), findsOneWidget);
      await tester.pumpWidget(const SizedBox.shrink());
    },
  );

  testWidgets('empty observations show an honest empty timeline state', (
    tester,
  ) async {
    final api = _FeedbackSupervisionApi(_feedbackSnapshot());
    await tester.pumpWidget(MaterialApp(home: SupervisionScreen(api: api)));
    await tester.pumpAndSettle();

    await tester.scrollUntilVisible(
      find.text('观察时间线'),
      400,
      scrollable: find.byType(Scrollable).first,
    );
    expect(find.text('尚无观察记录。启用监督后才会开始记录。'), findsOneWidget);
    await tester.pumpWidget(const SizedBox.shrink());
  });

  // V11: the summary card is actually wired into the screen; a configured
  // in-window rule must not read as "当前生效" while global supervision is
  // disabled — the card has to say "监督未启用" instead.
  testWidgets(
    'summary card renders and an enabled in-window rule is not active while '
    'supervision is globally disabled',
    (tester) async {
      final api = _FeedbackSupervisionApi(_feedbackSnapshot());
      await tester.pumpWidget(MaterialApp(home: SupervisionScreen(api: api)));
      await tester.pumpAndSettle();

      await tester.scrollUntilVisible(
        find.text('本地近期上下文'),
        400,
        scrollable: find.byType(Scrollable).first,
      );
      await tester.pumpAndSettle();

      expect(find.text('本地近期上下文'), findsOneWidget);
      // The card header always shows the global state line, and the per-rule
      // line must carry the gate, not a misleading "当前生效".
      expect(find.text('监督未启用'), findsWidgets);
      expect(find.textContaining('Study block · 监督未启用'), findsOneWidget);
      expect(find.textContaining('Study block · 当前生效'), findsNothing);
      expect(find.textContaining('当前生效 0 条'), findsOneWidget);
      await tester.pumpWidget(const SizedBox.shrink());
    },
  );
}
