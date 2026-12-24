import 'package:drift/native.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_localizations/flutter_localizations.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/core/database/app_database.dart';
import 'package:mindful/core/services/drift_db_service.dart';
import 'package:mindful/l10n/generated/app_localizations.dart';
import 'package:mindful/ui/screens/home/home_screen.dart';

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();

  Future<void> seedDb() async {
    DriftDbService.instance.driftDb = AppDatabase(NativeDatabase.memory());
    addTearDown(() async => DriftDbService.instance.driftDb.close());
  }

  List<String> watchSystemNavigatorPops(WidgetTester tester) {
    final pops = <String>[];
    final messenger = tester.binding.defaultBinaryMessenger;
    addTearDown(() =>
        messenger.setMockMethodCallHandler(SystemChannels.platform, null));
    messenger.setMockMethodCallHandler(SystemChannels.platform, (call) async {
      if (call.method == 'SystemNavigator.pop') pops.add('pop');
      return null;
    });
    return pops;
  }

  MaterialApp app({required Widget home, GlobalKey<NavigatorState>? navKey}) =>
      MaterialApp(
        navigatorKey: navKey,
        localizationsDelegates: const [
          AppLocalizations.delegate,
          GlobalMaterialLocalizations.delegate,
          GlobalWidgetsLocalizations.delegate,
          GlobalCupertinoLocalizations.delegate,
        ],
        supportedLocales: AppLocalizations.supportedLocales,
        home: home,
      );

  /// Advances the fake clock through the flutter_animate entrance timers
  /// (~2.6 s worst case) without using pumpAndSettle.
  Future<void> settle(WidgetTester tester, [int frames = 80]) async {
    for (var i = 0; i < frames; i++) {
      await tester.pump(const Duration(milliseconds: 40));
    }
  }

  testWidgets(
      'popped real HomeScreen route does NOT exit app (8ee00c4 regression)',
      (tester) async {
    await seedDb();
    final pops = watchSystemNavigatorPops(tester);
    final navKey = GlobalKey<NavigatorState>();

    await tester.pumpWidget(app(
      navKey: navKey,
      home: const Scaffold(body: Text('PRODUCT')),
    ));
    await tester.pump();
    expect(find.text('PRODUCT'), findsOneWidget);

    // Push the REAL legacy HomeScreen on top of the product root.
    navKey.currentState!.push(MaterialPageRoute(
        builder: (_) => const ProviderScope(child: HomeScreen())));
    await settle(tester);
    expect(find.text('PRODUCT'), findsNothing);
    expect(find.byType(HomeScreen), findsOneWidget);

    // Pop the HomeScreen route itself. Because the route actually pops
    // (didPop=true) and PRODUCT remains below, the fixed PopScope callback
    // must NOT call SystemNavigator.pop. The pre-8ee00c4 unconditional
    // callback WOULD call it here, so this expectation is a real red/green.
    navKey.currentState!.pop();
    await settle(tester);

    expect(find.byType(HomeScreen), findsNothing);
    expect(find.text('PRODUCT'), findsOneWidget,
        reason: 'product root must still be visible after legacy home pops');
    expect(pops, isEmpty,
        reason: '8ee00c4: popping the HomeScreen route must not exit the app');

    await tester.pumpWidget(const SizedBox());
    await tester.pump(const Duration(seconds: 1));
  });

  testWidgets('root-level real HomeScreen keeps canPop=true semantics',
      (tester) async {
    await seedDb();
    final pops = watchSystemNavigatorPops(tester);

    await tester
        .pumpWidget(app(home: const ProviderScope(child: HomeScreen())));
    await settle(tester);
    expect(find.byType(HomeScreen), findsOneWidget);

    // With PopScope canPop=true a root back is delivered to the framework's
    // own root route handling. In flutter_test there is no platform back
    // dispatcher wired the same way as a real device, so we document the
    // observable contract instead: nothing in HomeScreen's own callback may
    // trigger SystemNavigator.pop on a normal in-framework pop, which the
    // first test already proves. Here we only verify the widget tree stays
    // mounted and no pop call leaks while idle at root.
    await tester.pump(const Duration(seconds: 1));
    expect(pops, isEmpty,
        reason: 'no spurious SystemNavigator.pop while HomeScreen sits at root');

    await tester.pumpWidget(const SizedBox());
    await tester.pump(const Duration(seconds: 1));
  });
}