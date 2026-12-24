import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/agent_core/agent_secret_store.dart';

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();
  const channel = MethodChannel('fufujiii.secrets.v1');
  final calls = <MethodCall>[];
  final stored = <String, String>{};

  setUp(() {
    calls.clear();
    stored.clear();
    TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger
        .setMockMethodCallHandler(channel, (call) async {
      calls.add(call);
      final args = Map<String, Object?>.from(call.arguments as Map);
      final name = args['name'] as String;
      switch (call.method) {
        case 'write':
          stored[name] = args['value'] as String;
          return true;
        case 'read':
          return stored[name];
        case 'has':
          return stored.containsKey(name);
        case 'delete':
          stored.remove(name);
          return true;
      }
      return null;
    });
  });

  tearDown(() {
    TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger
        .setMockMethodCallHandler(channel, null);
  });

  test('remember, read and forget use a single fixed secret name', () async {
    final store = AgentSecretStore();
    expect(await store.readApiKey(), isNull);
    expect(await store.hasApiKey(), isFalse);

    await store.rememberApiKey('  sk-test-123  ');
    expect(await store.readApiKey(), 'sk-test-123');
    expect(await store.hasApiKey(), isTrue);

    await store.forgetApiKey();
    expect(await store.readApiKey(), isNull);
    expect(
      calls.map((c) => (c.arguments as Map)['name']).toSet(),
      {'agentApiKey'},
    );
  });

  test('rejects empty or multi-line keys without touching native', () async {
    final store = AgentSecretStore();
    for (final bad in ['', '   ', 'a\nb', 'a\rb', 'x' * 4097]) {
      expect(() => store.rememberApiKey(bad), throwsArgumentError);
    }
    expect(calls, isEmpty);
  });
}
