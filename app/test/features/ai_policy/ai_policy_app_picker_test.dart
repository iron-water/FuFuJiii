import 'dart:async';
import 'dart:convert';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/ai_policy/ai_policy_app_picker.dart';
import 'package:mindful/features/ai_policy/ai_policy_controller.dart';
import 'package:mindful/features/ai_policy/ai_policy_models.dart';
import 'package:mindful/features/ai_policy/ai_policy_screen.dart';
import 'package:mindful/models/app_info.dart';

import 'ai_policy_test.dart'
    show FakeSupervision, FakeTransport, MemoryStore, config, secret;

AppInfo app(String name, String package) => AppInfo(
      name: name,
      packageName: package,
      isImpSysApp: false,
      icon: Uint8List.fromList([1, 2, 3]),
    );

const chooseLabel = '从本机应用中选择';
const packagesLabel = '允许建议的应用包名（空格或逗号分隔）';
Finder packageField() => find.widgetWithText(TextField, packagesLabel);
Finder chooseButton() => find.ancestor(
      of: find.text(chooseLabel),
      matching: find.byWidgetPredicate((widget) => widget is TextButton),
    );

Future<AiPolicyController> showScreen(
  WidgetTester tester,
  Future<List<AppInfo>> Function() loader, {
  FakeTransport? transport,
  MemoryStore? store,
}) async {
  final controller = AiPolicyController(
    supervisionApi: FakeSupervision(),
    transport: transport ?? FakeTransport(),
    configStore: store ?? MemoryStore(),
  );
  await tester.pumpWidget(MaterialApp(
    home: AiPolicyScreen(controller: controller, appLoader: loader),
  ));
  await tester.pumpAndSettle();
  return controller;
}

Future<void> openPicker(WidgetTester tester, {bool settle = true}) async {
  await tester.ensureVisible(find.text(chooseLabel));
  await tester.tap(find.text(chooseLabel));
  if (settle) {
    await tester.pumpAndSettle();
  } else {
    await tester.pump();
    await tester.pump(const Duration(milliseconds: 350));
  }
}

Future<void> chooseApp(WidgetTester tester, String package) async {
  final tile = find.byKey(ValueKey('ai-app-$package'));
  await tester.ensureVisible(tile);
  await tester.tap(tile);
  await tester.pump();
}

void main() {
  testWidgets(
      'loads on click, deduplicates, searches and cancels without edits',
      (tester) async {
    var reads = 0;
    final controller = await showScreen(tester, () async {
      reads++;
      return [
        app('视频', 'org.video'),
        app('视频副本', 'org.video'),
        app('音乐', 'org.music'),
      ];
    });
    expect(reads, 0);
    const manual = 'org.manual, org.manual';
    await tester.enterText(packageField(), manual);
    final before = controller.sendingPreview;
    await openPicker(tester);
    expect(reads, 1);
    expect(
        find.descendant(
            of: find.byType(AiPolicyAppPicker),
            matching: find.byType(CheckboxListTile)),
        findsNWidgets(2));
    await tester.enterText(find.widgetWithText(TextField, '搜索应用名称或包名'), '视频');
    await tester.pump();
    expect(
        find.descendant(
            of: find.byType(AiPolicyAppPicker),
            matching: find.byType(CheckboxListTile)),
        findsOneWidget);
    await chooseApp(tester, 'org.video');
    await tester.enterText(
        find.widgetWithText(TextField, '搜索应用名称或包名'), 'no-match');
    await tester.pump();
    expect(find.text('没有匹配的应用。'), findsOneWidget);
    await tester.tap(find.text('取消'));
    await tester.pumpAndSettle();
    expect(controller.sendingPreview, before);
    expect(tester.widget<TextField>(packageField()).controller!.text, manual);
    await tester.pumpWidget(const SizedBox());
  });

  testWidgets(
      'confirm retains manual packages, invalidates draft and sends only IDs',
      (tester) async {
    final transport = FakeTransport();
    final store = _RecordingStore();
    final controller = await showScreen(
        tester,
        () async => [
              app('LOCAL_LABEL_SELECTED', 'org.video'),
              app('LOCAL_LABEL_UNSELECTED', 'org.music'),
            ],
        transport: transport,
        store: store);
    // Two similar English package names exercise full-string fidelity
    // through manual entry, selection, and the outgoing request.
    await tester.enterText(packageField(), 'org.manual org.manuagle');
    await tester.enterText(find.widgetWithText(TextField, '希望安排的目标'), '学习');
    controller.updateConfig(config, secret);
    await controller.generate();
    await tester.pumpAndSettle();
    expect(controller.draft, isNotNull);

    await openPicker(tester);
    // Merely opening/selecting does not touch the current draft.
    await chooseApp(tester, 'org.video');
    expect(controller.draft, isNotNull);
    await tester.enterText(
        find.widgetWithText(TextField, '搜索应用名称或包名'), 'ORG.MUSIC');
    await tester.pump();
    expect(find.byKey(const ValueKey('ai-app-org.music')), findsOneWidget);
    expect(find.byKey(const ValueKey('ai-app-org.video')), findsNothing);
    await tester.tap(find.text('确认选择'));
    await tester.pumpAndSettle();
    expect(controller.draft, isNull);
    expect(store.saves, 0);
    expect(jsonDecode(controller.sendingPreview)['allowedPackageNames'],
        ['org.manuagle', 'org.manual', 'org.video']);
    expect(
        tester
            .widget<SelectableText>(
                find.byKey(const Key('ai-selected-packages')))
            .data,
        '已选择包名：org.manuagle、org.manual、org.video');

    await controller.generate();
    final body = jsonEncode(transport.sent);
    expect(body, contains('org.video'));
    expect(body, contains('org.manual'));
    // Full strings are preserved verbatim, not a shared prefix.
    expect(body, contains('org.manuagle'));
    expect(body, isNot(contains('org.music')));
    expect(body, isNot(contains('LOCAL_LABEL')));
    expect(body, isNot(contains('appIcon')));
    await controller.saveConfig();
    expect(store.value.toMap().keys.toSet(), {'fullEndpointUrl', 'model'});
    await tester.pumpWidget(const SizedBox());
  });

  testWidgets(
      'unchecking is explicit; cancel preserves draft and confirm removes ID',
      (tester) async {
    final controller =
        await showScreen(tester, () async => [app('视频', 'org.video')]);
    await tester.enterText(packageField(), 'org.video, org.manual');
    controller.updateConfig(config, secret);
    // Enter the goal through the field so the screen state and controller
    // agree; otherwise the picker's confirm writes '' back and invalidates.
    await tester.enterText(
        find.widgetWithText(TextField, '希望安排的目标'), '学习');
    controller.updateInput('学习', {'org.video', 'org.manual'});
    await controller.generate();
    await tester.pumpAndSettle();
    final draft = controller.draft;
    await openPicker(tester);
    await chooseApp(tester, 'org.video');
    await tester.tap(find.text('取消'));
    await tester.pumpAndSettle();
    expect(controller.draft, same(draft));
    await openPicker(tester);
    await tester.tap(find.text('确认选择'));
    await tester.pumpAndSettle();
    expect(controller.draft, same(draft));
    await openPicker(tester);
    await chooseApp(tester, 'org.video');
    await tester.tap(find.text('确认选择'));
    await tester.pumpAndSettle();
    expect(jsonDecode(controller.sendingPreview)['allowedPackageNames'],
        ['org.manual']);
    expect(controller.draft, isNull);
    await tester.pumpWidget(const SizedBox());
  });

  testWidgets(
      'loading disables confirm and completion after dismissal is ignored',
      (tester) async {
    final gate = Completer<List<AppInfo>>();
    final controller = await showScreen(tester, () => gate.future);
    await tester.enterText(packageField(), 'org.manual');
    final before = controller.sendingPreview;
    await openPicker(tester, settle: false);
    expect(find.text('正在读取本机应用…'), findsOneWidget);
    expect(
        tester
            .widget<FilledButton>(find.widgetWithText(FilledButton, '确认选择'))
            .onPressed,
        isNull);
    await tester.tap(find.text('取消'));
    await tester.pumpAndSettle();
    gate.complete([app('视频', 'org.video')]);
    await tester.pumpAndSettle();
    expect(tester.takeException(), isNull);
    expect(controller.sendingPreview, before);
    await tester.pumpWidget(const SizedBox());
  });

  testWidgets(
      'permission failure is safe; retry and empty result preserve input',
      (tester) async {
    var reads = 0;
    final controller = await showScreen(tester, () async {
      if (++reads == 1) {
        throw PlatformException(code: 'permission_denied', message: secret);
      }
      return [];
    });
    await tester.enterText(packageField(), 'org.manual');
    final before = controller.sendingPreview;
    await openPicker(tester);
    expect(find.text('无法读取本机应用。已有包名保留，可重试或取消后手填。'), findsOneWidget);
    expect(find.textContaining(secret), findsNothing);
    expect(
        tester
            .widget<FilledButton>(find.widgetWithText(FilledButton, '确认选择'))
            .onPressed,
        isNull);
    await tester.ensureVisible(find.text('重新读取'));
    await tester.tap(find.text('重新读取'));
    await tester.pumpAndSettle();
    expect(find.textContaining('可能没有可用应用或读取失败'), findsOneWidget);
    await tester.tap(find.text('确认选择'));
    await tester.pumpAndSettle();
    expect(controller.sendingPreview, before);
    await tester.pumpWidget(const SizedBox());
  });

  testWidgets('picker is disabled during initialization and generation',
      (tester) async {
    final store = _DelayedStore();
    final transport = FakeTransport()..gate = Completer<String>();
    var reads = 0;
    final controller = AiPolicyController(
      supervisionApi: FakeSupervision(),
      configStore: store,
      transport: transport,
    );
    await tester.pumpWidget(MaterialApp(
        home: AiPolicyScreen(
      controller: controller,
      appLoader: () async {
        reads++;
        return [];
      },
    )));
    await tester.ensureVisible(find.text(chooseLabel));
    expect(tester.widget<TextButton>(chooseButton()).onPressed, isNull);
    store.gate.complete(config);
    await tester.pumpAndSettle();
    controller.updateConfig(config, secret);
    controller.updateInput('学习', {});
    final generating = controller.generate();
    await tester.pump();
    expect(tester.widget<TextButton>(chooseButton()).onPressed, isNull);
    expect(reads, 0);
    await tester.pumpWidget(const SizedBox());
    transport.gate!.complete('discarded');
    await generating;
    expect(tester.takeException(), isNull);
  });

  testWidgets('screen disposal ignores pending application load',
      (tester) async {
    final gate = Completer<List<AppInfo>>();
    await showScreen(tester, () => gate.future);
    await openPicker(tester, settle: false);
    await tester.pumpWidget(const SizedBox());
    gate.complete([app('视频', 'org.video')]);
    await tester.pumpAndSettle();
    expect(tester.takeException(), isNull);
  });
}

class _DelayedStore extends MemoryStore {
  final gate = Completer<AiPolicyConfig>();
  @override
  Future<AiPolicyConfig> load() => gate.future;
}

class _RecordingStore extends MemoryStore {
  int saves = 0;
  @override
  Future<void> save(AiPolicyConfig config) async {
    saves++;
    await super.save(config);
  }
}
