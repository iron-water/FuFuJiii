part of 'assistant_home_screen.dart';

class _HomeMessage extends StatelessWidget {
  const _HomeMessage(this.title, this.message, {this.error = false});

  final String title;
  final String message;
  final bool error;

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    return RoundedContainer(
      width: double.infinity,
      margin: const EdgeInsets.only(top: 8),
      padding: const EdgeInsets.all(18),
      color: error
          ? theme.colorScheme.errorContainer
          : theme.colorScheme.surfaceContainer,
      alignment: Alignment.centerLeft,
      child: DefaultTextStyle.merge(
        style: TextStyle(
            color: error
                ? theme.colorScheme.onErrorContainer
                : theme.colorScheme.onSurface),
        child: Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
          Text(title, style: const TextStyle(fontWeight: FontWeight.w600)),
          const SizedBox(height: 6),
          Text(message),
        ]),
      ),
    );
  }
}

class _HomeReadStatus extends StatelessWidget {
  const _HomeReadStatus(this.data);
  final AssistantHomeController data;

  @override
  Widget build(BuildContext context) {
    final date = data.snapshotReadAt;
    return Column(crossAxisAlignment: CrossAxisAlignment.stretch, children: [
      if (data.snapshotLoading)
        const Padding(
            padding: EdgeInsets.symmetric(vertical: 8),
            child: LinearProgressIndicator(semanticsLabel: '正在读取监督状态')),
      if (data.snapshotError != null)
        _HomeMessage('状态暂不可确认',
            '${data.snapshotError!}${date == null ? '' : '\n保留 ${_homeDate(context, date)} 的旧数据，不代表当前状态。'}',
            error: true)
      else if (data.snapshotStale && date != null)
        _HomeMessage('上次读取', '${_homeDate(context, date)}。以下是保留数据，正在等待当前状态。')
      else if (date != null)
        Padding(
          padding: const EdgeInsets.symmetric(vertical: 8),
          child: Text('状态读取于 ${_homeDate(context, date)}',
              style: Theme.of(context).textTheme.bodySmall),
        ),
      if (data.snapshot?.error != null)
        const _HomeMessage('监督报告异常', '服务返回了异常状态，请进入监督与提醒检查。', error: true),
    ]);
  }
}

class _HomeMetricPair extends StatelessWidget {
  const _HomeMetricPair({required this.first, required this.second});
  final Widget first;
  final Widget second;

  @override
  Widget build(BuildContext context) =>
      LayoutBuilder(builder: (context, constraints) {
        if (constraints.maxWidth < 340 ||
            MediaQuery.textScalerOf(context).scale(14) > 20) {
          return Column(
              crossAxisAlignment: CrossAxisAlignment.stretch,
              children: [first, const SizedBox(height: 4), second]);
        }
        return IntrinsicHeight(
            child:
                Row(crossAxisAlignment: CrossAxisAlignment.stretch, children: [
          Expanded(child: first),
          const SizedBox(width: 4),
          Expanded(child: second),
        ]));
      });
}

String _homeDate(BuildContext context, DateTime value, {bool withTime = true}) {
  final local = MaterialLocalizations.of(context);
  final date = local.formatShortDate(value);
  return withTime
      ? '$date ${local.formatTimeOfDay(TimeOfDay.fromDateTime(value), alwaysUse24HourFormat: MediaQuery.of(context).alwaysUse24HourFormat)}'
      : date;
}

String _homeTime(BuildContext context, int milliseconds) {
  try {
    return _homeDate(
        context, DateTime.fromMillisecondsSinceEpoch(milliseconds));
  } catch (_) {
    return '时间不可用';
  }
}

String _homeDuration(int seconds) {
  if (seconds < 60) return '$seconds 秒';
  final minutes = seconds ~/ 60;
  if (minutes < 60) return '$minutes 分';
  return '${minutes ~/ 60} 时 ${minutes % 60} 分';
}

String _serviceTitle(AssistantHomeController data) {
  final snapshot = data.snapshot;
  if (snapshot == null) return data.snapshotLoading ? '正在读取状态' : '监督状态未知';
  final title = !snapshot.enabled
      ? (snapshot.serviceRunning ? '监督未启用，服务尚在运行' : '监督未启用')
      : snapshot.serviceRunning
          ? '监督服务运行中'
          : '已启用，服务未运行';
  return data.snapshotStale ? '上次：$title' : title;
}

String _permissionLabel(bool? value) => value == null
    ? '待确认'
    : value
        ? '已允许'
        : '未允许';

String _observationTitle(SupervisionObservation value) => switch (value.kind) {
      'foreground' => '采样到前台应用',
      'unknown' => '前台状态未知',
      'screenOff' => '采样到熄屏或锁屏',
      'serviceStarted' => '监督服务启动',
      'serviceStopped' => '监督服务停止',
      _ => '其他观察记录',
    };

String _ruleStatus(BuildContext context, LocalContextRuleSummary item,
    SupervisionSnapshot snapshot) {
  if (!item.rule.enabled) return '规则已停用';
  if (item.phase == LocalContextRulePhase.ended) return '时段已结束';
  if (item.phase == LocalContextRulePhase.notStarted) return '尚未开始';
  if (item.completed) return '任务已完成';
  if (item.suppressionActive && item.suppressedUntilMs != null) {
    return '暂停至 ${_homeTime(context, item.suppressedUntilMs!)}';
  }
  if (!snapshot.enabled) return '监督未启用';
  if (!snapshot.serviceRunning) return '服务未运行';
  if (!snapshot.usageAccess ||
      !snapshot.notificationsAllowed ||
      snapshot.error != null) {
    return '运行状态待检查';
  }
  if (item.currentState == null) return '时段内，等待原生状态';
  return '当前生效';
}
