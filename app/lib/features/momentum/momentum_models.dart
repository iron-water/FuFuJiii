import 'dart:collection';

class MomentumCommitment {
  MomentumCommitment({
    required this.id,
    required this.title,
    required this.ruleText,
    required this.verification,
    required List<String> linkedRuleIds,
    required this.createdAtMs,
    required this.activatedAtMs,
    required this.status,
  }) : linkedRuleIds = List.unmodifiable(linkedRuleIds);

  final String id;
  final String title;
  final String ruleText;
  final String verification;
  final List<String> linkedRuleIds;
  final int createdAtMs;
  final int activatedAtMs;
  final String status;

  factory MomentumCommitment.fromMap(Map<dynamic, dynamic> map) {
    _MomentumCodec.expectKeys(map, const {
      'id',
      'title',
      'ruleText',
      'verification',
      'linkedRuleIds',
      'createdAtMs',
      'activatedAtMs',
      'status',
    });
    final id = _MomentumCodec.uuid(map['id'], 'id');
    final title = _MomentumCodec.text(map['title'], 'title', 120);
    final ruleText = _MomentumCodec.text(map['ruleText'], 'ruleText', 1000);
    final verification = _MomentumCodec.string(
      map['verification'],
      'verification',
    );
    if (verification != 'observable' && verification != 'selfReport') {
      throw const FormatException('verification is invalid');
    }
    final linkedRuleIds = _MomentumCodec.uuidList(
      map['linkedRuleIds'],
      'linkedRuleIds',
      20,
    );
    if (verification == 'observable' && linkedRuleIds.isEmpty) {
      throw const FormatException(
        'observable commitments require a linked rule',
      );
    }
    final status = _MomentumCodec.string(map['status'], 'status');
    if (status != 'active' && status != 'archived') {
      throw const FormatException('status is invalid');
    }
    return MomentumCommitment(
      id: id,
      title: title,
      ruleText: ruleText,
      verification: verification,
      linkedRuleIds: linkedRuleIds,
      createdAtMs: _MomentumCodec.nonNegativeInt(
        map['createdAtMs'],
        'createdAtMs',
      ),
      activatedAtMs: _MomentumCodec.nonNegativeInt(
        map['activatedAtMs'],
        'activatedAtMs',
      ),
      status: status,
    );
  }

  Map<String, Object?> toMap() => {
        'id': id,
        'title': title,
        'ruleText': ruleText,
        'verification': verification,
        'linkedRuleIds': linkedRuleIds,
        'createdAtMs': createdAtMs,
        'activatedAtMs': activatedAtMs,
        'status': status,
      };
}

class MomentumPendingVerdict {
  MomentumPendingVerdict({
    required this.id,
    required this.commitmentId,
    required this.source,
    required List<String> evidenceIds,
    required this.createdAtMs,
    required this.status,
    required this.decidedAtMs,
    required this.precedentId,
  }) : evidenceIds = List.unmodifiable(evidenceIds);

  final String id;
  final String commitmentId;
  final String source;
  final List<String> evidenceIds;
  final int createdAtMs;
  final String status;
  final int? decidedAtMs;
  final String? precedentId;

  factory MomentumPendingVerdict.fromMap(Map<dynamic, dynamic> map) {
    _MomentumCodec.expectKeys(map, const {
      'id',
      'commitmentId',
      'source',
      'evidenceIds',
      'createdAtMs',
      'status',
      'decidedAtMs',
      'precedentId',
    });
    final status = _MomentumCodec.string(map['status'], 'status');
    if (!{'pending', 'violation', 'precedent'}.contains(status)) {
      throw const FormatException('status is invalid');
    }
    final decidedAtMs = _MomentumCodec.nullableNonNegativeInt(
      map['decidedAtMs'],
      'decidedAtMs',
    );
    final precedentId = _MomentumCodec.nullableUuid(
      map['precedentId'],
      'precedentId',
    );
    if (status == 'pending' && (decidedAtMs != null || precedentId != null)) {
      throw const FormatException('pending verdict has a decision');
    }
    if (status == 'violation' && (decidedAtMs == null || precedentId != null)) {
      throw const FormatException('violation verdict is malformed');
    }
    if (status == 'precedent' && (decidedAtMs == null || precedentId == null)) {
      throw const FormatException('precedent verdict is malformed');
    }
    return MomentumPendingVerdict(
      id: _MomentumCodec.uuid(map['id'], 'id'),
      commitmentId: _MomentumCodec.uuid(map['commitmentId'], 'commitmentId'),
      source: _MomentumCodec.enumValue(map['source'], 'source', const {
        'observation',
        'selfReport',
        'manual',
      }),
      evidenceIds: _MomentumCodec.stringList(
        map['evidenceIds'],
        'evidenceIds',
        50,
      ),
      createdAtMs: _MomentumCodec.nonNegativeInt(
        map['createdAtMs'],
        'createdAtMs',
      ),
      status: status,
      decidedAtMs: decidedAtMs,
      precedentId: precedentId,
    );
  }

  Map<String, Object?> toMap() => {
        'id': id,
        'commitmentId': commitmentId,
        'source': source,
        'evidenceIds': evidenceIds,
        'createdAtMs': createdAtMs,
        'status': status,
        'decidedAtMs': decidedAtMs,
        'precedentId': precedentId,
      };
}

class MomentumPrecedent {
  MomentumPrecedent({
    required this.id,
    required this.commitmentId,
    required this.description,
    required this.scope,
    required this.sourceVerdictId,
    required this.createdAtMs,
  });

  final String id;
  final String commitmentId;
  final String description;
  final String scope;
  final String sourceVerdictId;
  final int createdAtMs;

  factory MomentumPrecedent.fromMap(Map<dynamic, dynamic> map) {
    _MomentumCodec.expectKeys(map, const {
      'id',
      'commitmentId',
      'description',
      'scope',
      'sourceVerdictId',
      'createdAtMs',
    });
    return MomentumPrecedent(
      id: _MomentumCodec.uuid(map['id'], 'id'),
      commitmentId: _MomentumCodec.uuid(map['commitmentId'], 'commitmentId'),
      description: _MomentumCodec.text(map['description'], 'description', 500),
      scope: _MomentumCodec.enumValue(map['scope'], 'scope', const {
        'commitment',
      }),
      sourceVerdictId: _MomentumCodec.uuid(
        map['sourceVerdictId'],
        'sourceVerdictId',
      ),
      createdAtMs: _MomentumCodec.nonNegativeInt(
        map['createdAtMs'],
        'createdAtMs',
      ),
    );
  }

  Map<String, Object?> toMap() => {
        'id': id,
        'commitmentId': commitmentId,
        'description': description,
        'scope': scope,
        'sourceVerdictId': sourceVerdictId,
        'createdAtMs': createdAtMs,
      };
}

class MomentumVerdict {
  MomentumVerdict({
    required this.id,
    required this.pendingVerdictId,
    required this.commitmentId,
    required this.outcome,
    required this.decidedAtMs,
    required this.precedentId,
  });

  final String id;
  final String pendingVerdictId;
  final String commitmentId;
  final String outcome;
  final int decidedAtMs;
  final String? precedentId;

  factory MomentumVerdict.fromMap(Map<dynamic, dynamic> map) {
    _MomentumCodec.expectKeys(map, const {
      'id',
      'pendingVerdictId',
      'commitmentId',
      'outcome',
      'decidedAtMs',
      'precedentId',
    });
    final outcome = _MomentumCodec.enumValue(map['outcome'], 'outcome', const {
      'violation',
      'precedent',
    });
    final precedentId = _MomentumCodec.nullableUuid(
      map['precedentId'],
      'precedentId',
    );
    if (outcome == 'violation' && precedentId != null) {
      throw const FormatException('violation verdict has a precedent');
    }
    if (outcome == 'precedent' && precedentId == null) {
      throw const FormatException('precedent verdict has no precedent');
    }
    return MomentumVerdict(
      id: _MomentumCodec.uuid(map['id'], 'id'),
      pendingVerdictId: _MomentumCodec.uuid(
        map['pendingVerdictId'],
        'pendingVerdictId',
      ),
      commitmentId: _MomentumCodec.uuid(map['commitmentId'], 'commitmentId'),
      outcome: outcome,
      decidedAtMs: _MomentumCodec.nonNegativeInt(
        map['decidedAtMs'],
        'decidedAtMs',
      ),
      precedentId: precedentId,
    );
  }

  Map<String, Object?> toMap() => {
        'id': id,
        'pendingVerdictId': pendingVerdictId,
        'commitmentId': commitmentId,
        'outcome': outcome,
        'decidedAtMs': decidedAtMs,
        'precedentId': precedentId,
      };
}

class MomentumSnapshot {
  MomentumSnapshot({
    required this.schemaVersion,
    required List<MomentumCommitment> commitments,
    required List<MomentumPendingVerdict> pendingVerdicts,
    required List<MomentumPrecedent> precedents,
    required List<MomentumVerdict> verdicts,
    required this.error,
  })  : commitments = List.unmodifiable(commitments),
        pendingVerdicts = List.unmodifiable(pendingVerdicts),
        precedents = List.unmodifiable(precedents),
        verdicts = List.unmodifiable(verdicts);

  final int schemaVersion;
  final List<MomentumCommitment> commitments;
  final List<MomentumPendingVerdict> pendingVerdicts;
  final List<MomentumPrecedent> precedents;
  final List<MomentumVerdict> verdicts;
  final String? error;

  factory MomentumSnapshot.fromMap(Map<dynamic, dynamic> map) {
    _MomentumCodec.expectAllowedKeys(map, const {
      'schemaVersion',
      'commitments',
      'pendingVerdicts',
      'precedents',
      'verdicts',
      'error',
    });
    if (!map.containsKey('schemaVersion')) {
      throw const FormatException('schemaVersion is missing');
    }
    final schemaVersion = _MomentumCodec.intValue(
      map['schemaVersion'],
      'schemaVersion',
    );
    if (schemaVersion != 1) {
      throw const FormatException('schemaVersion is unsupported');
    }
    return MomentumSnapshot(
      schemaVersion: schemaVersion,
      commitments: _MomentumCodec.optionalMapList(
        map,
        'commitments',
      ).map(MomentumCommitment.fromMap).toList(),
      pendingVerdicts: _MomentumCodec.optionalMapList(
        map,
        'pendingVerdicts',
      ).map(MomentumPendingVerdict.fromMap).toList(),
      precedents: _MomentumCodec.optionalMapList(
        map,
        'precedents',
      ).map(MomentumPrecedent.fromMap).toList(),
      verdicts: _MomentumCodec.optionalMapList(
        map,
        'verdicts',
      ).map(MomentumVerdict.fromMap).toList(),
      error: _MomentumCodec.optionalString(map, 'error'),
    );
  }
}

typedef Commitment = MomentumCommitment;
typedef PendingVerdict = MomentumPendingVerdict;
typedef Precedent = MomentumPrecedent;
typedef Verdict = MomentumVerdict;
typedef Snapshot = MomentumSnapshot;

class _MomentumCodec {
  static void expectKeys(Map<dynamic, dynamic> map, Set<String> expected) {
    if (map.keys.any((key) => key is! String)) {
      throw const FormatException('map contains a non-string key');
    }
    final actual = map.keys.cast<String>().toSet();
    if (actual.length != expected.length || !actual.containsAll(expected)) {
      throw const FormatException('map contains unknown or missing fields');
    }
  }

  static void expectAllowedKeys(
    Map<dynamic, dynamic> map,
    Set<String> allowed,
  ) {
    if (map.keys.any((key) => key is! String)) {
      throw const FormatException('map contains a non-string key');
    }
    final actual = map.keys.cast<String>().toSet();
    if (!actual.every(allowed.contains)) {
      throw const FormatException('map contains unknown fields');
    }
  }

  static String string(Object? value, String field) {
    if (value is! String) throw FormatException('$field must be a string');
    return value;
  }

  static String text(Object? value, String field, int maxLength) {
    final raw = string(value, field);
    final trimmed = raw.trim();
    if (trimmed.isEmpty || trimmed.length > maxLength || raw != trimmed) {
      throw FormatException('$field length is invalid');
    }
    return trimmed;
  }

  static String uuid(Object? value, String field) {
    final raw = string(value, field);
    if (!RegExp(
      r'^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$',
    ).hasMatch(raw)) {
      throw FormatException('$field must be a UUID');
    }
    return raw.toLowerCase();
  }

  static String? nullableUuid(Object? value, String field) =>
      value == null ? null : uuid(value, field);

  static int intValue(Object? value, String field) {
    if (value is! int) throw FormatException('$field must be an integer');
    return value;
  }

  static int nonNegativeInt(Object? value, String field) {
    final result = intValue(value, field);
    if (result < 0) throw FormatException('$field must be non-negative');
    return result;
  }

  static int? nullableNonNegativeInt(Object? value, String field) =>
      value == null ? null : nonNegativeInt(value, field);

  static String enumValue(Object? value, String field, Set<String> allowed) {
    final result = string(value, field);
    if (!allowed.contains(result)) throw FormatException('$field is invalid');
    return result;
  }

  static List<String> stringList(Object? value, String field, int maxLength) {
    if (value is! List) throw FormatException('$field must be a list');
    if (value.length > maxLength) throw FormatException('$field is too long');
    final result = value.map((item) {
      final text = string(item, field);
      if (text.isEmpty) throw FormatException('$field contains an empty ID');
      return text;
    }).toList();
    if (result.toSet().length != result.length) {
      throw FormatException('$field contains duplicates');
    }
    return result;
  }

  static List<String> uuidList(Object? value, String field, int maxLength) {
    final result = stringList(
      value,
      field,
      maxLength,
    ).map((item) => uuid(item, field)).toList();
    if (result.toSet().length != result.length) {
      throw FormatException('$field contains duplicate UUIDs');
    }
    return result;
  }

  static List<Map<dynamic, dynamic>> optionalMapList(
    Map<dynamic, dynamic> map,
    String field,
  ) {
    if (!map.containsKey(field)) return const [];
    final value = map[field];
    if (value is! List) throw FormatException('$field must be a list');
    return value.map((item) {
      if (item is! Map) {
        throw FormatException('$field contains an invalid item');
      }
      return item.cast<dynamic, dynamic>();
    }).toList();
  }

  static String? optionalString(Map<dynamic, dynamic> map, String field) {
    if (!map.containsKey(field) || map[field] == null) return null;
    return string(map[field], field);
  }
}

UnmodifiableListView<T> immutableList<T>(Iterable<T> values) =>
    UnmodifiableListView<T>(List<T>.from(values));
