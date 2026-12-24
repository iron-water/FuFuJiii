import 'dart:async';

import 'package:flutter/foundation.dart';
import 'package:mindful/features/supervision/supervision_api.dart';
import 'package:mindful/models/usage_model.dart';

class AssistantUsageSample {
  const AssistantUsageSample(
      this.seconds, this.appCount, this.day, this.readAt);

  final int seconds;
  final int appCount;
  final DateTime day;
  final DateTime readAt;
}

/// Shared read-only state for all four tabs. Hidden tabs never own a polling loop.
class AssistantHomeController extends ChangeNotifier {
  AssistantHomeController({
    required SupervisionApi api,
    required Future<Map<String, UsageModel>> Function() readUsage,
    required bool Function() canRead,
  })  : _api = api,
        _readUsage = readUsage,
        _canRead = canRead;

  final SupervisionApi _api;
  final Future<Map<String, UsageModel>> Function() _readUsage;
  final bool Function() _canRead;
  SupervisionSnapshot? snapshot;
  DateTime? snapshotReadAt;
  String? snapshotError;
  bool snapshotStale = true;
  bool snapshotLoading = false;
  AssistantUsageSample? usage;
  String? usageError;
  bool usageStale = true;
  bool usageLoading = false;

  bool _disposed = false;
  bool _visible = false;
  int _tab = 0;
  int _generation = 0;
  Timer? _poll;
  Timer? _midnight;
  Future<void>? _snapshotPending;
  Future<void>? _usagePending;
  int? _snapshotGeneration;
  int? _usageGeneration;
  bool _snapshotQueued = false;
  bool _queuedUsage = false;
  bool _usageQueued = false;

  /// Whether the queued snapshot read was a forced one (conversation tab).
  /// Without this the queued read is dropped, because the drain condition
  /// below only recognises poll-owning tabs.
  bool _queuedForce = false;
  /// Same idea for usage: the conversation tab's forced read must survive an
  /// in-flight dashboard read, which would otherwise drop it because the
  /// replay condition only knows poll-owning tabs.
  bool _usageQueuedForce = false;

  bool get _live => !_disposed && _visible && _canRead();
  bool get _needsSnapshot => _live && _tab != 1;
  bool get _needsUsage =>
      _live && _tab == 0 && !snapshotStale && snapshot?.usageAccess == true;

  bool get usageIsCurrent =>
      !usageStale &&
      !snapshotStale &&
      snapshot?.usageAccess == true &&
      usage != null &&
      sameDay(usage!.day, DateTime.now());

  /// Invalidate in-flight results on route coverage, lifecycle changes and tab switches.
  void activate({required bool visible, required int tab}) {
    if (_disposed || (_visible == visible && _tab == tab)) return;
    _visible = visible;
    _tab = tab;
    _generation++;
    _poll?.cancel();
    _midnight?.cancel();
    _snapshotQueued = false;
    _queuedUsage = false;
    _usageQueued = false;
    _queuedForce = false;
    _usageQueuedForce = false;
    snapshotStale = true;
    usageStale = true;
    snapshotLoading = false;
    usageLoading = false;
    _notify();
    if (_needsSnapshot) {
      unawaited(refresh());
    } else if (_tab == 1 && _visible) {
      // The conversation tab needs current facts for chat requests but must not
      // own a polling loop. Read once on entry, so a chat started here still
      // carries the real supervision status and rules instead of `null`.
      unawaited(refreshSnapshot(force: true));
    }
    _armMidnight();
  }

  Future<void> refresh() => refreshSnapshot(includeUsage: _tab == 0);

  /// [force] bypasses the "this tab owns a poll" guard so one-shot reads can
  /// run on tabs that deliberately do not poll (the conversation tab).
  Future<void> refreshSnapshot(
      {bool includeUsage = false, bool force = false}) {
    if (!force && !_needsSnapshot) return Future<void>.value();
    if (_snapshotPending != null) {
      if (_snapshotGeneration != _generation) {
        _snapshotQueued = true;
        _queuedUsage = _queuedUsage || includeUsage;
        _queuedForce = _queuedForce || force;
      }
      return _snapshotPending!;
    }
    final generation = _generation;
    _snapshotGeneration = generation;
    // Publish the pending Future before listeners run, including synchronous injected failures.
    final future =
        Future<void>.microtask(() => _loadSnapshot(generation, includeUsage));
    _snapshotPending = future;
    return future;
  }

  Future<void> _loadSnapshot(int generation, bool includeUsage) async {
    try {
      // `activate()` bumps generation on every tab/lifecycle change, so this
      // check alone prevents a stale read from publishing into another tab.
      if (!_current(generation)) return;
      snapshotLoading = true;
      _notify();
      final fresh =
          await _api.getSnapshot().timeout(const Duration(seconds: 10));
      if (!_current(generation)) return;
      if (fresh.schemaVersion != 1) throw const FormatException('snapshot');
      // The channel models expose Lists; retain an immutable copy of the observed snapshot.
      snapshot = SupervisionSnapshot(
        schemaVersion: fresh.schemaVersion,
        enabled: fresh.enabled,
        rules: List.unmodifiable(fresh.rules),
        events: List.unmodifiable(fresh.events),
        usageAccess: fresh.usageAccess,
        notificationsAllowed: fresh.notificationsAllowed,
        serviceRunning: fresh.serviceRunning,
        lastObservedPackage: fresh.lastObservedPackage,
        lastObservedAtMs: fresh.lastObservedAtMs,
        ruleStates: List.unmodifiable(fresh.ruleStates),
        feedback: List.unmodifiable(fresh.feedback),
        observations: List.unmodifiable(fresh.observations),
        error: fresh.error,
      );
      snapshotReadAt = DateTime.now();
      snapshotError = null;
      snapshotStale = false;
      snapshotLoading = false;
      if (!fresh.usageAccess) {
        usageStale = true;
        usageError = '使用情况权限未允许，不能确认当前使用量。';
      }
      _notify();
      if (includeUsage && _needsUsage) await refreshUsage();
    } catch (error) {
      if (!_current(generation)) return;
      snapshotStale = true;
      usageStale = true;
      snapshotError =
          error is TimeoutException ? '读取监督状态超时，请重试。' : '未能读取监督状态，请重试。';
    } finally {
      if (_current(generation)) {
        snapshotLoading = false;
        _notify();
      }
      _snapshotPending = null;
      if (!_disposed) {
        final queued = _snapshotQueued;
        final withUsage = _queuedUsage;
        final forced = _queuedForce;
        _snapshotQueued = false;
        _queuedUsage = false;
        _queuedForce = false;
        if (queued && (_needsSnapshot || forced)) {
          scheduleMicrotask(() => unawaited(
              refreshSnapshot(includeUsage: withUsage, force: forced)));
        } else {
          _armPoll();
        }
      }
    }
  }

  /// [force] lets the conversation tab pull a fresh usage sample before a
  /// chat request even though that tab deliberately owns no polling loop.
  Future<void> refreshUsage({bool force = false}) {
    if (!force && !_needsUsage) return Future<void>.value();
    if (_usagePending != null) {
      if (_usageGeneration != _generation) {
        _usageQueued = true;
        _usageQueuedForce = _usageQueuedForce || force;
      }
      return _usagePending!;
    }
    final generation = _generation;
    _usageGeneration = generation;
    final future = Future<void>.microtask(() => _loadUsage(generation, force));
    _usagePending = future;
    return future;
  }

  Future<void> _loadUsage(int generation, [bool force = false]) async {
    final started = DateTime.now();
    try {
      if (!_current(generation) || (!force && !_needsUsage)) return;
      usageLoading = true;
      usageStale = true;
      usageError = null;
      _notify();
      final data = await _readUsage().timeout(const Duration(seconds: 10));
      if (!_current(generation) || (!force && !_needsUsage)) return;
      // The legacy reader swallows errors into {}. Empty therefore cannot prove zero usage.
      if (data.isEmpty) throw const FormatException('empty_or_unavailable');
      if (!sameDay(started, DateTime.now())) {
        throw const FormatException('day_changed');
      }
      var seconds = 0;
      for (final value in data.values) {
        if (value.screenTime < 0) throw const FormatException('usage');
        seconds += value.screenTime;
      }
      usage = AssistantUsageSample(seconds, data.length,
          DateTime(started.year, started.month, started.day), DateTime.now());
      usageError = null;
      usageStale = false;
    } catch (_) {
      if (!_current(generation)) return;
      usageStale = true;
      usageError = '暂无可确认的使用量，可能没有记录或读取失败。';
    } finally {
      if (_current(generation)) {
        usageLoading = false;
        _notify();
      }
      _usagePending = null;
      if (!_disposed && _usageQueued) {
        final forced = _usageQueuedForce;
        _usageQueued = false;
        _usageQueuedForce = false;
        if (_needsUsage || forced) {
          scheduleMicrotask(() => unawaited(refreshUsage(force: forced)));
        }
      }
    }
  }

  bool _current(int generation) => _live && generation == _generation;

  void _armPoll() {
    _poll?.cancel();
    if (!_needsSnapshot ||
        !const {0, 2}.contains(_tab) ||
        snapshot?.enabled != true ||
        snapshot?.serviceRunning != true) {
      return;
    }
    // Only the selected Today/Alerts tab needs live supervision updates; usage is not polled here.
    _poll = Timer(const Duration(seconds: 15), () {
      if (_needsSnapshot) unawaited(refreshSnapshot());
    });
  }

  void _armMidnight() {
    _midnight?.cancel();
    if (!_live || _tab != 0) return;
    final now = DateTime.now();
    final next = DateTime(now.year, now.month, now.day + 1);
    _midnight = Timer(next.difference(now), () {
      if (!_live || _tab != 0) return;
      usageStale = true;
      _notify();
      unawaited(refresh());
      _armMidnight();
    });
  }

  static bool sameDay(DateTime a, DateTime b) =>
      a.year == b.year && a.month == b.month && a.day == b.day;

  void _notify() {
    if (!_disposed) notifyListeners();
  }

  @override
  void dispose() {
    _disposed = true;
    _generation++;
    _poll?.cancel();
    _midnight?.cancel();
    super.dispose();
  }
}
