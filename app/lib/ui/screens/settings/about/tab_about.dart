/*
 *
 *  * Copyright (c) 2024 Mindful (https://github.com/akaMrNagar/Mindful)
 *  * Author : Pawan Nagar (https://github.com/akaMrNagar)
 *  *
 *  * This source code is licensed under the GPL-2.0 license license found in the
 *  * LICENSE file in the root directory of this source tree.
 *
 */

import 'dart:math';

import 'package:fluentui_system_icons/fluentui_system_icons.dart';
import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:mindful/config/navigation/app_routes.dart';
import 'package:mindful/core/enums/item_position.dart';
import 'package:mindful/core/extensions/ext_build_context.dart';
import 'package:mindful/core/extensions/ext_num.dart';
import 'package:mindful/core/extensions/ext_widget.dart';
import 'package:mindful/core/services/method_channel_service.dart';
import 'package:mindful/config/app_constants.dart';
import 'package:mindful/ui/common/breathing_widget.dart';
import 'package:mindful/ui/common/default_list_tile.dart';
import 'package:mindful/ui/common/fufujiii_mark.dart';
import 'package:mindful/ui/common/content_section_header.dart';
import 'package:mindful/ui/common/sliver_app_version_info.dart';
import 'package:mindful/ui/common/styled_text.dart';
import 'package:mindful/ui/common/sliver_tabs_bottom_padding.dart';

class TabAbout extends ConsumerWidget {
  const TabAbout({super.key});

  @override
  Widget build(BuildContext context, WidgetRef ref) {
    return CustomScrollView(
      physics: const BouncingScrollPhysics(),
      slivers: [
        const SliverAppVersionInfo(),
        BreathingWidget(
          dimension: min(360, MediaQuery.of(context).size.width * 0.7),
          child: const Center(child: FuFuJiiiMark(size: 96)),
        ).sliver,
        const StyledText(
          'FuFuJiii',
          fontSize: 32,
          fontWeight: FontWeight.bold,
        ).centered.sliver,
        StyledText(
          context.locale.mindful_tagline,
          fontSize: 16,
          isSubtitle: true,
        ).centered.sliver,
        24.vSliverBox,
        DefaultListTile(
          position: ItemPosition.fit,
          leadingIcon: FluentIcons.slide_text_20_regular,
          titleText: context.locale.changelog_tile_title,
          subtitleText: context.locale.changelog_tile_subtitle,
          trailing: const Icon(FluentIcons.chevron_right_20_regular),
          onPressed: () =>
              Navigator.of(context).pushNamed(AppRoutes.changeLogsPath),
        ).sliver,
        ContentSectionHeader(title: context.locale.privacy_policy_heading)
            .sliver,
        StyledText(context.locale.privacy_policy_info).sliver,
        ContentSectionHeader(title: context.locale.open_source_heading).sliver,
        // Legal attribution is intentionally separate from FuFuJiii's product identity.
        const SelectableText(
          'Based on Mindful v1.3.5+145.\n'
          'Copyright (c) 2024 Mindful (https://github.com/akaMrNagar/Mindful)\n'
          'Author : Pawan Nagar (https://github.com/akaMrNagar)\n'
          'GNU General Public License v2.0 (GPL-2.0).\n'
          'The original copyright notices and LICENSE are retained in the source.',
        ).sliver,
        12.vSliverBox,
        DefaultListTile(
          position: ItemPosition.fit,
          leadingIcon: FluentIcons.code_20_regular,
          titleText: context.locale.upstream_source_label,
          subtitleText: 'Mindful · GPL-2.0',
          onPressed: () =>
              MethodChannelService.instance.launchUrl(AppConstants.githubUrl),
        ).sliver,
        TextButton(
          onPressed: () =>
              showLicensePage(context: context, applicationName: 'FuFuJiii'),
          child: Text(context.locale.open_source_heading),
        ).sliver,
        const SliverTabsBottomPadding(),
      ],
    );
  }
}
