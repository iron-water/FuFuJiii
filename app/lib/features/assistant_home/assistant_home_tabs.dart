part of 'assistant_home_screen.dart';

extension _AssistantHomeTabs on _AssistantHomeScreenState {
  DefaultListTile _destination(
    String title,
    String subtitle,
    IconData icon,
    String route, {
    ItemPosition position = ItemPosition.mid,
    Map<String, Object>? arguments,
    bool primary = false,
  }) =>
      DefaultListTile(
        titleText: title,
        subtitleText: subtitle,
        leadingIcon: icon,
        trailing: const Icon(Icons.chevron_right),
        position: position,
        isPrimary: primary,
        enabled: !_navigating,
        onPressed: () => unawaited(_open(route, arguments: arguments)),
      );

  List<Widget> _today(BuildContext context) {
    final theme = Theme.of(context);
    final snapshot = _model.snapshot;
    final summary = snapshot == null
        ? null
        : buildLocalContextSummary(
            snapshot, DateTime.now().millisecondsSinceEpoch);
    final usage = _model.usage;
    var activeCount = '待确认';
    if (snapshot != null &&
        !_model.snapshotStale &&
        snapshot.error == null &&
        snapshot.usageAccess &&
        snapshot.notificationsAllowed) {
      activeCount = '${summary!.activeRuleCount}';
    }
    return [
      RoundedContainer(
        width: double.infinity,
        padding: const EdgeInsets.all(20),
        color: theme.colorScheme.secondaryContainer,
        alignment: Alignment.centerLeft,
        child: DefaultTextStyle.merge(
          style: TextStyle(color: theme.colorScheme.onSecondaryContainer),
          child:
              Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
            Text(_homeDate(context, DateTime.now(), withTime: false)),
            const SizedBox(height: 14),
            Text(_serviceTitle(_model),
                style: theme.textTheme.headlineSmall
                    ?.copyWith(color: theme.colorScheme.onSecondaryContainer)),
            const SizedBox(height: 8),
            Text(snapshot == null
                ? '从本机读取服务、权限和安排。'
                : '监督配置：${snapshot.enabled ? '已启用' : '未启用'} · 实际服务：${snapshot.serviceRunning ? '运行中' : '未运行'}'),
            const SizedBox(height: 12),
            TextButton.icon(
              onPressed: _navigating
                  ? null
                  : () => unawaited(_open(AppRoutes.supervisionPath)),
              icon: const Icon(Icons.tune),
              label: const Text('管理监督与提醒'),
            ),
          ]),
        ),
      ),
      _HomeReadStatus(_model),
      const ContentSectionHeader(title: '今天的概况'),
      _HomeMetricPair(
        first: UsageGlanceCard(
          title: '今日屏幕使用',
          info: _model.usageIsCurrent ? _homeDuration(usage!.seconds) : '暂不可确认',
          icon: FluentIcons.phone_screen_time_20_regular,
          isPrimary: true,
          position: ItemPosition.topLeft,
          onTap: _navigating
              ? null
              : () => unawaited(
                  _open(AppRoutes.legacyHomePath, arguments: {'tab': 1})),
        ),
        second: UsageGlanceCard(
          title: '当前生效规则',
          info: activeCount,
          icon: Icons.event_available_outlined,
          position: ItemPosition.topRight,
          onTap: _navigating
              ? null
              : () => unawaited(_open(AppRoutes.supervisionPath)),
        ),
      ),
      if (_model.usageLoading)
        const Padding(
            padding: EdgeInsets.only(top: 8), child: Text('正在读取今日使用量…')),
      if (_model.usageError != null)
        _HomeMessage('使用量暂不可确认', _model.usageError!)
      else if (!_model.usageIsCurrent && !_model.usageLoading)
        const _HomeMessage('使用量待确认', '需要当前的使用情况权限和有效读取结果。空记录不会显示为零。'),
      if (usage != null)
        Padding(
          padding: const EdgeInsets.symmetric(horizontal: 4, vertical: 10),
          child: Text(
            _model.usageIsCurrent
                ? '系统读取 ${usage.appCount} 个应用的使用记录，已应用原有统计排除设置。读取于 ${_homeDate(context, usage.readAt)}。'
                : '保留的旧数据：${_homeDate(context, usage.day, withTime: false)} ${_homeDuration(usage.seconds)}，读取于 ${_homeDate(context, usage.readAt)}；不计为当前使用量。',
            style: theme.textTheme.bodySmall,
          ),
        ),
      const ContentSectionHeader(title: '本地安排'),
      if (summary == null)
        const _HomeMessage('安排待确认', '尚未取得本机规则。可进入监督与提醒查看或创建。')
      else if (summary.rules.isEmpty)
        _HomeMessage(_model.snapshotStale ? '上次读取没有规则' : '还没有监督规则',
            '在监督与提醒中查看或添加任务与应用提醒。')
      else ...[
        for (final item in summary.rules.take(3))
          DefaultListTile(
            position: ItemPosition.mid,
            titleText: item.rule.title,
            leadingIcon:
                item.rule.kind == 'task' ? Icons.task_alt : Icons.app_blocking,
            subtitleText:
                '${_model.snapshotStale ? '上次状态：' : ''}${_ruleStatus(context, item, snapshot!)}\n'
                '${_homeTime(context, item.rule.startsAtMs)} — ${_homeTime(context, item.rule.endsAtMs)}',
            trailing: const Icon(Icons.chevron_right),
            enabled: !_navigating,
            onPressed: () => unawaited(_open(AppRoutes.supervisionPath)),
          ),
      ],
      _destination(
          '查看全部安排',
          snapshot == null
              ? '打开本地规则管理'
              : '已配置 ${snapshot.rules.length} 条规则，含停用与已结束规则',
          Icons.checklist_outlined,
          AppRoutes.supervisionPath,
          position: ItemPosition.bottom),
      const ContentSectionHeader(title: '最近观察'),
      if (snapshot == null)
        const _HomeMessage('观察待确认', '状态读取成功后显示最近的本机采样。')
      else if (snapshot.observations.isEmpty)
        const _HomeMessage('尚无保留的观察记录', '只有启用监督才开始采样；空记录不表示没有使用。')
      else
        for (final observation in snapshot.observations.take(3))
          DefaultListTile(
            titleText: _observationTitle(observation),
            leadingIcon: Icons.history,
            subtitleText:
                '${_homeTime(context, observation.atMs)}${observation.packageName == null ? '' : '\n${observation.packageName}'}',
            position: ItemPosition.mid,
          ),
      Padding(
        padding: const EdgeInsets.symmetric(horizontal: 4, vertical: 12),
        child: Text('观察约每 5 秒采样，显示的是最近记录，不是连续使用时长。未知不等于未使用。',
            style: theme.textTheme.bodySmall),
      ),
      _destination('近期复盘', '选择本地摘要，再由你明确触发 AI 分析', Icons.insights_outlined,
          AppRoutes.aiReviewPath,
          position: ItemPosition.fit),
    ];
  }

  /// Multi-turn chat plus the three flows that turn a conversation into a
  /// confirmed change. Chat itself never writes rules or uploads replies.
  List<Widget> _conversation(BuildContext context) => [
        AssistantChatView(
          transport: widget.chatTransport,
          configStore: widget.chatConfigStore,
          snapshot: _model.snapshotStale ? null : _model.snapshot,
          usage: _model.usageIsCurrent ? _model.usage : null,
          // 对话页不轮询，因此发送前主动刷新一次事实与使用量。
          onRefreshFacts: () async {
            await _model.refreshSnapshot(force: true);
            await _model.refreshUsage(force: true);
            return (
              snapshot: _model.snapshotStale ? null : _model.snapshot,
              usage: _model.usageIsCurrent ? _model.usage : null,
            );
          },
          // Must be awaited so the chat view can re-read the saved endpoint
          // when the user returns from setup.
          onOpenConfig:
              _navigating ? null : () => _open(AppRoutes.aiPolicyPath),
        ),
        const ContentSectionHeader(title: '把对话变成确定的事'),
        _destination('写一份策略草案', '用自然语言说明目标，预览后再确认规则',
            Icons.auto_awesome_outlined, AppRoutes.aiPolicyPath,
            position: ItemPosition.top),
        _destination('回顾近期安排', '选择允许的应用与摘要，生成复盘和下一步建议', Icons.insights_outlined,
            AppRoutes.aiReviewPath,
            position: ItemPosition.mid),
        _destination('通知文字回复', '查看本机收件，选择一条回复预填策略目标',
            Icons.mark_chat_unread_outlined, AppRoutes.notificationRepliesPath,
            position: ItemPosition.bottom),
      ];

  List<Widget> _alerts(BuildContext context) {
    final snapshot = _model.snapshot;
    return [
      _destination('通知文字回复', '回复仅保存在本机；查看、标记已查看或预填策略目标',
          Icons.mark_chat_unread_outlined, AppRoutes.notificationRepliesPath,
          position: ItemPosition.top, primary: true),
      _destination('规则与反馈管理', '查看任务，完成、延期、临时放行或恢复',
          Icons.notifications_active_outlined, AppRoutes.supervisionPath,
          position: ItemPosition.mid),
      _destination('通知历史', '查看规则实际发出的提醒；不代表已处理', Icons.notifications_none,
          AppRoutes.notificationHistoryPath,
          position: ItemPosition.mid),
      _destination('通知收纳与计划', '通知收纳、批次计划和应用通知记录', Icons.inbox_outlined,
          AppRoutes.legacyHomePath,
          arguments: {'tab': 2}, position: ItemPosition.bottom),
      // 选中结果直接进入策略草案，而不是被丢弃：先选允许的应用，再写目标。
      _destination('选择允许的应用', '挑好包名后进入策略草案；未选中的包不会进入 AI 请求',
          Icons.apps_outlined, AppRoutes.appPickerPath,
          position: ItemPosition.fit),
      _HomeReadStatus(_model),
      const ContentSectionHeader(title: '最近的监督提醒'),
      if (snapshot == null)
        const _HomeMessage('提醒记录待确认', '尚未取得本机监督状态。请刷新或进入规则管理查看。')
      else if (snapshot.events.isEmpty)
        _HomeMessage(_model.snapshotStale ? '上次读取没有保留的提醒' : '还没有保留的提醒',
            '规则实际发出提醒后会记录在这里，最多保留最近 100 条。')
      else
        for (final event in snapshot.events.take(5))
          DefaultListTile(
            leadingIcon: Icons.notifications_outlined,
            title:
                Text(event.title, maxLines: 2, overflow: TextOverflow.ellipsis),
            subtitle: Text(
                '${_homeTime(context, event.atMs)}\n${event.message}',
                maxLines: 4,
                overflow: TextOverflow.ellipsis),
            trailing: const Icon(Icons.chevron_right),
            position: ItemPosition.mid,
            enabled: !_navigating,
            onPressed: () => unawaited(_open(AppRoutes.supervisionPath)),
          ),
      const Padding(
          padding: EdgeInsets.symmetric(horizontal: 4, vertical: 12),
          child: Text('这里只展示本机保留的最近提醒。通知回复另在收件页查看；不把保留条数当作今日总量。')),
    ];
  }

  List<Widget> _capabilities(BuildContext context) {
    final snapshot = _model.snapshotStale ? null : _model.snapshot;
    return [
      _HomeReadStatus(_model),
      _HomeMessage(
          '监督权限',
          '通知：${_permissionLabel(snapshot?.notificationsAllowed)}\n'
              '使用情况：${_permissionLabel(snapshot?.usageAccess)}\n'
              '服务：${snapshot == null ? '待确认' : snapshot.serviceRunning ? '运行中' : '未运行'}'),
      const ContentSectionHeader(title: '权限与后台'),
      _destination('权限总览', '逐项查看使用情况、通知、闹钟、勿扰等真实授权状态',
          Icons.verified_user_outlined, AppRoutes.permissionsPath,
          position: ItemPosition.top),
      _destination('勿扰访问', '部分机型无法自动授予，需手动在系统设置里开启',
          Icons.do_not_disturb_on_outlined, AppRoutes.dndHelpPath,
          position: ItemPosition.mid),
      _destination('Shizuku', '查看真实后端、授权及四项权限；每次授予均需明确操作',
          Icons.admin_panel_settings_outlined, AppRoutes.shizukuPath,
          position: ItemPosition.top),
      _destination('系统权限与监督', '检查通知、使用情况和实际服务状态，进入系统权限设置',
          Icons.verified_user_outlined, AppRoutes.supervisionPath,
          position: ItemPosition.mid),
      _destination('后台运行设置', '电池优化与自启动设置，实际行为取决于手机系统',
          Icons.battery_saver_outlined, AppRoutes.settingsPath,
          arguments: {'tab': 0}, position: ItemPosition.bottom),
      const ContentSectionHeader(title: '限制工具'),
      _destination('应用屏蔽', '从实际应用列表进入用量与时长限制', Icons.app_blocking,
          AppRoutes.legacyHomePath,
          arguments: {'tab': 1}, position: ItemPosition.top),
      _destination('分组屏蔽', '按应用分组设置时长与批量限制', Icons.layers_outlined,
          AppRoutes.restrictionGroupsPath),
      _destination('短视频限制', '查看已有支持的平台与限制设置', Icons.video_collection_outlined,
          AppRoutes.shortsBlockingPath),
      _destination(
          '网站屏蔽', '管理域名与访问限制', Icons.language, AppRoutes.websitesBlockingPath),
      _destination('家长控制', '防篡改、访问保护与严格模式', Icons.family_restroom,
          AppRoutes.parentalControlsPath),
      _destination('就寝安排', '就寝时段、受限应用与启停状态', Icons.bedtime_outlined,
          AppRoutes.legacyHomePath,
          arguments: {'tab': 3}, position: ItemPosition.bottom),
      const ContentSectionHeader(title: '使用与专注'),
      _destination(
          '使用统计', '实际使用时长、应用列表与历史趋势', Icons.bar_chart, AppRoutes.legacyHomePath,
          arguments: {'tab': 1}, position: ItemPosition.top),
      _destination('专注模式', '专注会话与配置', Icons.center_focus_strong,
          AppRoutes.focusModePath),
      _destination('经典总览', '自定义概览卡片与常用工具', Icons.dashboard_outlined,
          AppRoutes.legacyHomePath,
          arguments: {'tab': 0}, position: ItemPosition.bottom),
      const ContentSectionHeader(title: '设置与数据'),
      _destination('外观与偏好', '深浅主题、动态色、AMOLED、语言与历史保留', Icons.palette_outlined,
          AppRoutes.settingsPath,
          arguments: {'tab': 0}, position: ItemPosition.top),
      _destination('备份与日志', '数据库导入导出和崩溃日志', Icons.storage_outlined,
          AppRoutes.settingsPath,
          arguments: {'tab': 1}),
      _destination(
          '关于与来源', '应用版本、隐私说明与上游许可', Icons.info_outline, AppRoutes.settingsPath,
          arguments: {'tab': 2}),
      _destination('更新日志', '查看版本变更记录', Icons.history, AppRoutes.changeLogsPath,
          position: ItemPosition.bottom),
      const ContentSectionHeader(title: '执行沙箱'),
      _destination('执行沙箱', '尚未启用；只说明启用后的约束，不提供运行入口', Icons.terminal_outlined,
          AppRoutes.sandboxPath,
          position: ItemPosition.fit),
      const ContentSectionHeader(title: '尚未接入'),
      const _HomeMessage('后台主动 AI 与 Momentum',
          '多轮对话、权限总览、规则详情已在本地可用；沙箱执行、后台主动发起对话与 Momentum 接入仍未实现。'),
    ];
  }
}
