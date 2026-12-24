import 'package:flutter/material.dart';
import 'package:mindful/core/enums/item_position.dart';
import 'package:mindful/core/extensions/ext_num.dart';
import 'package:mindful/features/supervision/supervision_api.dart';
import 'package:mindful/ui/common/content_section_header.dart';
import 'package:mindful/ui/common/default_list_tile.dart';
import 'package:mindful/ui/common/rounded_container.dart';
import 'package:mindful/ui/common/styled_text.dart';

/// History of reminders the supervision service actually delivered.
///
/// Only entries that were successfully posted appear in `snapshot.events`, so
/// this list is evidence of delivery, not of user action. Reply content lives in
/// the inbox screen and is deliberately not merged here.
class AssistantNotificationHistoryScreen extends StatefulWidget {
  const AssistantNotificationHistoryScreen({super.key, this.api});

  final SupervisionApi? api;

  @override
  State<AssistantNotificationHistoryScreen> createState() =>
      _AssistantNotificationHistoryScreenState();
}

class _AssistantNotificationHistoryScreenState
    extends State<AssistantNotificationHistoryScreen> {
  late final SupervisionApi _api = widget.api ?? SupervisionApi();
  SupervisionSnapshot? _snapshot;
  bool _loading = true;
  String? _error;

  @override
  void initState() {
    super.initState();
    _load();
  }

  Future<void> _load() async {
    setState(() => _loading = true);
    try {
      final snapshot = await _api.getSnapshot();
      if (!mounted) return;
      setState(() {
        _snapshot = snapshot;
        _error = null;
      });
    } catch (e) {
      if (!mounted) return;
      setState(() => _error = '读取失败：$e');
    } finally {
      if (mounted) setState(() => _loading = false);
    }
  }

  String _time(int ms) {
    final value = DateTime.fromMillisecondsSinceEpoch(ms);
    final loc = MaterialLocalizations.of(context);
    return '${loc.formatShortDate(value)} '
        '${loc.formatTimeOfDay(TimeOfDay.fromDateTime(value))}';
  }

  String _ruleTitle(String ruleId) {
    final snapshot = _snapshot;
    if (snapshot == null) return ruleId;
    for (final rule in snapshot.rules) {
      if (rule.id == ruleId) return rule.title;
    }
    // The rule may have been deleted; keep the id visible rather than blank.
    return '已删除的规则 · $ruleId';
  }

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    final events = _snapshot?.events ?? const <SupervisionEvent>[];
    return Scaffold(
      appBar: AppBar(
        title: const Text('通知历史'),
        actions: [
          IconButton(
            tooltip: '刷新',
            onPressed: _loading ? null : _load,
            icon: const Icon(Icons.refresh),
          ),
        ],
      ),
      body: RefreshIndicator(
        onRefresh: _load,
        child: ListView(
          physics: const BouncingScrollPhysics(
              parent: AlwaysScrollableScrollPhysics()),
          padding: const EdgeInsets.fromLTRB(16, 8, 16, 32),
          children: [
            if (_error != null)
              RoundedContainer(
                width: double.infinity,
                padding: const EdgeInsets.all(14),
                color: theme.colorScheme.errorContainer,
                alignment: Alignment.centerLeft,
                child: Text(_error!,
                    style:
                        TextStyle(color: theme.colorScheme.onErrorContainer)),
              ),
            if (_loading && _snapshot == null)
              const Padding(
                padding: EdgeInsets.symmetric(vertical: 32),
                child: Center(child: CircularProgressIndicator()),
              )
            else if (events.isEmpty)
              RoundedContainer(
                width: double.infinity,
                margin: const EdgeInsets.only(top: 8),
                padding: const EdgeInsets.all(20),
                color: theme.colorScheme.surfaceContainer,
                alignment: Alignment.centerLeft,
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    StyledText('还没有发送过提醒',
                        fontSize: 15, fontWeight: FontWeight.w600),
                    8.vBox,
                    StyledText(
                      '规则真正发出提醒后才会记录在这里，最多保留最近 100 条。'
                      '通知回复是另一件事，去收件箱查看。',
                      isSubtitle: true,
                      height: 1.6,
                    ),
                  ],
                ),
              )
            else ...[
              ContentSectionHeader(title: '已发送 ${events.length} 条'),
              for (var i = 0; i < events.length; i++)
                DefaultListTile(
                  titleText: events[i].title,
                  subtitleText:
                      '${_time(events[i].atMs)} · ${_ruleTitle(events[i].ruleId)}\n'
                      '${events[i].message}',
                  leadingIcon: Icons.notifications_active_outlined,
                  position: i == 0
                      ? ItemPosition.top
                      : i == events.length - 1
                          ? ItemPosition.bottom
                          : ItemPosition.mid,
                ),
              12.vBox,
              StyledText(
                '这里只显示成功发出的提醒，不代表你看过、处理过或完成了对应任务。',
                isSubtitle: true,
                height: 1.5,
              ),
            ],
          ],
        ),
      ),
    );
  }
}
