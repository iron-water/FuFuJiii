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
import 'package:flutter_animate/flutter_animate.dart';
import 'package:intl/intl.dart';
import 'package:mindful/core/enums/app_theme_mode.dart';

class AppConstants {
  // App Defaults
  static const defaultThemeMode = AppThemeMode.system;
  static const defaultMaterialColor = "Indigo";
  static const defaultLocale = "zh";
  static const defaultUsername = "机主";
  static const defaultCurve = Curves.fastEaseInToSlowEaseOut;
  static const defaultAnimDuration = Duration(milliseconds: 350);

  // Custom packages
  static const removedAppPackage = "com.android.removed";
  static const tetheringAppPackage = "com.android.tethering";

  /// Upstream source attribution only; not a FuFuJiii support or privacy endpoint.
  static const githubUrl = "https://github.com/akaMrNagar/Mindful/";

  /// Returns localized list of days in a week in short
  ///  e.g., ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"]
  static List<String> daysShort(BuildContext context) {
    List<String> shortDays = [];

    final firstMonday = DateTime(0, 1, 2);
    for (int i = 1; i <= 7; i++) {
      String shortDay = DateFormat.E(
        Localizations.localeOf(context).languageCode,
      ).format(firstMonday.add(i.days));
      shortDays.add(shortDay);
    }

    return shortDays;
  }
}
