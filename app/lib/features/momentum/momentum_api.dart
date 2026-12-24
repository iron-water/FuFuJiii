import 'dart:math';

import 'package:flutter/services.dart';

import 'momentum_models.dart';

export 'momentum_models.dart';

/// Flutter client for the native Momentum v1 store. It has no local cache.
class MomentumApi {
  MomentumApi({MethodChannel? channel})
      : _channel = channel ?? const MethodChannel('fufujiii.momentum.v1');

  final MethodChannel _channel;

  Future<MomentumSnapshot> getSnapshot() async =>
      _parseSnapshot(await _channel.invokeMethod<Object?>('getSnapshot'));

  Future<MomentumSnapshot> createCommitment({
    required String operationId,
    required String title,
    required String ruleText,
    required String verification,
    required List<String> linkedRuleIds,
  }) async {
    final arguments = <String, Object?>{
      'operationId': _uuid(operationId, 'operationId'),
      'title': _text(title, 'title', 120),
      'ruleText': _text(ruleText, 'ruleText', 1000),
      'verification': _enumValue(verification, 'verification', const {
        'observable',
        'selfReport',
      }),
      'linkedRuleIds': _uuidList(linkedRuleIds, 'linkedRuleIds', 20),
    };
    if (arguments['verification'] == 'observable' &&
        (arguments['linkedRuleIds'] as List).isEmpty) {
      throw ArgumentError('observable commitments require a linked rule');
    }
    return _parseSnapshot(
      await _channel.invokeMethod<Object?>('createCommitment', arguments),
    );
  }

  Future<MomentumSnapshot> raisePendingVerdict({
    required String operationId,
    required String commitmentId,
    required String source,
    required List<String> evidenceIds,
  }) async =>
      _parseSnapshot(
        await _channel.invokeMethod<Object?>('raisePendingVerdict', {
          'operationId': _uuid(operationId, 'operationId'),
          'commitmentId': _uuid(commitmentId, 'commitmentId'),
          'source': _enumValue(source, 'source', const {
            'observation',
            'selfReport',
            'manual',
          }),
          'evidenceIds': _stringList(evidenceIds, 'evidenceIds', 50),
        }),
      );

  Future<MomentumSnapshot> decideVerdict({
    required String operationId,
    required String verdictId,
    required String pendingVerdictId,
    required String outcome,
    String? precedentId,
    String? precedentDescription,
  }) async {
    final normalizedOutcome = _enumValue(outcome, 'outcome', const {
      'violation',
      'precedent',
    });
    final normalizedPrecedentId =
        precedentId == null ? null : _uuid(precedentId, 'precedentId');
    final normalizedDescription = precedentDescription == null
        ? null
        : _text(precedentDescription, 'precedentDescription', 500);
    if (normalizedOutcome == 'precedent' &&
        (normalizedPrecedentId == null || normalizedDescription == null)) {
      throw ArgumentError(
        'precedent outcome requires precedentId and precedentDescription',
      );
    }
    if (normalizedOutcome == 'violation' &&
        (normalizedPrecedentId != null || normalizedDescription != null)) {
      throw ArgumentError('violation outcome cannot contain precedent fields');
    }
    return _parseSnapshot(
      await _channel.invokeMethod<Object?>('decideVerdict', {
        'operationId': _uuid(operationId, 'operationId'),
        'verdictId': _uuid(verdictId, 'verdictId'),
        'pendingVerdictId': _uuid(pendingVerdictId, 'pendingVerdictId'),
        'outcome': normalizedOutcome,
        'precedentId': normalizedPrecedentId,
        'precedentDescription': normalizedDescription,
      }),
    );
  }

  Future<MomentumSnapshot> archiveCommitment({
    required String operationId,
    required String commitmentId,
  }) async =>
      _parseSnapshot(
        await _channel.invokeMethod<Object?>('archiveCommitment', {
          'operationId': _uuid(operationId, 'operationId'),
          'commitmentId': _uuid(commitmentId, 'commitmentId'),
        }),
      );
}

MomentumSnapshot _parseSnapshot(Object? value) {
  if (value == null) {
    throw PlatformException(
      code: 'empty_snapshot',
      message: 'Momentum 原生接口未返回最新状态。',
    );
  }
  if (value is! Map) {
    throw const FormatException('Momentum snapshot must be a map');
  }
  return MomentumSnapshot.fromMap(value.cast<dynamic, dynamic>());
}

String _uuid(String value, String field) {
  if (!RegExp(
    r'^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$',
  ).hasMatch(value)) {
    throw ArgumentError.value(value, field, '必须为 UUID');
  }
  return value.toLowerCase();
}

String _text(String value, String field, int maxLength) {
  final trimmed = value.trim();
  if (trimmed.isEmpty || trimmed.length > maxLength) {
    throw ArgumentError.value(value, field, '长度无效');
  }
  return trimmed;
}

String _enumValue(String value, String field, Set<String> allowed) {
  if (!allowed.contains(value)) {
    throw ArgumentError.value(value, field, '值无效');
  }
  return value;
}

List<String> _stringList(List<String> values, String field, int maxLength) {
  if (values.length > maxLength || values.any((value) => value.isEmpty)) {
    throw ArgumentError.value(values, field, '列表无效');
  }
  if (values.toSet().length != values.length) {
    throw ArgumentError.value(values, field, '列表包含重复项');
  }
  return List.unmodifiable(values);
}

List<String> _uuidList(List<String> values, String field, int maxLength) {
  final result = values.map((value) => _uuid(value, field)).toList();
  if (result.length > maxLength || result.toSet().length != result.length) {
    throw ArgumentError.value(values, field, 'UUID 列表无效');
  }
  return List.unmodifiable(result);
}

String createMomentumUuid() {
  final random = Random.secure();
  final bytes = List<int>.generate(16, (_) => random.nextInt(256));
  bytes[6] = (bytes[6] & 0x0f) | 0x40;
  bytes[8] = (bytes[8] & 0x3f) | 0x80;
  final hex =
      bytes.map((value) => value.toRadixString(16).padLeft(2, '0')).join();
  return '${hex.substring(0, 8)}-${hex.substring(8, 12)}-'
      '${hex.substring(12, 16)}-${hex.substring(16, 20)}-${hex.substring(20)}';
}

String createMomentumOperationId() => createMomentumUuid();

String createMomentumVerdictId() => createMomentumUuid();

String createMomentumPrecedentId() => createMomentumUuid();
