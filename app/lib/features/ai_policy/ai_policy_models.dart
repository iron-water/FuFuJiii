import 'dart:convert';

import 'package:mindful/features/supervision/supervision_api.dart';

/// Only fixed messages cross the feature boundary; raw provider errors never do.
class AiPolicyException implements Exception {
  const AiPolicyException(this.code, this.message);
  final String code;
  final String message;
  @override
  String toString() => message;
}

class AiPolicyConfig {
  const AiPolicyConfig({this.fullEndpointUrl = '', this.model = ''});
  final String fullEndpointUrl;
  final String model;

  Uri validatedEndpoint() {
    final uri = Uri.tryParse(fullEndpointUrl);
    if (uri == null ||
        uri.scheme != 'https' ||
        uri.host.isEmpty ||
        uri.userInfo.isNotEmpty ||
        uri.hasFragment ||
        model.trim().isEmpty) {
      throw const AiPolicyException(
          'invalid_config', '请填写 HTTPS 完整端点和模型；端点不能包含用户信息或片段。');
    }
    return uri;
  }

  Map<String, String> toMap() =>
      {'fullEndpointUrl': fullEndpointUrl, 'model': model};
}

List<Map<String, Object>> canonicalRules(List<SupervisionRule> rules) =>
    rules.map((rule) => rule.toMap()).toList(growable: false);

bool sameRules(List<SupervisionRule> a, List<SupervisionRule> b) =>
    jsonEncode(canonicalRules(a)) == jsonEncode(canonicalRules(b));

class AiPolicyDraft {
  AiPolicyDraft({required this.summary, required List<SupervisionRule> rules})
      : rules = List.unmodifiable(rules);
  final String summary;
  final List<SupervisionRule> rules;

  static AiPolicyDraft parse(String content, Set<String> allowedPackages) {
    const invalid =
        AiPolicyException('invalid_draft', 'AI 返回的草案不符合规则格式，请重新生成。');
    try {
      final root = jsonDecode(content);
      if (root is! Map<String, dynamic> ||
          !_keys(root, {'schemaVersion', 'summary', 'rules'}) ||
          root['schemaVersion'] is! int ||
          root['schemaVersion'] != 1 ||
          root['summary'] is! String ||
          (root['summary'] as String).length > 500 ||
          root['rules'] is! List) {
        throw invalid;
      }
      final rawRules = root['rules'] as List;
      if (rawRules.isEmpty || rawRules.length > 10) throw invalid;
      final seen = <String>{};
      final rules = <SupervisionRule>[];
      for (final raw in rawRules) {
        if (raw is! Map<String, dynamic> ||
            !_keys(raw, {
              'title',
              'kind',
              'packageName',
              'startsAtMs',
              'endsAtMs',
              'cooldownMinutes',
            })) {
          throw invalid;
        }
        if (raw['title'] is! String ||
            raw['kind'] is! String ||
            raw['packageName'] is! String ||
            raw['startsAtMs'] is! int ||
            raw['endsAtMs'] is! int ||
            raw['cooldownMinutes'] is! int) {
          throw invalid;
        }
        final title = (raw['title'] as String).trim();
        final kind = raw['kind'] as String;
        final package = raw['packageName'] as String;
        final start = raw['startsAtMs'] as int;
        final end = raw['endsAtMs'] as int;
        final cooldown = raw['cooldownMinutes'] as int;
        // DateTime is also bounded so a valid draft can always be previewed.
        if (title.isEmpty ||
            title.length > 120 ||
            start < 0 ||
            end <= start ||
            end > 8640000000000000 ||
            cooldown < 1 ||
            cooldown > 1440 ||
            !{'task', 'avoidApp'}.contains(kind) ||
            (kind == 'task' && package.isNotEmpty) ||
            (kind == 'avoidApp' &&
                (package.isEmpty || !allowedPackages.contains(package)))) {
          throw invalid;
        }
        final identity =
            jsonEncode([title, kind, package, start, end, cooldown]);
        if (!seen.add(identity)) throw invalid;
        rules.add(SupervisionRule(
            id: createFeedbackOperationId(),
            title: title,
            kind: kind,
            packageName: package,
            startsAtMs: start,
            endsAtMs: end,
            enabled: false,
            cooldownMinutes: cooldown));
      }
      return AiPolicyDraft(summary: root['summary'] as String, rules: rules);
    } catch (_) {
      throw invalid;
    }
  }

  static bool _keys(Map<String, dynamic> map, Set<String> keys) =>
      map.length == keys.length && map.keys.every(keys.contains);
}

Map<String, Object> buildAiPolicyRequest(
        {required AiPolicyConfig config,
        required String goal,
        required Set<String> allowedPackages,
        required List<SupervisionRule> baseRules,
        required DateTime now,
        Map<String, Object>? retainedContextFacts}) =>
    {
      'model': config.model.trim(),
      'stream': false,
      'response_format': {'type': 'json_object'},
      'messages': [
        {
          'role': 'system',
          'content': '只输出 JSON 对象，字段严格为 schemaVersion:1、summary:String（最多500字符）、rules:1到10条。'
              '每条只含 title（trim后1到120字符）、kind（task或avoidApp）、packageName、startsAtMs、endsAtMs、cooldownMinutes（整数1到1440）。'
              '时间为非负epoch毫秒，区间[start,end)，end必须大于start。task的packageName必须为空，avoidApp只能使用allowedPackageNames中明确提供的包名。'
              '只建议新增规则，不修改已有规则；不支持周期等能力须在summary说明，不得猜测包名或扩展字段。'
              '可选retainedContextFacts仅为有限保留抽样记录，不能当全天统计或精确时长；未知不等于未使用，不得推断正文或因果。'
        },
        {
          'role': 'user',
          'content': jsonEncode({
            'goal': goal,
            'nowEpochMs': now.millisecondsSinceEpoch,
            'timezoneOffsetMinutes': now.timeZoneOffset.inMinutes,
            'allowedPackageNames': allowedPackages.toList()..sort(),
            'baseRules': canonicalRules(baseRules),
            if (retainedContextFacts != null)
              'retainedContextFacts': retainedContextFacts,
          })
        },
      ],
    };
