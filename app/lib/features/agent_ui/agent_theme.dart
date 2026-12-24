import 'package:flutter/material.dart';

/// Design tokens for the Jarvis-style single-agent interface.
///
/// Complements existing Material 3 themes while establishing the spacious,
/// floating-capsule, sci-fi aesthetic inspired by DS-Bot-App.
class AgentTheme {
  const AgentTheme._();

  // Core brand and Jarvis accent colors
  static const Color cyanAccent = Color(0xFF2DD4BF);
  static const Color cyanGlow = Color(0x332DD4BF);
  static const Color indigoAccent = Color(0xFF6366F1);
  static const Color amberWarning = Color(0xFFF59E0B);
  static const Color amberGlow = Color(0x33F59E0B);
  static const Color coralDanger = Color(0xFFEF4444);
  static const Color slateDarkBg = Color(0xFF0B0E14);
  static const Color surfaceCardDark = Color(0xFF131823);
  static const Color surfaceCardDarkHigh = Color(0xFF1B2232);
  static const Color borderSubtleDark = Color(0xFF263044);

  // Dimensions
  static const double cardRadius = 18.0;
  static const double capsuleRadius = 24.0;
  static const double buttonRadius = 14.0;
  static const double roundButtonSize = 46.0;

  static BoxDecoration cardDecoration(
    BuildContext context, {
    Color? color,
    Color? borderColor,
    double radius = cardRadius,
  }) {
    final theme = Theme.of(context);
    final isDark = theme.brightness == Brightness.dark;
    return BoxDecoration(
      color: color ??
          (isDark ? surfaceCardDark : theme.colorScheme.surfaceContainer),
      borderRadius: BorderRadius.circular(radius),
      border: Border.all(
        color: borderColor ??
            (isDark
                ? borderSubtleDark
                : theme.colorScheme.outlineVariant.withValues(alpha: 0.5)),
        width: 1.0,
      ),
    );
  }

  static BoxDecoration floatingCapsuleDecoration(BuildContext context) {
    final theme = Theme.of(context);
    final isDark = theme.brightness == Brightness.dark;
    return BoxDecoration(
      color: isDark
          ? surfaceCardDarkHigh.withValues(alpha: 0.95)
          : theme.colorScheme.surface.withValues(alpha: 0.95),
      borderRadius: BorderRadius.circular(capsuleRadius),
      border: Border.all(
        color: isDark
            ? borderSubtleDark
            : theme.colorScheme.outlineVariant.withValues(alpha: 0.6),
        width: 1.0,
      ),
      boxShadow: [
        BoxShadow(
          color: Colors.black.withValues(alpha: isDark ? 0.35 : 0.08),
          blurRadius: 18.0,
          offset: const Offset(0, 6),
        ),
      ],
    );
  }
}
