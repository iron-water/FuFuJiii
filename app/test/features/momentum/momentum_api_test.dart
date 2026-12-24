import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/momentum/momentum_api.dart';

const commitmentId = '00000000-0000-4000-8000-000000000001';
const pendingId = '00000000-0000-4000-8000-000000000002';
const operationId = '00000000-0000-4000-8000-000000000003';
const verdictId = '00000000-0000-4000-8000-000000000004';
const precedentId = '00000000-0000-4000-8000-000000000005';

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();

  Map<String, Object?> snapshotMap() => {
        'schemaVersion': 1,
        'commitments': [
          {
            'id': commitmentId,
            'title': 'Read',
            'ruleText': 'Read every evening',
            'verification': 'observable',
            'linkedRuleIds': [commitmentId],
            'createdAtMs': 10,
            'activatedAtMs': 10,
            'status': 'active',
          },
        ],
        'pendingVerdicts': [
          {
            'id': pendingId,
            'commitmentId': commitmentId,
            'source': 'observation',
            'evidenceIds': ['usage-1'],
            'createdAtMs': 20,
            'status': 'pending',
            'decidedAtMs': null,
            'precedentId': null,
          },
        ],
        'precedents': <Object?>[],
        'verdicts': <Object?>[],
        'error': null,
      };

  test('snapshot strictly parses and defaults missing lists to empty', () {
    final raw = snapshotMap();
    final commitment = (raw['commitments']! as List).single as Map;
    final snapshot = MomentumSnapshot.fromMap({
      'schemaVersion': 1,
      'error': null,
    });

    expect(snapshot.commitments, isEmpty);
    expect(snapshot.pendingVerdicts, isEmpty);
    expect(snapshot.precedents, isEmpty);
    expect(snapshot.verdicts, isEmpty);
    expect(
      () => MomentumSnapshot.fromMap({...raw, 'unexpected': true}),
      throwsFormatException,
    );
    expect(
      () => MomentumSnapshot.fromMap({
        ...raw,
        'commitments': [
          {...commitment, 'unknown': true},
        ],
      }),
      throwsFormatException,
    );
  });

  test('models reject malformed values and expose immutable lists', () {
    final raw = snapshotMap();
    final commitment = (raw['commitments']! as List).single as Map;
    final pending = (raw['pendingVerdicts']! as List).single as Map;
    final snapshot = MomentumSnapshot.fromMap(raw);
    expect(snapshot.commitments.single.id, commitmentId);
    expect(snapshot.pendingVerdicts.single.status, 'pending');
    expect(
      () => snapshot.commitments.add(
        MomentumCommitment(
          id: commitmentId,
          title: 'Other',
          ruleText: 'Other',
          verification: 'selfReport',
          linkedRuleIds: const [],
          createdAtMs: 1,
          activatedAtMs: 1,
          status: 'active',
        ),
      ),
      throwsUnsupportedError,
    );
    expect(
      () => MomentumCommitment.fromMap({...commitment, 'id': 'bad'}),
      throwsFormatException,
    );
    expect(
      () => MomentumPendingVerdict.fromMap({
        ...pending,
        'status': 'pending',
        'decidedAtMs': 10,
      }),
      throwsFormatException,
    );
  });

  test('API sends StandardMessageCodec maps for all five methods', () async {
    const channel = MethodChannel('test.fufujiii.momentum');
    final calls = <MethodCall>[];
    final messenger =
        TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger;
    messenger.setMockMethodCallHandler(channel, (call) async {
      calls.add(call);
      return snapshotMap();
    });
    addTearDown(() => messenger.setMockMethodCallHandler(channel, null));

    final api = MomentumApi(channel: channel);
    await api.getSnapshot();
    await api.createCommitment(
      operationId: operationId,
      title: 'Read',
      ruleText: 'Read every evening',
      verification: 'observable',
      linkedRuleIds: [commitmentId],
    );
    await api.raisePendingVerdict(
      operationId: operationId,
      commitmentId: commitmentId,
      source: 'observation',
      evidenceIds: const ['usage-1'],
    );
    await api.decideVerdict(
      operationId: operationId,
      verdictId: verdictId,
      pendingVerdictId: pendingId,
      outcome: 'violation',
    );
    await api.archiveCommitment(
      operationId: operationId,
      commitmentId: commitmentId,
    );

    expect(calls.map((call) => call.method), [
      'getSnapshot',
      'createCommitment',
      'raisePendingVerdict',
      'decideVerdict',
      'archiveCommitment',
    ]);
    expect(calls.first.arguments, isNull);
    expect(calls[1].arguments, {
      'operationId': operationId,
      'title': 'Read',
      'ruleText': 'Read every evening',
      'verification': 'observable',
      'linkedRuleIds': [commitmentId],
    });
    expect(calls[3].arguments, {
      'operationId': operationId,
      'verdictId': verdictId,
      'pendingVerdictId': pendingId,
      'outcome': 'violation',
      'precedentId': null,
      'precedentDescription': null,
    });
  });

  test('API rejects invalid IDs and empty native responses', () async {
    const channel = MethodChannel('test.fufujiii.momentum.invalid');
    final messenger =
        TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger;
    messenger.setMockMethodCallHandler(channel, (_) async => null);
    addTearDown(() => messenger.setMockMethodCallHandler(channel, null));
    final api = MomentumApi(channel: channel);

    await expectLater(api.getSnapshot(), throwsA(isA<PlatformException>()));
    await expectLater(
      api.archiveCommitment(operationId: 'bad', commitmentId: commitmentId),
      throwsArgumentError,
    );
    await expectLater(
      api.decideVerdict(
        operationId: operationId,
        verdictId: verdictId,
        pendingVerdictId: pendingId,
        outcome: 'precedent',
      ),
      throwsArgumentError,
    );
  });

  test('UUID helpers produce version four UUIDs', () {
    expect(
      createMomentumOperationId(),
      matches(
        RegExp(
          r'^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$',
        ),
      ),
    );
    expect(createMomentumVerdictId(), isNot(createMomentumPrecedentId()));
  });
}
