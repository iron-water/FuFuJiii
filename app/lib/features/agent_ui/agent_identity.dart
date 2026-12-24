import 'dart:math' as math;
import 'package:flutter/material.dart';
import 'agent_theme.dart';

/// The live visual state of the single FuFuJiii Agent.
enum AgentVisualState {
  /// No model/endpoint configured yet.
  unconfigured,

  /// Guarding in background, ready for conversation or tool queries.
  ready,

  /// Currently calling model or evaluating tool receipts.
  thinking,

  /// High-risk action proposed; awaiting explicit owner confirmation.
  awaitingConfirmation,

  /// System permissions or services degraded.
  degraded,
}

class AgentIdentity {
  const AgentIdentity({
    this.name = 'FuFuJiii',
    this.role = '个人终端智能体',
    this.state = AgentVisualState.ready,
  });

  final String name;
  final String role;
  final AgentVisualState state;

  String get statusLabel => switch (state) {
        AgentVisualState.unconfigured => '未配置模型',
        AgentVisualState.ready => '智能体在线 · 待命中',
        AgentVisualState.thinking => '正在思考与处理…',
        AgentVisualState.awaitingConfirmation => '等待机主批准操作',
        AgentVisualState.degraded => '本机部分能力受限',
      };

  Color get statusColor => switch (state) {
        AgentVisualState.unconfigured => Colors.grey,
        AgentVisualState.ready => AgentTheme.cyanAccent,
        AgentVisualState.thinking => AgentTheme.indigoAccent,
        AgentVisualState.awaitingConfirmation => AgentTheme.amberWarning,
        AgentVisualState.degraded => AgentTheme.coralDanger,
      };
}

/// A sci-fi Jarvis-inspired breathing circular emblem representing the single Agent.
class AgentAvatarEmblem extends StatefulWidget {
  const AgentAvatarEmblem({
    super.key,
    this.size = 80.0,
    this.state = AgentVisualState.ready,
    this.onTap,
  });

  final double size;
  final AgentVisualState state;
  final VoidCallback? onTap;

  @override
  State<AgentAvatarEmblem> createState() => _AgentAvatarEmblemState();
}

class _AgentAvatarEmblemState extends State<AgentAvatarEmblem>
    with SingleTickerProviderStateMixin {
  late final AnimationController _controller;

  @override
  void initState() {
    super.initState();
    _controller = AnimationController(
      vsync: this,
      duration: const Duration(seconds: 3),
    )..repeat();
  }

  @override
  void didUpdateWidget(AgentAvatarEmblem oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.state != widget.state) {
      if (widget.state == AgentVisualState.thinking) {
        _controller.duration = const Duration(milliseconds: 1200);
        _controller.repeat();
      } else {
        _controller.duration = const Duration(seconds: 3);
        _controller.repeat();
      }
    }
  }

  @override
  void dispose() {
    _controller.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final primaryColor = switch (widget.state) {
      AgentVisualState.unconfigured => Colors.grey.shade400,
      AgentVisualState.ready => AgentTheme.cyanAccent,
      AgentVisualState.thinking => AgentTheme.indigoAccent,
      AgentVisualState.awaitingConfirmation => AgentTheme.amberWarning,
      AgentVisualState.degraded => AgentTheme.coralDanger,
    };

    Widget emblem = AnimatedBuilder(
      animation: _controller,
      builder: (context, child) {
        return CustomPaint(
          size: Size(widget.size, widget.size),
          painter: _JarvisEmblemPainter(
            progress: _controller.value,
            color: primaryColor,
            state: widget.state,
          ),
        );
      },
    );

    if (widget.onTap != null) {
      emblem = GestureDetector(
        onTap: widget.onTap,
        child: emblem,
      );
    }

    return emblem;
  }
}

class _JarvisEmblemPainter extends CustomPainter {
  _JarvisEmblemPainter({
    required this.progress,
    required this.color,
    required this.state,
  });

  final double progress;
  final Color color;
  final AgentVisualState state;

  @override
  void paint(Canvas canvas, Size size) {
    final center = Offset(size.width / 2, size.height / 2);
    final radius = size.width / 2;

    // Core background glow
    final glowRadius = radius * (0.8 + 0.15 * math.sin(progress * 2 * math.pi));
    final glowPaint = Paint()
      ..shader = RadialGradient(
        colors: [
          color.withValues(alpha: 0.35),
          color.withValues(alpha: 0.0),
        ],
      ).createShader(Rect.fromCircle(center: center, radius: glowRadius));
    canvas.drawCircle(center, glowRadius, glowPaint);

    // Inner solid core
    final innerRadius = radius * 0.42;
    final corePaint = Paint()
      ..shader = RadialGradient(
        colors: [
          color.withValues(alpha: 0.9),
          color.withValues(alpha: 0.5),
        ],
      ).createShader(Rect.fromCircle(center: center, radius: innerRadius));
    canvas.drawCircle(center, innerRadius, corePaint);

    // Concentric orbital rings
    final ringPaint = Paint()
      ..color = color.withValues(alpha: 0.65)
      ..style = PaintingStyle.stroke
      ..strokeWidth = math.max(1.2, size.width * 0.024);

    // Intermediate dashed or segmented ring
    final orbitRadius = radius * 0.72;
    final segmentCount = state == AgentVisualState.thinking ? 6 : 4;
    final sweepAngle = (2 * math.pi / segmentCount) * 0.65;
    final rotationOffset = state == AgentVisualState.thinking
        ? progress * 2 * math.pi
        : (progress * math.pi * 0.25);

    for (int i = 0; i < segmentCount; i++) {
      final startAngle = rotationOffset + i * (2 * math.pi / segmentCount);
      canvas.drawArc(
        Rect.fromCircle(center: center, radius: orbitRadius),
        startAngle,
        sweepAngle,
        false,
        ringPaint,
      );
    }

    // Outer fine tracking ring
    final outerRadius = radius * 0.92;
    final outerPaint = Paint()
      ..color = color.withValues(alpha: 0.3)
      ..style = PaintingStyle.stroke
      ..strokeWidth = 1.0;
    canvas.drawCircle(center, outerRadius, outerPaint);

    // 4 Corner tick marks
    final tickPaint = Paint()
      ..color = color.withValues(alpha: 0.8)
      ..strokeWidth = 1.5;
    for (int i = 0; i < 4; i++) {
      final angle = i * math.pi / 2;
      final p1 = Offset(
        center.dx + (outerRadius - 3) * math.cos(angle),
        center.dy + (outerRadius - 3) * math.sin(angle),
      );
      final p2 = Offset(
        center.dx + (outerRadius + 3) * math.cos(angle),
        center.dy + (outerRadius + 3) * math.sin(angle),
      );
      canvas.drawLine(p1, p2, tickPaint);
    }
  }

  @override
  bool shouldRepaint(covariant _JarvisEmblemPainter oldDelegate) =>
      oldDelegate.progress != progress ||
      oldDelegate.color != color ||
      oldDelegate.state != state;
}
