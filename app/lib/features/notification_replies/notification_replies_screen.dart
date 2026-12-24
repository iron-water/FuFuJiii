import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import 'notification_replies_api.dart';

enum _FailureKind { read, mark, navigation }

class NotificationRepliesScreen extends StatefulWidget {
  const NotificationRepliesScreen({
    super.key,
    this.api,
    this.onUseAsGoal,
    this.onOpenSupervision,
  });

  final NotificationRepliesApi? api;
  final FutureOr<void> Function(String text)? onUseAsGoal;
  final FutureOr<void> Function()? onOpenSupervision;

  @override
  State<NotificationRepliesScreen> createState() =>
      _NotificationRepliesScreenState();
}

class _NotificationRepliesScreenState extends State<NotificationRepliesScreen>
    with WidgetsBindingObserver {
  late NotificationRepliesApi _api;
  ReplyInboxSnapshot? _snapshot;
  String? _error;
  _FailureKind? _failureKind;
  String? _failedMarkId;
  String? _notice;
  bool _loading = false;
  String? _action;
  int _generation = 0;
  bool _refreshAfterAction = false;

  bool get _busy => _loading || _action != null;

  @override
  void initState() {
    super.initState();
    _api = widget.api ?? NotificationRepliesApi();
    WidgetsBinding.instance.addObserver(this);
    _refresh();
  }

  @override
  void didUpdateWidget(NotificationRepliesScreen oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.api != widget.api) {
      // A replacement API is a new source. Late work from the old source cannot publish here.
      _generation++;
      _api = widget.api ?? NotificationRepliesApi();
      _snapshot = null;
      _error = null;
      _failureKind = null;
      _failedMarkId = null;
      _notice = null;
      _action = null;
      _refreshAfterAction = false;
      _refresh();
    }
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    if (state == AppLifecycleState.resumed) {
      // A resume read must follow the outstanding write/callback, never race it.
      if (_action != null) {
        _refreshAfterAction = true;
      } else {
        _refresh(clearError: false);
      }
    }
  }

  bool _current(int generation) => mounted && generation == _generation;

  Future<void> _refresh({bool clearError = true}) async {
    if (!mounted || _action != null) return;
    final generation = ++_generation;
    setState(() {
      _loading = true;
      if (clearError) {
        _error = null;
        _failureKind = null;
        _notice = null;
      }
    });
    try {
      final snapshot = await _api.getSnapshot();
      if (!_current(generation)) return;
      setState(() => _adoptSnapshot(snapshot));
    } catch (error) {
      if (!_current(generation)) return;
      setState(() {
        _failureKind = _FailureKind.read;
        _error = _failedMarkId == null
            ? _safeError(error, writing: false)
            : '读取通知回复失败，尚无法核对上次标记结果；已有列表已保留。';
      });
    } finally {
      if (_current(generation)) setState(() => _loading = false);
    }
  }

  // Called only after a successful, validated native snapshot. A later read may complete a
  // previously uncertain disk write, so reconcile its actual target rather than preserving a
  // now-contradictory "unchanged list / unconfirmed save" message.
  void _adoptSnapshot(ReplyInboxSnapshot snapshot) {
    _snapshot = snapshot;
    final failedId = _failedMarkId;
    if (failedId != null) {
      NotificationReplyEntry? target;
      for (final entry in snapshot.entries) {
        if (entry.id == failedId) {
          target = entry;
          break;
        }
      }
      if (target?.reviewed == true) {
        _failedMarkId = null;
        _failureKind = null;
        _error = null;
        _notice = '上次标记未能确认保存；已重新核对，该回复为已查看。';
      } else {
        _failureKind = _FailureKind.mark;
        _notice = null;
        _error = target == null
            ? '本次已读取最新列表，但未找到该回复，无法核对上次标记结果。'
            : '上次标记未能确认保存；最新状态仍为待查看，可重试。';
      }
    } else if (_failureKind == _FailureKind.read) {
      _failureKind = null;
      _error = null;
    }
  }

  Future<void> _markReviewed(NotificationReplyEntry entry) async {
    if (_busy || entry.reviewed) return;
    final generation = ++_generation;
    setState(() {
      _action = entry.id;
      _error = null;
      _failureKind = null;
      _notice = null;
    });
    try {
      final snapshot = await _api.markReviewed(entry.id);
      if (!_current(generation)) return;
      // Check even an injected API: a missing/unreviewed target is not a successful save.
      if (!snapshot.entries.any(
        (value) => value.id == entry.id && value.reviewed,
      )) {
        throw const FormatException('未确认已查看。');
      }
      setState(() => _adoptSnapshot(snapshot));
    } catch (error) {
      if (!_current(generation)) return;
      setState(() {
        _failedMarkId = entry.id;
        _failureKind = _FailureKind.mark;
        _error = _safeError(error, writing: true);
      });
    } finally {
      _finishAction(generation);
    }
  }

  Future<void> _navigate(
    FutureOr<void> Function()? callback,
    String action,
  ) async {
    if (_busy || callback == null) return;
    final generation = ++_generation;
    setState(() {
      _action = action;
      _error = null;
      _failureKind = null;
      _notice = null;
    });
    try {
      // Future.sync catches both synchronous throws and failed asynchronous callbacks.
      await Future<void>.sync(callback);
    } catch (_) {
      if (!_current(generation)) return;
      setState(() {
        _failureKind = _FailureKind.navigation;
        _error = action == 'goal'
            ? '未能打开策略草案，回复已保留，请重试。'
            : '未能打开监督页，回复已保留，请重试。';
      });
    } finally {
      _finishAction(generation);
    }
  }

  void _finishAction(int generation) {
    if (!_current(generation)) return;
    final refresh = _refreshAfterAction;
    setState(() {
      _action = null;
      _refreshAfterAction = false;
    });
    if (refresh) _refresh(clearError: false);
  }

  String _safeError(Object error, {required bool writing}) {
    if (error is MissingPluginException) return '通知回复暂不可用，请稍后重试。';
    if (error is FormatException) {
      return writing ? '未能确认已查看状态已保存，已有列表已保留，请刷新核对。' : '读取通知回复失败，请重试；已有列表会保留。';
    }
    if (error is PlatformException && error.code == 'not_found') {
      return '该回复暂不可用，已有列表已保留，请刷新核对。';
    }
    return writing ? '未能确认已查看状态已保存，已有列表已保留，请重试或刷新核对。' : '读取通知回复失败，请重试；已有列表会保留。';
  }

  @override
  void dispose() {
    ++_generation;
    WidgetsBinding.instance.removeObserver(this);
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final snapshot = _snapshot;
    return Scaffold(
      appBar: AppBar(
        title: const Text('通知回复'),
        actions: [
          IconButton(
            key: const Key('notification-replies-refresh'),
            tooltip: '刷新回复',
            onPressed: _busy ? null : _refresh,
            icon: const Icon(Icons.refresh),
          ),
        ],
      ),
      body: ListView(
        padding: const EdgeInsets.all(16),
        children: [
          const Text('回复仅保存在本机；未调整规则、未发送AI。'),
          const Text('“已查看”只表示看过说明，不代表任务完成、规则改变或AI已处理。'),
          const Text('最多保留50条回复。这里只显示收到的说明，不是持续聊天。'),
          OutlinedButton(
            key: const Key('notification-replies-supervision'),
            onPressed: _busy || widget.onOpenSupervision == null
                ? null
                : () => _navigate(widget.onOpenSupervision, 'supervision'),
            child: const Text('打开监督页'),
          ),
          const Text('可在监督页查看和调整规则。'),
          if (widget.onOpenSupervision == null) const Text('监督页暂不可用。'),
          if (widget.onUseAsGoal == null) const Text('策略草案暂不可用。'),
          const Text('“用作策略草案”仅将原文预填到草案页，仍需显式生成、预览并确认；不会自动执行。'),
          if (_loading)
            const Padding(
              padding: EdgeInsets.all(16),
              child: Center(child: CircularProgressIndicator()),
            ),
          if (_action != null)
            const Padding(
              padding: EdgeInsets.symmetric(vertical: 8),
              child: Text('正在处理，请稍候…', key: Key('notification-replies-busy')),
            ),
          if (_error != null)
            Semantics(
              liveRegion: true,
              child: Padding(
                padding: const EdgeInsets.symmetric(vertical: 8),
                child: Text(
                  _error!,
                  key: const Key('notification-replies-error'),
                ),
              ),
            ),
          if (_notice != null)
            Semantics(
              liveRegion: true,
              child: Padding(
                padding: const EdgeInsets.symmetric(vertical: 8),
                child: Text(
                  _notice!,
                  key: const Key('notification-replies-notice'),
                ),
              ),
            ),
          if (snapshot != null && snapshot.entries.isEmpty)
            const Text('暂无通知回复。', key: Key('notification-replies-empty')),
          if (snapshot != null)
            for (final entry in snapshot.entries) _entryCard(entry),
        ],
      ),
    );
  }

  Widget _entryCard(NotificationReplyEntry entry) {
    final callback = widget.onUseAsGoal;
    return Card(
      key: ValueKey('notification-reply-${entry.id}'),
      child: Padding(
        padding: const EdgeInsets.all(16),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Text(entry.reviewed ? '已查看' : '待查看'),
            Text('本机收到时间（本地）：${_receivedTime(entry.receivedAtMs)}'),
            const Text('来自监督提醒'),
            const SizedBox(height: 8),
            SelectableText(
              entry.text,
              key: ValueKey('notification-reply-text-${entry.id}'),
            ),
            const SizedBox(height: 8),
            Wrap(
              spacing: 12,
              runSpacing: 4,
              children: [
                OutlinedButton(
                  key: ValueKey('notification-reply-review-${entry.id}'),
                  onPressed: _busy || entry.reviewed
                      ? null
                      : () => _markReviewed(entry),
                  child: Text(entry.reviewed ? '已查看' : '标记已查看'),
                ),
                FilledButton(
                  key: ValueKey('notification-reply-goal-${entry.id}'),
                  onPressed: _busy || callback == null
                      ? null
                      : () => _navigate(() => callback(entry.text), 'goal'),
                  child: const Text('用作策略草案'),
                ),
              ],
            ),
          ],
        ),
      ),
    );
  }

  String _receivedTime(int milliseconds) {
    final date = DateTime.fromMillisecondsSinceEpoch(milliseconds).toLocal();
    String two(int value) => value.toString().padLeft(2, '0');
    return '${date.year.toString().padLeft(4, '0')}-${two(date.month)}-${two(date.day)} '
        '${two(date.hour)}:${two(date.minute)}:${two(date.second)}';
  }
}
