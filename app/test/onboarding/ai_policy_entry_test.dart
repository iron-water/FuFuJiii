import 'dart:async';
import 'dart:convert';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/config/navigation/app_routes.dart';
import 'package:mindful/core/database/app_database.dart' show MindfulSettings;
import 'package:mindful/core/services/method_channel_service.dart';
import 'package:mindful/l10n/generated/app_localizations.dart';
import 'package:mindful/models/permissions_model.dart';
import 'package:mindful/providers/system/mindful_settings_provider.dart';
import 'package:mindful/providers/system/permissions_provider.dart';
import 'package:mindful/ui/onboarding/onboarding_screen.dart';

/// V7-ENTRY: the onboarding "AI 策略草案" entry must be reachable even when
/// every essential permission is missing, and returning from the AI page must
/// not mark onboarding done or bypass the permission gate.

class _NoPermissionsNotifier extends PermissionNotifier {
  @override
  Future<PermissionsModel> fetchPermissionsStatus() async {
    // Everything denied.
    state = const PermissionsModel(
      haveNotificationPermission: false,
      haveUsageAccessPermission: false,
      haveDisplayOverlayPermission: false,
      haveDndPermission: false,
      haveAccessibilityPermission: false,
      haveVpnPermission: false,
      haveAlarmsPermission: false,
      haveIgnoreOptimizationPermission: false,
      haveAdminPermission: false,
      haveNotificationAccessPermission: false,
    );
    return state;
  }
}

class _SpySettingsNotifier extends MindfulSettingsNotifier {
  int markDoneCount = 0;

  _SpySettingsNotifier() : super();

  /// Avoid touching DriftDbService / MethodChannel in tests.
  @override
  Future<MindfulSettings> init({bool addListenerToo = false}) async => state;

  @override
  void markOnboardingDone() {
    markDoneCount++;
  }
}

class _OnePixelAssetBundle extends CachingAssetBundle {
  static final Uint8List _png = base64Decode(
    'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+'
    'nmN8AAAAASUVORK5CYII=',
  );

  @override
  Future<ByteData> load(String key) async => ByteData.sublistView(_png);

  @override
  Future<T> loadStructuredBinaryData<T>(
    String key,
    FutureOr<T> Function(ByteData data) parser,
  ) async {
    if (key == 'AssetManifest.bin') {
      return parser(const StandardMessageCodec().encodeMessage({})!);
    }
    return super.loadStructuredBinaryData(key, parser);
  }
}

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();

  late _NoPermissionsNotifier permissions;
  late _SpySettingsNotifier settings;
  late ProviderContainer container;

  setUpAll(() async {
    // PermissionsPage reads MethodChannelService.instance.deviceInfo, which is
    // `late` and never assigned in tests — seed a minimal getDeviceInfo reply
    // then run the real init() so `_deviceInfo` is populated.
    TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger
        .setMockMethodCallHandler(
      const MethodChannel('com.mindful.android.methodchannel.fg'),
      (call) async {
        if (call.method == 'getDeviceInfo') {
          return <String, dynamic>{
            'manufacturer': 'test',
            'model': 'test',
            'androidVersion': '14',
            'sdkVersion': 34,
            'mindfulVersion': 'test',
          };
        }
        return null;
      },
    );
    await MethodChannelService.instance.init();
  });

  Widget buildApp() => ProviderScope(
        overrides: [
          permissionProvider.overrideWith((ref) {
            permissions = _NoPermissionsNotifier();
            return permissions;
          }),
          mindfulSettingsProvider.overrideWith((ref) {
            settings = _SpySettingsNotifier();
            return settings;
          }),
        ],
        child: DefaultAssetBundle(
          bundle: _OnePixelAssetBundle(),
          child: MaterialApp(
            localizationsDelegates: AppLocalizations.localizationsDelegates,
            supportedLocales: AppLocalizations.supportedLocales,
            home: const OnboardingScreen(isOnboardingDone: false),
            routes: {
              AppRoutes.aiPolicyPath: (_) => const Scaffold(
                    body: Center(child: Text('fake ai policy route')),
                  ),
              AppRoutes.supervisionPath: (_) => const Scaffold(
                    body: Center(child: Text('fake supervision route')),
                  ),
            },
          ),
        ),
      );

  Future<void> pumpOnboarding(WidgetTester tester) async {
    tester.view.physicalSize = const Size(400, 850);
    tester.view.devicePixelRatio = 1;
    addTearDown(tester.view.resetPhysicalSize);
    addTearDown(tester.view.resetDevicePixelRatio);
    await tester.pumpWidget(buildApp());
    await tester.pumpAndSettle();
    // Force the spy notifier to be created; the screen only touches the
    // provider lazily via ref.read inside _finishOnboarding.
    container = ProviderScope.containerOf(
      tester.element(find.byType(OnboardingScreen)),
    );
    settings = container.read(mindfulSettingsProvider.notifier)
        as _SpySettingsNotifier;
  }

  testWidgets('AI entry navigates to aiPolicy route with all permissions denied',
      (tester) async {
    await pumpOnboarding(tester);

    // Gate still blocked: Finish Setup disabled state lives on last page; the
    // AI entry must be reachable regardless of permission state.
    await tester.tap(find.text('AI 策略草案'));
    await tester.pumpAndSettle();

    expect(find.text('fake ai policy route'), findsOneWidget);
  });

  testWidgets('returning from AI page does not mark onboarding done',
      (tester) async {
    await pumpOnboarding(tester);

    await tester.tap(find.text('AI 策略草案'));
    await tester.pumpAndSettle();
    expect(find.text('fake ai policy route'), findsOneWidget);

    Navigator.of(tester.element(find.text('fake ai policy route'))).pop();
    await tester.pumpAndSettle();

    expect(settings.markDoneCount, 0);
    expect(settings.state.isOnboardingDone, isFalse);
    // Back on onboarding, not home.
    expect(find.byType(OnboardingScreen), findsOneWidget);
  });

  testWidgets('supervision entry and skip button remain after AI entry added',
      (tester) async {
    await pumpOnboarding(tester);

    // Both entries coexist in the Wrap row.
    expect(find.text('AI 策略草案'), findsOneWidget);
    expect(find.text('监督与提醒'), findsOneWidget);

    await tester.tap(find.text('监督与提醒'));
    await tester.pumpAndSettle();
    expect(find.text('fake supervision route'), findsOneWidget);

    Navigator.of(tester.element(find.text('fake supervision route'))).pop();
    await tester.pumpAndSettle();
    expect(settings.markDoneCount, 0);
  });

  testWidgets('permission gate unchanged: finish setup stays disabled',
      (tester) async {
    await pumpOnboarding(tester);

    // Jump to last page via Skip.
    await tester.tap(find.text('Skip'));
    await tester.pumpAndSettle();

    final finishFinder = find.widgetWithText(FilledButton, 'Finish Setup');
    expect(finishFinder, findsOneWidget);
    final FilledButton finish = tester.widget(finishFinder);
    // All permissions denied -> onPressed must be null (disabled).
    expect(finish.onPressed, isNull);
    expect(settings.markDoneCount, 0);
  });
}
