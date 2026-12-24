import 'dart:async';
import 'dart:convert';
import 'dart:typed_data';

import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/ai_review/ai_review_controller.dart';
import 'package:mindful/features/ai_review/ai_review_screen.dart';
import 'package:mindful/models/app_info.dart';

import 'ai_review_fakes.dart';

Future<void> reveal(WidgetTester tester, Finder finder) async {
  await tester.scrollUntilVisible(finder, 180,
      scrollable: find.byType(Scrollable).first);
  await tester.pumpAndSettle();
}

void main() {
  testWidgets(
      'default opt-out is accurate, preview matches POST, no callback means disabled adoption',
      (tester) async {
    final supervision = ReviewSupervision()
      ..value = reviewSnapshot(rules: [reviewRule()]);
    final transport = ReviewTransport();
    final store = ReviewStore();
    final controller = AiReviewController(
        supervisionApi: supervision, transport: transport, configStore: store);
    var appReads = 0;
    await tester.pumpWidget(MaterialApp(
        home: AiReviewScreen(
            controller: controller,
            appLoader: () async {
              appReads++;
              return [];
            })));
    await tester.pumpAndSettle();
    expect(transport.requests, isEmpty);
    expect(appReads, 0);
    final initialReads = supervision.reads;
    await tester.pump(const Duration(seconds: 12));
    expect(supervision.reads, initialReads);
    await tester.enterText(find.widgetWithText(TextField, '目标与近期安排'), '学习计划');
    final toggle = find.byKey(const Key('ai-review-context'));
    await reveal(tester, toggle);
    expect(tester.widget<CheckboxListTile>(toggle).value, false);
    await reveal(tester, find.textContaining('不发送本地观察、提醒、反馈记录或其计数'));
    expect(find.textContaining('不发送本地观察、提醒、反馈记录或其计数'), findsOneWidget);
    await tester.tap(toggle);
    await tester.pumpAndSettle();
    expect(controller.includeLocalContext, true);
    expect(supervision.reads, initialReads);
    expect(store.saves, 0);
    expect(transport.requests, isEmpty);
    expect(find.textContaining('还将发送本地保留记录计数'), findsOneWidget);
    expect(find.textContaining('不发送本地观察、提醒、反馈记录或其计数'), findsNothing);
    controller.updateConfig(reviewConfig, sessionKey);
    await controller.analyze();
    await tester.pumpAndSettle();
    expect(controller.result, isNotNull);
    await reveal(tester, find.text('查看实际发送预览'));
    await tester.tap(find.text('查看实际发送预览'));
    await tester.pumpAndSettle();
    final preview = tester
        .widget<SelectableText>(find.byKey(const Key('ai-review-preview')))
        .data!;
    expect(jsonDecode(preview), transport.requests.single);
    expect(preview, isNot(contains(sessionKey)));
    final use = find.byKey(const ValueKey('ai-review-use-0'));
    await reveal(tester, use);
    expect(tester.widget<FilledButton>(use).onPressed, isNull);
    expect(controller.suggestionUsed, false);
    expect(supervision.writes, 0);
    await tester.pumpWidget(const SizedBox());
    expect(controller.includeLocalContext, false);
  });

  testWidgets(
      'wired callback receives only goal/packages once and page close ignores late callback',
      (tester) async {
    final transport = ReviewTransport();
    final supervision = ReviewSupervision();
    final controller = AiReviewController(
        supervisionApi: supervision,
        transport: transport,
        configStore: ReviewStore());
    final gate = Completer<void>();
    final received = <List<Object>>[];
    await tester.pumpWidget(MaterialApp(
        home: AiReviewScreen(
            controller: controller,
            onUseSuggestion: (nextGoal, packages) async {
              received.add([nextGoal, packages]);
              await gate.future;
            })));
    await tester.pumpAndSettle();
    controller.updateConfig(reviewConfig, sessionKey);
    controller.updateInput('学习安排', {allowedPackage});
    await controller.analyze();
    await tester.pumpAndSettle();
    final use = find.byKey(const ValueKey('ai-review-use-0'));
    await reveal(tester, use);
    await tester.tap(use);
    await tester.tap(use);
    await tester.pump();
    expect(received, [
      [
        '明天安排20分钟学习',
        {allowedPackage}
      ]
    ]);
    expect(tester.widget<FilledButton>(use).onPressed, isNull);
    expect(supervision.writes, 0);
    await tester.pumpWidget(const SizedBox());
    gate.complete();
    await tester.pumpAndSettle();
    expect(tester.takeException(), isNull);
    expect(controller.result, isNull);
  });

  testWidgets(
      'application picker reads on click only and sends selected package without app metadata',
      (tester) async {
    final transport = ReviewTransport();
    final controller = AiReviewController(
        supervisionApi: ReviewSupervision(),
        transport: transport,
        configStore: ReviewStore());
    var loads = 0;
    await tester.pumpWidget(MaterialApp(
        home: AiReviewScreen(
            controller: controller,
            appLoader: () async {
              loads++;
              return [
                AppInfo(
                    name: 'PRIVATE_APP_LABEL',
                    packageName: allowedPackage,
                    isImpSysApp: false,
                    icon: Uint8List.fromList([1, 2, 3]))
              ];
            })));
    await tester.pumpAndSettle();
    expect(loads, 0);
    await tester.enterText(find.widgetWithText(TextField, '目标与近期安排'), '学习计划');
    await reveal(tester, find.text('从本机应用中选择'));
    await tester.tap(find.text('从本机应用中选择'));
    await tester.pumpAndSettle();
    expect(loads, 1);
    await tester.tap(find.byKey(const ValueKey('ai-app-org.allowed.app')));
    await tester.tap(find.text('确认选择'));
    await tester.pumpAndSettle();
    expect(controller.allowedPackages, {allowedPackage});
    controller.updateConfig(reviewConfig, sessionKey);
    await controller.analyze();
    expect(requestUser(transport.requests.single)['allowedPackageNames'],
        [allowedPackage]);
    expect(jsonEncode(transport.requests.single),
        isNot(contains('PRIVATE_APP_LABEL')));
    await tester.pumpWidget(const SizedBox());
  });

  testWidgets(
      'empty suggestions render honestly; busy disables generation and context switch',
      (tester) async {
    final transport = ReviewTransport();
    final response = Completer<String>();
    transport.gates.add(response);
    final controller = AiReviewController(
        supervisionApi: ReviewSupervision(),
        transport: transport,
        configStore: ReviewStore());
    await tester
        .pumpWidget(MaterialApp(home: AiReviewScreen(controller: controller)));
    await tester.pumpAndSettle();
    controller.updateConfig(reviewConfig, sessionKey);
    controller.updateInput('学习安排', {});
    final analyze = find.byKey(const Key('ai-review-analyze'));
    await reveal(tester, analyze);
    final pending = controller.analyze();
    await tester.pump();
    expect(tester.widget<FilledButton>(analyze).onPressed, isNull);
    final toggle = find.byKey(const Key('ai-review-context'));
    await tester.ensureVisible(toggle);
    expect(tester.widget<CheckboxListTile>(toggle).onChanged, isNull);
    response.complete(reviewJson(empty: true));
    await pending;
    await tester.pumpAndSettle();
    await reveal(tester, find.textContaining('本次没有下一步建议'));
    expect(find.byKey(const ValueKey('ai-review-use-0')), findsNothing);
    await tester.pumpWidget(const SizedBox());
  });
}
