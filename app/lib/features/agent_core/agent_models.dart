import 'dart:convert';

import 'package:mindful/features/supervision/supervision_api.dart';

enum AgentToolRisk { read, draft, write, permission }

enum AgentToolStatus {
  completed,
  proposed,
  rejected,
  expired,
  stale,
  unavailable,
  pending,
  failed,
}

extension AgentToolStatusValue on AgentToolStatus {
  String get value => name;
}

/// A call received from a model. Arguments are already decoded and are never
/// trusted until the registry validates them.
class AgentToolCall {
  const AgentToolCall({
    required this.toolCallId,
    required this.toolName,
    required this.arguments,
  });

  final String toolCallId;
  final String toolName;
  final Map<String, Object?> arguments;

  Map<String, Object?> toMap() => {
        'id': toolCallId,
        'name': toolName,
        'arguments': arguments,
      };
}

class AgentToolResult {
  const AgentToolResult({
    required this.toolCallId,
    required this.toolName,
    required this.status,
    required this.atMs,
    required this.summary,
    this.localOnlyData = const <String, Object?>{},
    this.modelVisibleSummary,
    this.errorCode,
  });

  final String toolCallId;
  final String toolName;
  final AgentToolStatus status;
  final int atMs;
  final String summary;

  /// Data for a future owner-confirmed local UI. It is never automatically
  /// copied into the next model request.
  final Map<String, Object?> localOnlyData;

  /// Deliberately separate from local data. Null means no local fact was
  /// selected for model context.
  final String? modelVisibleSummary;
  final String? errorCode;

  Map<String, Object?> toMap() => {
        'toolCallId': toolCallId,
        'toolName': toolName,
        'status': status.value,
        'atMs': atMs,
        'summary': summary,
        if (localOnlyData.isNotEmpty) 'localOnlyData': localOnlyData,
        if (modelVisibleSummary != null)
          'modelVisibleSummary': modelVisibleSummary,
        if (errorCode != null) 'errorCode': errorCode,
      };
}

class AgentActionProposal {
  const AgentActionProposal({
    required this.token,
    required this.call,
    required this.toolName,
    required this.risk,
    required this.summary,
    required this.atMs,
    required this.expiresAtMs,
    required this.baseline,
    required this.argumentsDigest,
    this.localOnlyData = const <String, Object?>{},
  });

  final String token;
  final AgentToolCall call;
  final String toolName;
  final AgentToolRisk risk;
  final String summary;
  final int atMs;
  final int expiresAtMs;
  final Object? baseline;
  final String argumentsDigest;
  final Map<String, Object?> localOnlyData;
}

class AgentConfirmation {
  const AgentConfirmation({required this.token, required this.confirmedAtMs});

  final String token;
  final int confirmedAtMs;
}

/// An immutable, bounded representation of a tool result sent to a model.
///
/// [facts] is the only local data selected for model context. Raw local data
/// stays in [AgentToolResult.localOnlyData] and is never copied here.
class AgentToolMessage {
  const AgentToolMessage({
    required this.toolCallId,
    required this.toolName,
    required this.status,
    required this.summary,
    this.facts,
  });

  final String toolCallId;
  final String toolName;
  final AgentToolStatus status;
  final String summary;
  final String? facts;

  Map<String, Object?> toMap() => {
        'toolCallId': toolCallId,
        'toolName': toolName,
        'status': status.value,
        'summary': summary,
        if (facts != null && facts!.isNotEmpty) 'facts': facts,
      };
}

String canonicalJson(Object? value) => jsonEncode(_canonicalize(value));

Object? _canonicalize(Object? value) {
  if (value is Map) {
    final entries = value.entries
        .map((entry) =>
            MapEntry(entry.key.toString(), _canonicalize(entry.value)))
        .toList()
      ..sort((a, b) => a.key.compareTo(b.key));
    return <String, Object?>{
      for (final entry in entries) entry.key: entry.value
    };
  }
  if (value is List) return value.map(_canonicalize).toList(growable: false);
  return value;
}

String rulesDigest(List<SupervisionRule> rules) => canonicalJson(
      rules.map((rule) => rule.toMap()).toList(growable: false),
    );
