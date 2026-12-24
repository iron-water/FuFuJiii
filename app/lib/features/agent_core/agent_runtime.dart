import 'package:mindful/features/ai_policy/ai_policy_models.dart';

import 'agent_conversation.dart';
import 'agent_http_transport.dart';
import 'agent_ports.dart';
import 'agent_runner.dart';
import 'agent_sandbox_port.dart';

/// Production assembly for the single local Agent.
///
/// The caller must provide a today-usage reader backed by the existing app
/// provider. The model key is held only by the transport instance and is never
/// persisted by this module.
class AgentRuntime {
  AgentRuntime({
    required AiPolicyConfig config,
    required String apiKey,
    required Future<Map<String, Object?>> Function() readTodayUsage,
    AgentSupervisionPort? supervision,
    AgentNotificationPort? notifications,
    AgentDevicePort? device,
    AgentShizukuPort? shizuku,
    AgentPermissionPort? permissions,
    AgentSandboxPort? sandbox,
    bool attachMomentum = true,
    AgentModelTransport? transport,
    List<Map<String, Object?>>? initialMessages,
  }) : conversation = AgentConversation(
          transport: transport ??
              HttpAgentModelTransport(config: config, apiKey: apiKey),
          runner: AgentToolRunner(
            ports: AgentPorts(
              supervision: supervision ?? ApiAgentSupervisionPort(),
              notifications: notifications ?? ApiAgentNotificationPort(),
              device: device ?? ApiAgentDevicePort(),
              usage: CallbackAgentUsagePort(readTodayUsage),
              shizuku: shizuku ?? ApiAgentShizukuPort(),
              permissions: permissions ?? ApiAgentPermissionPort(),
              sandbox: sandbox ?? ApiAgentSandboxPort(),
              momentum: attachMomentum ? ApiAgentMomentumPort() : null,
            ),
          ),
          model: config.model,
          initialMessages: initialMessages,
        );

  final AgentConversation conversation;

  void dispose() => conversation.dispose();
}
