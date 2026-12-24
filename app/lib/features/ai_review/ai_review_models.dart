import 'dart:convert';

import 'package:mindful/features/ai_policy/ai_policy_models.dart';

class AiReviewSuggestion {
  const AiReviewSuggestion._(this.title, this.reason, this.nextGoal);
  final String title;
  final String reason;
  final String nextGoal;
}

/// Validated provider output. No mutable provider collections escape parsing.
class AiReviewResult {
  AiReviewResult._(this.summary, List<String> limitations,
      List<AiReviewSuggestion> suggestions)
      : limitations = List.unmodifiable(limitations),
        suggestions = List.unmodifiable(suggestions);

  final String summary;
  final List<String> limitations;
  final List<AiReviewSuggestion> suggestions;

  static const invalid =
      AiPolicyException('invalid_review', 'AI 返回的复盘不符合格式，请重新分析。');

  factory AiReviewResult.parse(String content) {
    try {
      final decoded = jsonDecode(content);
      if (decoded is! Map<String, dynamic>) throw invalid;
      return AiReviewResult.fromMap(decoded);
    } catch (_) {
      throw invalid;
    }
  }

  factory AiReviewResult.fromMap(Map<String, dynamic> value) {
    if (!_keys(value,
            {'schemaVersion', 'summary', 'limitations', 'suggestions'}) ||
        value['schemaVersion'] is! int ||
        value['schemaVersion'] != 1 ||
        !_text(value['summary'], 800) ||
        value['limitations'] is! List ||
        value['suggestions'] is! List) {
      throw invalid;
    }
    final rawLimitations = value['limitations'] as List;
    final rawSuggestions = value['suggestions'] as List;
    if (rawLimitations.length > 5 || rawSuggestions.length > 5) throw invalid;
    final limitations = <String>[];
    for (final item in rawLimitations) {
      if (!_text(item, 200)) throw invalid;
      limitations.add((item as String).trim());
    }
    final suggestions = <AiReviewSuggestion>[];
    for (final item in rawSuggestions) {
      if (item is! Map<String, dynamic> ||
          !_keys(item, {'title', 'reason', 'nextGoal'}) ||
          !_text(item['title'], 80) ||
          !_text(item['reason'], 300) ||
          !_text(item['nextGoal'], 1000)) {
        throw invalid;
      }
      suggestions.add(AiReviewSuggestion._(
          (item['title'] as String).trim(),
          (item['reason'] as String).trim(),
          (item['nextGoal'] as String).trim()));
    }
    return AiReviewResult._(
        (value['summary'] as String).trim(), limitations, suggestions);
  }

  static bool _keys(Map<String, dynamic> map, Set<String> expected) =>
      map.length == expected.length && map.keys.every(expected.contains);

  static bool _text(Object? value, int maxLength) =>
      value is String && value.trim().isNotEmpty && value.length <= maxLength;
}

/// Invalid selections remain visible locally and are rejected, never silently sent.
void validateAiReviewInput(String goal, Set<String> allowedPackages) {
  if (goal.trim().isEmpty || goal.length > 4000) {
    throw const AiPolicyException('invalid_goal', '请填写1到4000字符的目标与近期安排。');
  }
  final packagePattern =
      RegExp(r'^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z][A-Za-z0-9_]*)+$');
  if (allowedPackages.length > 20 ||
      allowedPackages.any((value) =>
          value.length > 255 ||
          packagePattern.matchAsPrefix(value)?.end != value.length)) {
    throw const AiPolicyException(
        'invalid_packages', '最多允许20个不同的合法应用包名；请检查包名格式。');
  }
}
