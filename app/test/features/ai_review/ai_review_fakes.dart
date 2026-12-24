import 'dart:async';
import 'dart:convert';

import 'package:mindful/features/ai_policy/ai_policy_config_store.dart';
import 'package:mindful/features/ai_policy/ai_policy_models.dart';
import 'package:mindful/features/ai_policy/ai_policy_transport.dart';
import 'package:mindful/features/ai_review/ai_review_controller.dart';
import 'package:mindful/features/supervision/supervision_api.dart';

const reviewConfig = AiPolicyConfig(
  fullEndpointUrl: 'https://review.example.invalid/v1/chat/completions',
  model: 'review-test',
);
const sessionKey = 'SYNTHETIC_SESSION_KEY';
const allowedPackage = 'org.allowed.app';
const hiddenPackage = 'org.hidden.app';

Map<String, dynamic> reviewMap({bool empty = false}) => {
      'schemaVersion': 1,
      'summary': '当前信息有限，建议先保留明确安排。',
      'limitations': ['记录不代表完整使用时长。'],
      'suggestions': empty
          ? <Object>[]
          : [
              {
                'title': '留出学习时间',
                'reason': '按你填写的安排调整。',
                'nextGoal': '明天安排20分钟学习'
              },
            ],
    };
String reviewJson({bool empty = false}) => jsonEncode(reviewMap(empty: empty));

SupervisionRule reviewRule(
        {String id = 'PRIVATE_RULE_ID',
        String title = '学习时段',
        String kind = 'task',
        String package = ''}) =>
    SupervisionRule(
        id: id,
        title: title,
        kind: kind,
        packageName: package,
        startsAtMs: 1000,
        endsAtMs: 2000,
        enabled: false,
        cooldownMinutes: 10);

SupervisionObservation reviewObservation(
        {String id = 'PRIVATE_RECORD_ID',
        String session = 'PRIVATE_SESSION_ID',
        String package = allowedPackage,
        int at = 87654321,
        String kind = 'foreground'}) =>
    SupervisionObservation(
        id: id,
        sessionId: session,
        atMs: at,
        elapsedMs: at,
        kind: kind,
        packageName: package,
        reason: 'PRIVATE_REASON');

SupervisionSnapshot reviewSnapshot(
        {List<SupervisionRule> rules = const [],
        List<SupervisionObservation> observations = const [],
        bool enabled = false,
        bool running = false}) =>
    SupervisionSnapshot(
        schemaVersion: 1,
        enabled: enabled,
        rules: rules,
        events: const [
          SupervisionEvent(
              id: 'PRIVATE_EVENT_ID',
              ruleId: 'PRIVATE_RULE_ID',
              atMs: 87654321,
              title: 'PRIVATE_TITLE',
              message: 'PRIVATE_BODY',
              packageName: hiddenPackage)
        ],
        usageAccess: true,
        notificationsAllowed: true,
        serviceRunning: running,
        lastObservedPackage: hiddenPackage,
        lastObservedAtMs: 87654321,
        observations: observations,
        feedback: const [
          SupervisionFeedback(
              operationId: 'PRIVATE_FEEDBACK_ID',
              ruleId: 'PRIVATE_RULE_ID',
              ruleVersion: 'PRIVATE_VERSION',
              action: 'allow',
              atMs: 87654321,
              untilMs: 87654399)
        ]);

class ReviewStore implements AiPolicyConfigStore {
  AiPolicyConfig value = reviewConfig;
  int saves = 0;
  Object? failure;
  Completer<AiPolicyConfig>? loadGate;
  @override
  Future<AiPolicyConfig> load() async =>
      loadGate == null ? value : await loadGate!.future;
  @override
  Future<void> save(AiPolicyConfig config) async {
    saves++;
    if (failure != null) throw failure!;
    value = config;
  }
}

class ReviewSupervision extends SupervisionApi {
  SupervisionSnapshot value = reviewSnapshot();
  int reads = 0;
  int writes = 0;
  bool fail = false;
  Future<SupervisionSnapshot> Function()? read;
  @override
  Future<SupervisionSnapshot> getSnapshot() async {
    reads++;
    if (fail) throw StateError(sessionKey);
    return read == null ? value : await read!();
  }

  @override
  Future<SupervisionSnapshot> saveRules(List<SupervisionRule> rules) async {
    writes++;
    throw StateError('review must not save rules');
  }

  @override
  Future<SupervisionSnapshot> setEnabled(bool enabled) async {
    writes++;
    throw StateError('review must not enable supervision');
  }
}

class ReviewTransport implements AiPolicyTransport {
  final requests = <Map<String, Object>>[];
  final cancellations = <AiPolicyCancellation>[];
  final gates = <Completer<String>>[];
  Object? failure;
  String response = reviewJson();
  @override
  Future<String> generate(
      {required AiPolicyConfig config,
      required String apiKey,
      required Map<String, Object> body,
      required AiPolicyCancellation cancellation}) async {
    requests.add(body);
    cancellations.add(cancellation);
    if (failure != null) throw failure!;
    return gates.isEmpty ? response : await gates.removeAt(0).future;
  }
}

Future<AiReviewController> readyReview(
    {ReviewSupervision? supervision,
    ReviewTransport? transport,
    ReviewStore? store,
    DateTime Function()? clock}) async {
  final controller = AiReviewController(
      supervisionApi: supervision ?? ReviewSupervision(),
      transport: transport ?? ReviewTransport(),
      configStore: store ?? ReviewStore(),
      clock: clock ??
          () => DateTime.fromMillisecondsSinceEpoch(12345, isUtc: true));
  await controller.initialize();
  controller.updateConfig(reviewConfig, sessionKey);
  controller.updateInput('近期要完成阅读与学习安排', {allowedPackage});
  return controller;
}

Map<String, dynamic> requestUser(Map<String, Object> request) =>
    jsonDecode((request['messages'] as List)[1]['content'])
        as Map<String, dynamic>;
