import 'package:mindful/features/ai_policy/ai_policy_api.dart';
import 'agent_sandbox_port.dart';
import 'package:mindful/features/momentum/momentum_api.dart';
import 'package:mindful/features/notification_replies/notification_replies_api.dart';
import 'package:mindful/features/shizuku/shizuku_api.dart';
import 'package:mindful/features/supervision/supervision_api.dart';
import 'package:mindful/core/services/method_channel_service.dart';

import 'agent_runner.dart' show AgentUnavailableException;

abstract interface class AgentSupervisionPort {
  Future<SupervisionSnapshot> getSnapshot();
  Future<SupervisionSnapshot> commitDraft({
    required String operationId,
    required List<SupervisionRule> baseRules,
    required List<SupervisionRule> rules,
  });
  Future<SupervisionSnapshot> applyFeedback({
    required String operationId,
    required String ruleId,
    required String ruleVersion,
    required String action,
    int? minutes,
  });
  Future<SupervisionSnapshot> setEnabled(bool enabled);
}

class ApiAgentSupervisionPort implements AgentSupervisionPort {
  ApiAgentSupervisionPort({SupervisionApi? supervision, AiPolicyApi? aiPolicy})
      : _supervision = supervision ?? SupervisionApi(),
        _aiPolicy = aiPolicy ?? AiPolicyApi();

  final SupervisionApi _supervision;
  final AiPolicyApi _aiPolicy;

  @override
  Future<SupervisionSnapshot> getSnapshot() => _supervision.getSnapshot();

  @override
  Future<SupervisionSnapshot> commitDraft({
    required String operationId,
    required List<SupervisionRule> baseRules,
    required List<SupervisionRule> rules,
  }) =>
      _aiPolicy.commitDraft(
        operationId: operationId,
        baseRules: baseRules,
        rules: rules,
      );

  @override
  Future<SupervisionSnapshot> applyFeedback({
    required String operationId,
    required String ruleId,
    required String ruleVersion,
    required String action,
    int? minutes,
  }) =>
      _supervision.applyFeedback(
        operationId: operationId,
        ruleId: ruleId,
        ruleVersion: ruleVersion,
        action: action,
        minutes: minutes,
      );

  @override
  Future<SupervisionSnapshot> setEnabled(bool enabled) =>
      _supervision.setEnabled(enabled);
}

abstract interface class AgentDevicePort {
  Future<Map<String, Object?>> status();
}

class ApiAgentDevicePort implements AgentDevicePort {
  ApiAgentDevicePort({
    SupervisionApi? supervision,
    ShizukuApi? shizuku,
  })  : _supervision = supervision ?? SupervisionApi(),
        _shizuku = shizuku ?? ShizukuApi();

  final SupervisionApi _supervision;
  final ShizukuApi _shizuku;

  @override
  Future<Map<String, Object?>> status() async {
    final snapshot = await _supervision.getSnapshot();
    final shizuku = await _shizuku.getSnapshot();
    return {
      'supervisionEnabled': snapshot.enabled,
      'serviceRunning': snapshot.serviceRunning,
      'usageAccess': snapshot.usageAccess,
      'notificationsAllowed': snapshot.notificationsAllowed,
      'ruleCount': snapshot.rules.length,
      'shizukuState': shizuku.state,
      'shizukuPermissionGranted': shizuku.permissionGranted,
      'shizukuManagerInstalled': shizuku.managerInstalled,
    };
  }
}

abstract interface class AgentNotificationPort {
  Future<ReplyInboxSnapshot> getSnapshot();
  Future<ReplyInboxSnapshot> markReviewed(String id);
}

class ApiAgentNotificationPort implements AgentNotificationPort {
  ApiAgentNotificationPort({NotificationRepliesApi? api})
      : _api = api ?? NotificationRepliesApi();
  final NotificationRepliesApi _api;
  @override
  Future<ReplyInboxSnapshot> getSnapshot() => _api.getSnapshot();
  @override
  Future<ReplyInboxSnapshot> markReviewed(String id) => _api.markReviewed(id);
}

abstract interface class AgentUsagePort {
  Future<Map<String, Object?>> today();
}

/// Adapter contract for the existing today-usage provider. The frontend owner
/// must pass a reader backed by `todaysAppsUsageProvider`; this module does not
/// import Riverpod or construct a second usage source.
class CallbackAgentUsagePort implements AgentUsagePort {
  CallbackAgentUsagePort(this._read);
  final Future<Map<String, Object?>> Function() _read;

  @override
  Future<Map<String, Object?>> today() async {
    final value = await _read();
    if (value.isEmpty) throw const AgentUnavailableException();
    return Map.unmodifiable(value);
  }
}

abstract interface class AgentShizukuPort {
  Future<ShizukuSnapshot> getSnapshot();
}

class ApiAgentShizukuPort implements AgentShizukuPort {
  ApiAgentShizukuPort({ShizukuApi? api}) : _api = api ?? ShizukuApi();
  final ShizukuApi _api;

  @override
  Future<ShizukuSnapshot> getSnapshot() => _api.getSnapshot();
}

abstract interface class AgentPermissionPort {
  Future<Map<String, Object?>> open(String capability);
}

abstract interface class AgentMomentumPort {
  Future<MomentumSnapshot> getSnapshot();
  Future<MomentumSnapshot> createCommitment({
    required String operationId,
    required String title,
    required String ruleText,
    required String verification,
    required List<String> linkedRuleIds,
  });
  Future<MomentumSnapshot> raisePendingVerdict({
    required String operationId,
    required String commitmentId,
    required String source,
    required List<String> evidenceIds,
  });
  Future<MomentumSnapshot> decideVerdict({
    required String operationId,
    required String verdictId,
    required String pendingVerdictId,
    required String outcome,
    String? precedentId,
    String? precedentDescription,
  });
  Future<MomentumSnapshot> archiveCommitment({
    required String operationId,
    required String commitmentId,
  });
}

class ApiAgentMomentumPort implements AgentMomentumPort {
  ApiAgentMomentumPort({MomentumApi? api}) : _api = api ?? MomentumApi();
  final MomentumApi _api;

  @override
  Future<MomentumSnapshot> getSnapshot() => _api.getSnapshot();

  @override
  Future<MomentumSnapshot> createCommitment({
    required String operationId,
    required String title,
    required String ruleText,
    required String verification,
    required List<String> linkedRuleIds,
  }) =>
      _api.createCommitment(
        operationId: operationId,
        title: title,
        ruleText: ruleText,
        verification: verification,
        linkedRuleIds: linkedRuleIds,
      );

  @override
  Future<MomentumSnapshot> raisePendingVerdict({
    required String operationId,
    required String commitmentId,
    required String source,
    required List<String> evidenceIds,
  }) =>
      _api.raisePendingVerdict(
        operationId: operationId,
        commitmentId: commitmentId,
        source: source,
        evidenceIds: evidenceIds,
      );

  @override
  Future<MomentumSnapshot> decideVerdict({
    required String operationId,
    required String verdictId,
    required String pendingVerdictId,
    required String outcome,
    String? precedentId,
    String? precedentDescription,
  }) =>
      _api.decideVerdict(
        operationId: operationId,
        verdictId: verdictId,
        pendingVerdictId: pendingVerdictId,
        outcome: outcome,
        precedentId: precedentId,
        precedentDescription: precedentDescription,
      );

  @override
  Future<MomentumSnapshot> archiveCommitment({
    required String operationId,
    required String commitmentId,
  }) =>
      _api.archiveCommitment(
        operationId: operationId,
        commitmentId: commitmentId,
      );
}

/// Production adapter for the fixed permission entry enum. The return value
/// describes only what this call actually opened/observed; it is not a claim
/// that the user granted anything.
class ApiAgentPermissionPort implements AgentPermissionPort {
  ApiAgentPermissionPort({
    MethodChannelService? methods,
    ShizukuApi? shizuku,
  })  : _methods = methods ?? MethodChannelService.instance,
        _shizuku = shizuku ?? ShizukuApi();

  final MethodChannelService _methods;
  final ShizukuApi _shizuku;

  @override
  Future<Map<String, Object?>> open(String capability) async {
    switch (capability) {
      case 'usageAccess':
        return {
          'opened': true,
          'granted': await _methods.getAndAskUsageAccessPermission(
            askPermissionToo: true,
          ),
        };
      case 'notifications':
        return {
          'opened': true,
          'granted': await _methods.getAndAskNotificationPermission(
            askPermissionToo: true,
          ),
        };
      case 'overlay':
        return {
          'opened': true,
          'granted': await _methods.getAndAskDisplayOverlayPermission(
            askPermissionToo: true,
          ),
        };
      case 'exactAlarms':
        return {
          'opened': true,
          'granted': await _methods.getAndAskExactAlarmPermission(
            askPermissionToo: true,
          ),
        };
      case 'shizuku':
        final snapshot = await _shizuku.requestPermission();
        return {
          'opened': true,
          'granted': snapshot.permissionGranted,
          'state': snapshot.state,
        };
      default:
        throw ArgumentError.value(capability, 'capability', '不支持的权限入口');
    }
  }
}

/// Every dependency used by [AgentToolRunner] is injectable, making the
/// protocol testable without a device, network, or native channel.
class AgentPorts {
  const AgentPorts({
    required this.supervision,
    required this.notifications,
    required this.device,
    required this.usage,
    required this.shizuku,
    required this.permissions,
    this.momentum,
    this.sandbox,
  });

  final AgentSupervisionPort supervision;
  final AgentNotificationPort notifications;
  final AgentDevicePort device;
  final AgentUsagePort usage;
  final AgentShizukuPort shizuku;
  final AgentPermissionPort permissions;
  final AgentMomentumPort? momentum;
  final AgentSandboxPort? sandbox;
}
