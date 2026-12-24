import 'dart:convert';

import 'package:flutter_test/flutter_test.dart';
import 'package:mindful/features/ai_policy/ai_policy_models.dart';
import 'package:mindful/features/ai_review/ai_review_models.dart';
import 'package:mindful/features/ai_review/ai_review_request.dart';

import 'ai_review_fakes.dart';

void main() {
  test(
      'strict output supports empty suggestions and inclusive length boundaries',
      () {
    final empty = AiReviewResult.parse(reviewJson(empty: true));
    expect(empty.suggestions, isEmpty);
    final parsed = AiReviewResult.fromMap({
      'schemaVersion': 1,
      'summary': 's' * 800,
      'limitations': List.filled(5, 'l' * 200),
      'suggestions': List.generate(
          5,
          (_) =>
              {'title': 't' * 80, 'reason': 'r' * 300, 'nextGoal': 'g' * 1000}),
    });
    expect(parsed.summary.length, 800);
    expect(parsed.suggestions.length, 5);
    expect(parsed.limitations.length, 5);
  });

  test(
      'rejects unknown fields, wrong schema/types, empty text, overflow and envelopes',
      () {
    final bad = <String>[
      '```json\n${reviewJson()}\n```',
      '[]',
      'null',
      'PRIVATE_PROVIDER_BODY',
      jsonEncode({...reviewMap(), 'schemaVersion': 1.0}),
      jsonEncode({...reviewMap(), 'schemaVersion': 2}),
      jsonEncode({...reviewMap(), 'extra': true}),
      jsonEncode({...reviewMap()}..remove('summary')),
      for (final summary in ['', '   ', null, 1, 'x' * 801])
        jsonEncode({...reviewMap(), 'summary': summary}),
      for (final limits in [
        null,
        {},
        [''],
        [' '],
        [1],
        ['x' * 201],
        List.filled(6, 'limit')
      ])
        jsonEncode({...reviewMap(), 'limitations': limits}),
      for (final suggestions in [
        null,
        {},
        [null],
        List.filled(6, reviewMap()['suggestions'][0])
      ])
        jsonEncode({...reviewMap(), 'suggestions': suggestions}),
    ];
    for (final mutation in <Map<String, dynamic>>[
      {'title': ''},
      {'reason': ' '},
      {'nextGoal': ''},
      {'title': 't' * 81},
      {'reason': 'r' * 301},
      {'nextGoal': 'g' * 1001},
      {'title': 1},
      {'reason': null},
      {'nextGoal': []},
      {'extra': true},
    ]) {
      final item = Map<String, dynamic>.from(reviewMap()['suggestions'][0]);
      bad.add(jsonEncode({
        ...reviewMap(),
        'suggestions': [
          {...item, ...mutation}
        ]
      }));
    }
    for (final raw in bad) {
      expect(
          () => AiReviewResult.parse(raw),
          throwsA(isA<AiPolicyException>()
              .having((error) => error.code, 'fixed code', 'invalid_review')
              .having((error) => error.message, 'safe error',
                  isNot(contains('PRIVATE_')))));
    }
  });

  test('result copies provider collections and exposes immutable nested output',
      () {
    final raw = reviewMap();
    final parsed = AiReviewResult.fromMap(raw);
    (raw['limitations'] as List)[0] = 'changed';
    raw['suggestions'][0]['nextGoal'] = 'changed';
    (raw['suggestions'] as List).clear();
    expect(parsed.limitations.single, '记录不代表完整使用时长。');
    expect(parsed.suggestions.single.nextGoal, '明天安排20分钟学习');
    expect(() => parsed.limitations[0] = 'changed', throwsUnsupportedError);
    expect(() => parsed.suggestions.clear(), throwsUnsupportedError);
  });

  test('request sends only rule subset without IDs and exact opt-in aggregates',
      () {
    final snapshot = reviewSnapshot(rules: [
      reviewRule(),
      reviewRule(
          id: 'PRIVATE_ALLOWED_ID', kind: 'avoidApp', package: allowedPackage),
      reviewRule(
          id: 'PRIVATE_HIDDEN_ID',
          kind: 'avoidApp',
          package: hiddenPackage,
          title: 'HIDDEN_TITLE')
    ], observations: [
      reviewObservation(),
      reviewObservation(package: hiddenPackage)
    ]);
    Map<String, Object> build(bool include) => buildAiReviewRequest(
        config: reviewConfig,
        goal: '学习安排',
        snapshot: snapshot,
        allowedPackages: {allowedPackage, 'org.zed.app'},
        now: DateTime.fromMillisecondsSinceEpoch(12345, isUtc: true),
        includeLocalContext: include);
    final off = requestUser(build(false));
    expect(off.keys.toSet(), {
      'goal',
      'nowMs',
      'timezoneOffsetMinutes',
      'baseRules',
      'allowedPackageNames'
    });
    expect(off['allowedPackageNames'], [allowedPackage, 'org.zed.app']);
    expect(off['nowMs'], 12345);
    final rules = off['baseRules'] as List;
    expect(rules.length, 2);
    expect(rules.first.keys.toSet(), {
      'title',
      'kind',
      'packageName',
      'startsAtMs',
      'endsAtMs',
      'enabled',
      'cooldownMinutes'
    });
    expect(rules[1]['packageName'], allowedPackage);
    final on = build(true);
    final user = requestUser(on);
    expect(user['retainedContextFacts']['foregroundChangesByAllowedPackage'],
        {allowedPackage: 1});
    for (final value in [
      'PRIVATE_',
      hiddenPackage,
      'HIDDEN_TITLE',
      '87654321',
      sessionKey
    ]) {
      expect(jsonEncode(on), isNot(contains(value)));
    }
    expect((on['messages'] as List).first['content'], contains('不是完整安排'));
    expect(() => on['model'] = 'changed', throwsUnsupportedError);
    expect(() => (on['messages'] as List)[1]['content'] = 'changed',
        throwsUnsupportedError);
  });

  test('input bounds reject invalid packages rather than silently sending them',
      () {
    validateAiReviewInput(
        'g' * 4000, Set.from(List.generate(20, (i) => 'org.app$i')));
    for (final packages in [
      {''},
      {'single'},
      {'org.bad-name'},
      {'org..app'},
      {' org.app'},
      {'org.app\n'},
      Set<String>.from(List.generate(21, (i) => 'org.app$i'))
    ]) {
      expect(() => validateAiReviewInput('goal', packages),
          throwsA(isA<AiPolicyException>()));
    }
    for (final goal in ['', ' ', 'g' * 4001]) {
      expect(() => validateAiReviewInput(goal, {}),
          throwsA(isA<AiPolicyException>()));
    }
  });
}
