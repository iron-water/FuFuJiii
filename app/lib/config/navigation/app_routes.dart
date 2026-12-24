/*
 *
 *  * Copyright (c) 2024 Mindful (https://github.com/akaMrNagar/Mindful)
 *  * Author : Pawan Nagar (https://github.com/akaMrNagar)
 *  *
 *  * This source code is licensed under the GPL-2.0 license license found in the
 *  * LICENSE file in the root directory of this source tree.
 *
 */

import 'package:flutter/material.dart';
import 'package:mindful/features/agent_ui/agent_chat_screen.dart';
import 'package:mindful/features/agent_ui/agent_home_screen.dart';
import 'package:mindful/features/agent_ui/agent_settings_screen.dart';
import 'package:mindful/features/assistant_home/assistant_home_screen.dart';
import 'package:mindful/features/ai_policy/ai_policy_screen.dart';
import 'package:mindful/features/ai_review/ai_review_screen.dart';
import 'package:mindful/features/notification_replies/notification_replies_screen.dart';
import 'package:mindful/features/shizuku/shizuku_screen.dart';
import 'package:mindful/core/services/method_channel_service.dart';
import 'package:mindful/ui/permissions/notification_permission_tile.dart';
import 'package:mindful/ui/permissions/usage_access_permission_tile.dart';
import 'package:mindful/ui/permissions/display_overlay_permission_tile.dart';
import 'package:mindful/ui/permissions/alarm_permission_tile.dart';
import 'package:mindful/features/supervision/supervision_screen.dart';
import 'package:mindful/features/supervision/supervision_rule_detail_screen.dart';
import 'package:mindful/features/assistant_home/assistant_permissions_screen.dart';
import 'package:mindful/features/assistant_home/assistant_app_picker_screen.dart';
import 'package:mindful/features/assistant_home/assistant_dnd_help_screen.dart';
import 'package:mindful/features/assistant_home/assistant_notification_history_screen.dart';
import 'package:mindful/features/assistant_home/assistant_sandbox_screen.dart';
import 'package:mindful/core/enums/usage_type.dart';
import 'package:mindful/core/extensions/ext_build_context.dart';
import 'package:mindful/ui/onboarding/onboarding_screen.dart';
import 'package:mindful/ui/screens/active_session/active_session_screen.dart';
import 'package:mindful/ui/screens/app_dashboard/app_dashboard_screen.dart';
import 'package:mindful/ui/screens/change_logs/change_logs_screen.dart';
import 'package:mindful/ui/screens/focus/focus_screen.dart';
import 'package:mindful/ui/screens/home/home_screen.dart';
import 'package:mindful/ui/screens/parental_controls/parental_controls_screen.dart';
import 'package:mindful/ui/screens/restriction_groups/restriction_groups_screen.dart';
import 'package:mindful/ui/screens/settings/settings_screen.dart';
import 'package:mindful/ui/screens/shorts_blocking/shorts_blocking_screen.dart';
import 'package:mindful/ui/screens/notifications/notifications_screen.dart';
import 'package:mindful/ui/screens/websites_blocking/websites_blocking_screen.dart';
import 'package:mindful/ui/splash_screen.dart';

class AppRoutes {
  static const String agentHomePath = '/agentHome';
  static const String agentChatPath = '/agentChat';
  static const String agentSettingsPath = '/agentSettings';
  static const String assistantHomePath = '/assistantHome';
  static const String shizukuPath = '/shizuku';
  static const String permissionsPath = '/permissions';
  static const String ruleDetailPath = '/ruleDetail';
  static const String appPickerPath = '/appPicker';
  static const String sandboxPath = '/sandbox';
  static const String notificationHistoryPath = '/notificationHistory';
  static const String dndHelpPath = '/dndHelp';
  static const String notificationRepliesPath = '/notificationReplies';
  static const String aiReviewPath = '/aiReview';
  static const String aiPolicyPath = '/aiPolicy';
  static const String supervisionPath = '/supervision';
  static const String rootSplashPath = '/';
  static const String onboardingPath = '/onboarding';
  static const String changeLogsPath = '/changeLogs';
  static const String settingsPath = '/settings';

  static const String homePath = '/home';

  /// Keeps the original dashboard/statistics/notifications/bedtime tab semantics.
  static const String legacyHomePath = '/legacyHome';
  static const String activeSessionPath = '/activeSession';
  static const String focusModePath = '/focus';

  static const String parentalControlsPath = '/parentalControls';
  static const String restrictionGroupsPath = '/restrictionGroups';
  static const String shortsBlockingPath = '/shortsBlocking';
  static const String websitesBlockingPath = '/websitesBlocking';

  static const String appDashboardPath = '/appDashboard';
  static const String notificationsPath = '/notifications';

  static final Map<String, Widget Function(BuildContext)> routes = {
    shizukuPath: (context) => ShizukuScreen(
          onOpenSystemSettings: () async {
            if (!context.mounted) return;
            await Navigator.of(context).push<void>(MaterialPageRoute<void>(
              builder: (_) => Scaffold(
                appBar: AppBar(title: const Text('系统权限设置')),
                body: ListView(padding: const EdgeInsets.all(16), children: [
                  const NotificationPermissionTile(),
                  const UsageAccessPermissionTile(),
                  const DisplayOverlayPermissionTile(),
                  if (MethodChannelService.instance.deviceInfo.sdkVersion >= 31)
                    const AlarmPermissionTile(),
                ]),
              ),
            ));
          },
        ),
    notificationRepliesPath: (context) => NotificationRepliesScreen(
          onUseAsGoal: (text) async {
            if (!context.mounted) return;
            await Navigator.of(context).push<void>(MaterialPageRoute<void>(
              builder: (_) => AiPolicyScreen(initialGoal: text),
            ));
          },
          onOpenSupervision: () async {
            if (!context.mounted) return;
            await Navigator.of(context).pushNamed(AppRoutes.supervisionPath);
          },
        ),
    aiReviewPath: (context) => AiReviewScreen(
          onUseSuggestion: (nextGoal, allowedPackages) async {
            if (!context.mounted) return;
            await Navigator.of(context).push<void>(MaterialPageRoute<void>(
              builder: (_) => AiPolicyScreen(
                initialGoal: nextGoal,
                initialAllowedPackages: Set.unmodifiable(allowedPackages),
              ),
            ));
          },
        ),
    aiPolicyPath: (context) => const AiPolicyScreen(),
    supervisionPath: (context) => const SupervisionScreen(),
    agentHomePath: (context) => const AgentHomeScreen(),
    agentChatPath: (context) => const AgentChatScreen(),
    agentSettingsPath: (context) => const AgentSettingsScreen(),
    assistantHomePath: (context) => const AssistantHomeScreen(),
    permissionsPath: (context) => const AssistantPermissionsScreen(),
    // Selection must lead somewhere: hand the chosen packages to the policy
    // draft, otherwise the picker is inert.
    appPickerPath: (context) => AssistantAppPickerScreen(
          onDone: (packages) async {
            if (!context.mounted) return;
            await Navigator.of(context).pushReplacement<void, void>(
              MaterialPageRoute<void>(
                builder: (_) => AiPolicyScreen(
                  initialAllowedPackages: Set<String>.unmodifiable(packages),
                ),
              ),
            );
          },
        ),
    sandboxPath: (context) => const AssistantSandboxScreen(),
    notificationHistoryPath: (context) =>
        const AssistantNotificationHistoryScreen(),
    dndHelpPath: (context) => AssistantDndHelpScreen(),
    // Read the raw argument: `resolveParam` stringifies values and only parses
    // primitives, so an object would always arrive as null.
    ruleDetailPath: (context) {
      final arguments = ModalRoute.of(context)?.settings.arguments;
      final rule = arguments is Map ? arguments['rule'] : arguments;
      return SupervisionRuleDetailScreen.routeFromArgument(rule);
    },

    /// Root
    rootSplashPath: (context) => const SplashScreen(),

    /// Onboarding screen
    onboardingPath: (context) => OnboardingScreen(
          isOnboardingDone:
              context.resolveParam<bool>("isOnboardingDone") ?? false,
        ),

    /// Change logs screen
    changeLogsPath: (context) => const ChangeLogsScreen(),

    /// Settings screen
    settingsPath: (context) => SettingsScreen(
          initialTabIndex: context.resolveParam<int>("tab"),
        ),

    /// Home screen
    legacyHomePath: (context) => HomeScreen(
          initialTabIndex: context.resolveParam<int>("tab"),
        ),
    homePath: (context) {
      final legacyTab = context.resolveParam<int>("tab");
      return legacyTab == null
          ? const AgentHomeScreen()
          : HomeScreen(initialTabIndex: legacyTab);
    },

    /// Parental controls screen
    parentalControlsPath: (context) => const ParentalControlsScreen(),

    /// Restriction groups screen
    restrictionGroupsPath: (context) => const RestrictionGroupsScreen(),

    /// Shorts blocking screen
    shortsBlockingPath: (context) => const ShortsBlockingScreen(),

    /// Websites blocking screen
    websitesBlockingPath: (context) => const WebsitesBlockingScreen(),

    /// Notifications list screen
    notificationsPath: (context) => NotificationsScreen(
          initialTabIndex: context.resolveParam<int>("tab"),
        ),

    /// Focus mode screen
    focusModePath: (context) => FocusScreen(
          initialTabIndex: context.resolveParam<int>("tab"),
        ),

    /// Active focus session screen
    activeSessionPath: (context) => const ActiveSessionScreen(),

    /// App dashboard screen
    appDashboardPath: (context) => AppDashboardScreen(
          packageName: context.resolveParam<String>("package") ?? "",
          initialUsageType: UsageType
              .values[(context.resolveParam<int>("usageType") ?? 0) % 2],
          selectedDay: context.resolveParam<DateTime>("day"),
        ),
  };
}
