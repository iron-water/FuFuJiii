import 'package:flutter/material.dart';

/// Original geometric J mark shared by the product header and onboarding.
/// Matches the 108-unit Android launcher path; notifications use a compact J.
class FuFuJiiiMark extends StatelessWidget {
  const FuFuJiiiMark({super.key, this.size = 64});

  final double size;

  @override
  Widget build(BuildContext context) {
    final colors = Theme.of(context).colorScheme;
    return Semantics(
      label: 'FuFuJiii',
      image: true,
      child: SizedBox.square(
        dimension: size,
        child: DecoratedBox(
          decoration: BoxDecoration(
            color: colors.primary,
            borderRadius: BorderRadius.circular(size * .26),
          ),
          child: CustomPaint(painter: _FuFuJiiiPainter(colors.onPrimary)),
        ),
      ),
    );
  }
}

class _FuFuJiiiPainter extends CustomPainter {
  const _FuFuJiiiPainter(this.color);

  final Color color;

  @override
  void paint(Canvas canvas, Size size) {
    canvas.save();
    canvas.scale(size.width / 108, size.height / 108);
    final path = Path()
      ..moveTo(34, 28)
      ..lineTo(74, 28)
      ..lineTo(74, 62)
      ..cubicTo(74, 77, 64, 86, 51, 86)
      ..cubicTo(37, 86, 28, 77, 28, 63)
      ..lineTo(42, 63)
      ..cubicTo(42, 69, 45, 73, 51, 73)
      ..cubicTo(57, 73, 60, 69, 60, 62)
      ..lineTo(60, 42)
      ..lineTo(34, 42)
      ..close();
    canvas.drawPath(path, Paint()..color = color);
    canvas.restore();
  }

  @override
  bool shouldRepaint(_FuFuJiiiPainter oldDelegate) => oldDelegate.color != color;
}
