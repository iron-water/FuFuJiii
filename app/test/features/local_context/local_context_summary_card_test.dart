import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/local_context/local_context_summary.dart';
import 'package:mindful/features/local_context/local_context_summary_card.dart';
import 'package:mindful/features/supervision/supervision_api.dart';

SupervisionSnapshot _snapshot({
  bool enabled = true,
  bool serviceRunning = true,
  List<SupervisionRule> rules = const [],
  List<SupervisionRuleState> ruleStates = const [],
  List<SupervisionObservation> observations = const [],
}) =>
    SupervisionSnapshot(
      schemaVersion: 1,
      enabled: enabled,
      rules: rules,
      events: const [],
      usageAccess: true,
      notificationsAllowed: true,
      serviceRunning: serviceRunning,
      lastObservedPackage: null,
      lastObservedAtMs: null,
      ruleStates: ruleStates,
      feedback: const [],
      observations: observations,
    );

Widget _host(LocalContextSummary summary) => MaterialApp(
      localizationsDelegates: const [
        DefaultMaterialLocalizations.delegate,
        DefaultWidgetsLocalizations.delegate,
      ],
      home: Scaffold(
        body: SingleChildScrollView(
          child: LocalContextSummaryCard(summary: summary),
        ),
      ),
    );

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();

  testWidgets('card renders supervision state, counts and boundary hints',
      (tester) async {
    const now = 1500;
    final snapshot = _snapshot(
      rules: [
        const SupervisionRule(
          id: 'r1',
          title: 'Read chapter',
          kind: 'task',
          packageName: '',
          startsAtMs: 1000,
          endsAtMs: 2000,
          enabled: true,
          cooldownMinutes: 10,
        ),
        const SupervisionRule(
          id: 'r2',
          title: 'Paused rule',
          kind: 'avoidApp',
          packageName: 'com.example.game',
          startsAtMs: 1000,
          endsAtMs: 2000,
          enabled: true,
          cooldownMinutes: 10,
        ),
      ],
      ruleStates: const [
        SupervisionRuleState(
          ruleId: 'r2',
          ruleVersion: 'v1',
          suppressedUntilMs: 1800,
          completed: false,
        ),
      ],
      observations: const [
        SupervisionObservation(
          id: 'o1',
          sessionId: 's1',
          atMs: 1400,
          elapsedMs: 100,
          kind: 'foreground',
          packageName: 'com.example.app',
          reason: 'usage_event',
        ),
      ],
    );
    final summary = buildLocalContextSummary(snapshot, now);

    await tester.pumpWidget(_host(summary));
    await tester.pumpAndSettle();

    expect(find.text('本地近期上下文'), findsOneWidget);
    expect(find.text('监督已启用，服务运行中'), findsOneWidget);
    // r1 has no delivered state and r2 is suppressed, so none count as
    // currently active.
    expect(find.text('规则 2 条 · 当前生效 0 条'), findsOneWidget);
    expect(
      find.textContaining('提醒 0 条 · 操作 0 条 · 观察 1 条 · 会话 1 个'),
      findsOneWidget,
    );
    // r1 has no native rule state: the card reports the in-window pending
    // status instead of claiming it is active.
    expect(
      find.textContaining('Read chapter · 时段内，等待原生状态'),
      findsOneWidget,
    );
    expect(find.textContaining('Paused rule · 暂停至'), findsOneWidget);
    expect(find.textContaining('当前保留记录'), findsOneWidget);
    expect(find.textContaining('未知不等于未使用'), findsOneWidget);
  });

  testWidgets('disabled supervision and empty records stay factual',
      (tester) async {
    final snapshot = _snapshot(enabled: false, serviceRunning: false);
    final summary = buildLocalContextSummary(snapshot, 1500);

    await tester.pumpWidget(_host(summary));
    await tester.pumpAndSettle();

    expect(find.text('监督未启用'), findsOneWidget);
    expect(find.textContaining('观察 0 条'), findsOneWidget);
  });

  testWidgets('global disabled marks enabled rules as not supervised',
      (tester) async {
    const rule = SupervisionRule(
      id: 'r1',
      title: 'Active window rule',
      kind: 'task',
      packageName: '',
      startsAtMs: 1000,
      endsAtMs: 2000,
      enabled: true,
      cooldownMinutes: 10,
    );
    const state = SupervisionRuleState(
      ruleId: 'r1',
      ruleVersion: 'v1',
      suppressedUntilMs: null,
      completed: false,
    );

    // Global disabled: an in-window enabled rule with a clean state must
    // not be presented as currently effective.
    final offSummary = buildLocalContextSummary(
      _snapshot(
        enabled: false,
        serviceRunning: false,
        rules: const [rule],
        ruleStates: const [state],
      ),
      1500,
    );
    await tester.pumpWidget(_host(offSummary));
    await tester.pumpAndSettle();
    expect(find.textContaining('Active window rule · 监督未启用'), findsOneWidget);
    expect(find.text('规则 1 条 · 当前生效 0 条'), findsOneWidget);

    // Enabled but service not running: keep window fact, report the
    // stopped service instead of "current effective".
    final downSummary = buildLocalContextSummary(
      _snapshot(
        enabled: true,
        serviceRunning: false,
        rules: const [rule],
        ruleStates: const [state],
      ),
      1500,
    );
    await tester.pumpWidget(_host(downSummary));
    await tester.pumpAndSettle();
    expect(
      find.textContaining('Active window rule · 服务未运行'),
      findsOneWidget,
    );
    expect(find.text('规则 1 条 · 当前生效 0 条'), findsOneWidget);
  });
}
