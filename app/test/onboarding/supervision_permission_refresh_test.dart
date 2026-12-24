import 'dart:async';
import 'dart:convert';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/l10n/generated/app_localizations.dart';
import 'package:mindful/models/permissions_model.dart';
import 'package:mindful/providers/system/permissions_provider.dart';
import 'package:mindful/ui/onboarding/onboarding_screen.dart';

class _FakePermissionNotifier extends PermissionNotifier {
  int refreshCount = 0;

  @override
  Future<PermissionsModel> fetchPermissionsStatus() async {
    refreshCount++;
    return state;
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

  late _FakePermissionNotifier permissions;

  Widget buildApp() => ProviderScope(
        overrides: [
          permissionProvider.overrideWith((ref) {
            permissions = _FakePermissionNotifier();
            return permissions;
          }),
        ],
        child: DefaultAssetBundle(
          bundle: _OnePixelAssetBundle(),
          child: MaterialApp(
            localizationsDelegates: AppLocalizations.localizationsDelegates,
            supportedLocales: AppLocalizations.supportedLocales,
            home: const OnboardingScreen(isOnboardingDone: false),
            onGenerateRoute: (settings) => MaterialPageRoute<void>(
              settings: settings,
              builder: (_) => const Scaffold(
                body: Center(child: Text('fake supervision route')),
              ),
            ),
          ),
        ),
      );

  testWidgets('refreshes permissions after returning from supervision',
      (tester) async {
    tester.view.physicalSize = const Size(400, 850);
    tester.view.devicePixelRatio = 1;
    addTearDown(tester.view.resetPhysicalSize);
    addTearDown(tester.view.resetDevicePixelRatio);

    await tester.pumpWidget(buildApp());
    await tester.pumpAndSettle();
    final initialRefreshCount = permissions.refreshCount;

    await tester.tap(find.text('监督与提醒'));
    await tester.pumpAndSettle();
    expect(find.text('fake supervision route'), findsOneWidget);

    Navigator.of(tester.element(find.text('fake supervision route'))).pop();
    await tester.pumpAndSettle();

    expect(permissions.refreshCount, initialRefreshCount + 1);
  });

  testWidgets('does not refresh through ref after onboarding is disposed',
      (tester) async {
    tester.view.physicalSize = const Size(400, 850);
    tester.view.devicePixelRatio = 1;
    addTearDown(tester.view.resetPhysicalSize);
    addTearDown(tester.view.resetDevicePixelRatio);

    await tester.pumpWidget(buildApp());
    await tester.pumpAndSettle();
    final initialRefreshCount = permissions.refreshCount;

    await tester.tap(find.text('监督与提醒'));
    await tester.pumpAndSettle();
    expect(find.text('fake supervision route'), findsOneWidget);

    await tester.pumpWidget(const SizedBox.shrink());
    await tester.pumpAndSettle();

    expect(permissions.refreshCount, initialRefreshCount);
  });
}
