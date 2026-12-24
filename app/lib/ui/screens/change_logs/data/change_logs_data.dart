/*
 * Copyright (c) 2024 Mindful (https://github.com/akaMrNagar/Mindful)
 * Author : Pawan Nagar (https://github.com/akaMrNagar)
 * Licensed under GPL-2.0; see LICENSE in the source tree.
 */
import 'package:fluentui_system_icons/fluentui_system_icons.dart';
import 'package:flutter/material.dart';
import 'package:mindful/core/extensions/ext_build_context.dart';
import 'package:mindful/core/services/method_channel_service.dart';

@immutable
class ChangeLog {
  final IconData icon;
  final String label;
  final List<String> bulletPoints;
  final void Function(BuildContext context)? onTap;

  const ChangeLog({
    required this.icon,
    required this.label,
    this.onTap,
    this.bulletPoints = const [],
  });
}

class ChangeLogsData {
  /// Current development information only. Upstream releases are not FuFuJiii history.
  List<dynamic> getFormattedChangeLogs(BuildContext context) => [
    MethodChannelService.instance.deviceInfo.mindfulVersion,
    ChangeLog(
      icon: FluentIcons.info_20_regular,
      label: 'FuFuJiii',
      bulletPoints: [
        context.locale.development_dialog_info,
        context.locale.onboarding_page_permissions_info,
        context.locale.privacy_policy_info,
      ],
    ),
  ];
}
