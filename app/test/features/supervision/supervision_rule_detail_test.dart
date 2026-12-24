import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/supervision/supervision_api.dart';
import 'package:mindful/features/supervision/supervision_rule_detail_screen.dart';

SupervisionRule _rule(
  String id, {
  String title = '学习时段',
  bool enabled = true,
  int startsAtMs = 1000,
  int endsAtMs = 99999999999999,
}) =>
    SupervisionRule(
      id: id,
      title: title,
      kind: 'task',
      packageName: '',
      startsAtMs: startsAtMs,
      endsAtMs: endsAtMs,
      enabled: enabled,
      cooldownMinutes: 10,
    );

SupervisionSnapshot _snapshot(
  List<SupervisionRule> rules, {
  bool running = true,
  List<SupervisionEvent> events = const <SupervisionEvent>[],
  List<SupervisionFeedback> feedback = const <SupervisionFeedback>[],
}) =>
    SupervisionSnapshot(
      schemaVersion: 1,
      enabled: true,
      rules: rules,
      events: events,
      feedback: feedback,
      usageAccess: true,
      notificationsAllowed: true,
      serviceRunning: running,
      lastObservedPackage: null,
      lastObservedAtMs: null,
    );

void main() {
  group('SupervisionRuleDetailScreen', () {
    // A tall surface so ListView children are all laid out in one viewport;
    // otherwise assertions depend on scroll position rather than on content.
    void useTallSurface(WidgetTester tester) {
      tester.view.physicalSize = const Size(1080, 4200);
      tester.view.devicePixelRatio = 1.0;
      addTearDown(tester.view.resetPhysicalSize);
      addTearDown(tester.view.resetDevicePixelRatio);
    }

    testWidgets('renders title, range and running service state',
        (tester) async {
      final rule = _rule('r1');
      await tester.pumpWidget(MaterialApp(
        home: SupervisionRuleDetailScreen(
          rule: rule,
          loadSnapshot: () async => _snapshot([rule]),
          saveRules: (rules) async => _snapshot(rules),
        ),
      ));
      await tester.pumpAndSettle();

      expect(find.text('学习时段'), findsWidgets);
      expect(find.textContaining('监督服务：运行中'), findsOneWidget);
      expect(find.textContaining('冷却时间：10 分钟'), findsOneWidget);
    });

    testWidgets('shows honest empty state when there are no records',
        (tester) async {
      final rule = _rule('r1');
      await tester.pumpWidget(MaterialApp(
        home: SupervisionRuleDetailScreen(
          rule: rule,
          loadSnapshot: () async => _snapshot([rule]),
          saveRules: (rules) async => _snapshot(rules),
        ),
      ));
      await tester.pumpAndSettle();

      expect(find.text('这条规则还没有提醒或反馈记录。'), findsOneWidget);
    });

    testWidgets('shows event and feedback counts when present', (tester) async {
      useTallSurface(tester);
      final rule = _rule('r1');
      final snapshot = _snapshot(
        [rule],
        events: [
          SupervisionEvent(
            id: 'e1',
            ruleId: 'r1',
            atMs: 5000,
            title: '学习时段',
            message: '请完成',
            packageName: '',
          ),
        ],
        feedback: [
          SupervisionFeedback(
            operationId: 'o1',
            ruleId: 'r1',
            ruleVersion: 'v1',
            action: 'complete',
            atMs: 6000,
            untilMs: null,
          ),
        ],
      );
      await tester.pumpWidget(MaterialApp(
        home: SupervisionRuleDetailScreen(
          rule: rule,
          loadSnapshot: () async => snapshot,
          saveRules: (rules) async => _snapshot(rules),
        ),
      ));
      await tester.pumpAndSettle();

      expect(find.textContaining('已发送 1 条提醒'), findsOneWidget);
      expect(find.textContaining('1 次反馈操作'), findsOneWidget);
    });

    testWidgets('disabled rule is labelled as such', (tester) async {
      final rule = _rule('r1', enabled: false);
      await tester.pumpWidget(MaterialApp(
        home: SupervisionRuleDetailScreen(
          rule: rule,
          loadSnapshot: () async => _snapshot([rule]),
          saveRules: (rules) async => _snapshot(rules),
        ),
      ));
      await tester.pumpAndSettle();

      expect(find.text('已停用'), findsWidgets);
    });

    testWidgets('delete removes ONLY this rule and keeps the rest',
        (tester) async {
      final keep = _rule('keep', title: '保留的规则');
      final target = _rule('target', title: '要删的规则');
      List<SupervisionRule>? saved;
      await tester.pumpWidget(MaterialApp(
        home: SupervisionRuleDetailScreen(
          rule: target,
          loadSnapshot: () async => _snapshot([keep, target]),
          saveRules: (rules) async {
            saved = rules;
            return _snapshot(rules);
          },
        ),
      ));
      await tester.pumpAndSettle();

      await tester.tap(find.text('删除规则'));
      await tester.pumpAndSettle();
      await tester.tap(find.text('删除'));
      await tester.pumpAndSettle();

      expect(saved, isNotNull);
      expect(saved!.map((r) => r.id).toList(), ['keep'],
          reason: '整批替换时不能把其它规则一起删掉');
    });

    testWidgets('cancelling delete writes nothing', (tester) async {
      final target = _rule('target', title: '要删的规则');
      var saveCalls = 0;
      await tester.pumpWidget(MaterialApp(
        home: SupervisionRuleDetailScreen(
          rule: target,
          loadSnapshot: () async => _snapshot([target]),
          saveRules: (rules) async {
            saveCalls++;
            return _snapshot(rules);
          },
        ),
      ));
      await tester.pumpAndSettle();

      await tester.tap(find.text('删除规则'));
      await tester.pumpAndSettle();
      await tester.tap(find.text('取消'));
      await tester.pumpAndSettle();

      expect(saveCalls, 0);
    });

    testWidgets('stale rule (deleted server-side) is reported honestly',
        (tester) async {
      final target = _rule('target');
      var loadCount = 0;
      await tester.pumpWidget(MaterialApp(
        home: SupervisionRuleDetailScreen(
          rule: target,
          loadSnapshot: () async {
            loadCount++;
            // First load has it, later loads do not.
            return loadCount == 1
                ? _snapshot([target])
                : _snapshot([_rule('other')]);
          },
          saveRules: (rules) async => _snapshot(rules),
        ),
      ));
      await tester.pumpAndSettle();

      await tester.tap(find.byTooltip('编辑规则'));
      await tester.pumpAndSettle();

      expect(find.textContaining('这条规则已不存在'), findsOneWidget);
    });
  });
}
