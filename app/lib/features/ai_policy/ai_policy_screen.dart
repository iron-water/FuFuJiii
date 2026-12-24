import 'dart:async';

import 'package:flutter/material.dart';
import 'package:mindful/core/services/method_channel_service.dart';
import 'package:mindful/models/app_info.dart';
import 'ai_policy_app_picker.dart';
import 'ai_policy_controller.dart';
import 'ai_policy_models.dart';

class AiPolicyScreen extends StatefulWidget {
  const AiPolicyScreen({
    super.key,
    this.controller,
    this.appLoader,
    this.initialGoal = '',
    this.initialAllowedPackages = const {},
  });
  final AiPolicyController? controller;
  final Future<List<AppInfo>> Function()? appLoader;
  final String initialGoal;
  final Set<String> initialAllowedPackages;
  @override
  State<AiPolicyScreen> createState() => _AiPolicyScreenState();
}

class _AiPolicyScreenState extends State<AiPolicyScreen>
    with WidgetsBindingObserver {
  late final _controller = widget.controller ?? AiPolicyController();
  final _endpoint = TextEditingController();
  final _model = TextEditingController();
  final _key = TextEditingController();
  final _goal = TextEditingController();
  final _packages = TextEditingController();
  Timer? _poll;
  bool _configEdited = false;
  bool _resumed = true;
  bool _pickingApps = false;

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addObserver(this);
    if (widget.initialGoal.isNotEmpty ||
        widget.initialAllowedPackages.isNotEmpty) {
      _goal.text = widget.initialGoal;
      _packages.text =
          (widget.initialAllowedPackages.toList()..sort()).join(', ');
      _controller.updateInput(
          widget.initialGoal, Set.of(widget.initialAllowedPackages));
    }
    _controller.addListener(_changed);
    _initialize();
    _poll = Timer.periodic(const Duration(seconds: 5), (_) {
      if (_resumed &&
          mounted &&
          ModalRoute.of(context)?.isCurrent != false &&
          !_controller.busy) {
        _controller.refreshRules(clearError: false);
      }
    });
  }

  Future<void> _initialize() async {
    await _controller.initialize();
    if (!mounted) return;
    if (!_configEdited) {
      _endpoint.text = _controller.config.fullEndpointUrl;
      _model.text = _controller.config.model;
    }
  }

  void _changed() {
    if (mounted) setState(() {});
  }

  void _configChanged(String _) {
    _configEdited = true;
    _controller.updateConfig(
        AiPolicyConfig(
            fullEndpointUrl: _endpoint.text.trim(), model: _model.text.trim()),
        _key.text);
  }

  Set<String> get _allowedPackages => _packages.text
      .split(RegExp(r'[\s,，]+'))
      .where((value) => value.isNotEmpty)
      .toSet();

  void _inputChanged(String _) =>
      _controller.updateInput(_goal.text, _allowedPackages);

  Future<void> _chooseApps() async {
    if (_pickingApps || _controller.busy || _controller.initializing) return;
    setState(() => _pickingApps = true);
    try {
      final selected = await showModalBottomSheet<Set<String>>(
        context: context,
        isScrollControlled: true,
        useSafeArea: true,
        builder: (context) => AiPolicyAppPicker(
          initialPackages: _allowedPackages,
          loader: widget.appLoader ??
              MethodChannelService.instance.fetchDeviceAppsInfo,
        ),
      );
      if (!mounted ||
          selected == null ||
          _controller.busy ||
          _controller.initializing) {
        return;
      }
      _packages.text = (selected.toList()..sort()).join(', ');
      _inputChanged('');
    } finally {
      if (mounted) setState(() => _pickingApps = false);
    }
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    _resumed = state == AppLifecycleState.resumed;
    if (_resumed) _controller.refreshRules(clearError: false);
  }

  @override
  void dispose() {
    WidgetsBinding.instance.removeObserver(this);
    _poll?.cancel();
    _controller.removeListener(_changed);
    // An injected controller is also page-owned; it must not retain a key.
    _controller.dispose();
    for (final field in [_endpoint, _model, _key, _goal, _packages]) {
      field.dispose();
    }
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final ready =
        !_controller.initializing && !_controller.busy && !_pickingApps;
    final draft = _controller.draft;
    return Scaffold(
      appBar: AppBar(title: const Text('AI 策略草案'), actions: [
        IconButton(
            tooltip: '刷新当前规则',
            onPressed: ready ? _controller.refreshRules : null,
            icon: const Icon(Icons.refresh)),
      ]),
      body: ListView(padding: const EdgeInsets.all(16), children: [
        const Text('输入目标并显式生成草案。确认前不会写入规则，确认后新增规则仍为停用。'),
        const SizedBox(height: 12),
        TextField(
            controller: _endpoint,
            enabled: ready,
            decoration: const InputDecoration(labelText: 'HTTPS 完整端点 URL'),
            onChanged: _configChanged),
        TextField(
            controller: _model,
            enabled: ready,
            decoration: const InputDecoration(labelText: '模型'),
            onChanged: _configChanged),
        TextField(
            controller: _key,
            enabled: ready,
            obscureText: true,
            autocorrect: false,
            enableSuggestions: false,
            decoration: const InputDecoration(labelText: 'API 密钥（仅本次页面会话）'),
            onChanged: _configChanged),
        const Text('只保存端点和模型；退出页面后需重新填写密钥。'),
        Align(
            alignment: Alignment.centerLeft,
            child: TextButton(
                onPressed: ready ? _controller.saveConfig : null,
                child: const Text('保存端点和模型'))),
        TextField(
            controller: _goal,
            enabled: ready,
            minLines: 2,
            maxLines: 5,
            decoration: const InputDecoration(labelText: '希望安排的目标'),
            onChanged: _inputChanged),
        TextField(
            controller: _packages,
            enabled: ready,
            autocorrect: false,
            enableSuggestions: false,
            decoration: const InputDecoration(labelText: '允许建议的应用包名（空格或逗号分隔）'),
            onChanged: _inputChanged),
        Align(
          alignment: Alignment.centerLeft,
          child: TextButton.icon(
            onPressed: ready ? _chooseApps : null,
            icon: const Icon(Icons.apps),
            label: const Text('从本机应用中选择'),
          ),
        ),
        SelectableText(
          _allowedPackages.isEmpty
              ? '已选择包名：无'
              : '已选择包名：${(_allowedPackages.toList()..sort()).join('、')}',
          key: const Key('ai-selected-packages'),
        ),
        CheckboxListTile(
          key: const Key('ai-include-local-context'),
          contentPadding: EdgeInsets.zero,
          title: const Text('附带本地保留记录计数（仅本次页面）'),
          subtitle: const Text('勾选变化会使旧草案失效；不会自动发送。'),
          value: _controller.includeLocalContext,
          onChanged: ready
              ? (value) => _controller.setIncludeLocalContext(value ?? false)
              : null,
        ),
        Text(_controller.includeLocalContext
            ? '将向配置端点发送目标、允许包名、当前时间/时区、已有规则字段，附带本地保留记录计数、监督/服务状态及仅允许包名前台变化次数。'
                '不发送原始观察/提醒/反馈记录、聊天、截图或设备应用列表。'
                '观察约5秒抽样、最多保留200条；记录有限且可能中断，次数不代表时长或全天统计，未知或无记录不等于未使用。'
                '只有点击生成才联网，无自动重试。'
            : '仅发送你填写的目标、允许包名、当前时间/时区及已有规则字段。'
                '不发送观察、提醒、反馈、聊天、截图或设备应用列表。只有点击生成才联网，无自动重试。'),
        Text(
            '请求端点：${_controller.config.fullEndpointUrl.isEmpty ? '未配置' : _controller.config.fullEndpointUrl}'),
        ExpansionTile(title: const Text('查看将发送的目标与规则'), children: [
          SelectableText(_controller.sendingPreview),
          const Text('请求时另附当前 epoch 毫秒、时区偏移及固定规则格式说明。'),
        ]),
        FilledButton(
            onPressed: ready && _controller.snapshot != null
                ? _controller.generate
                : null,
            child: const Text('向上述端点生成草案')),
        if (_controller.busy) const LinearProgressIndicator(),
        if (_controller.error != null)
          Text(_controller.error!,
              key: const Key('ai-error'),
              style: TextStyle(color: Theme.of(context).colorScheme.error)),
        if (_controller.notice != null)
          Text(_controller.notice!, key: const Key('ai-notice')),
        if (draft != null) ...[
          const Divider(),
          const Text('草案预览 · 尚未生效'),
          Text(draft.summary),
          for (final rule in draft.rules)
            Card(
                child: Padding(
                    padding: const EdgeInsets.all(12),
                    child: Column(
                        crossAxisAlignment: CrossAxisAlignment.start,
                        children: [
                          Text(rule.title),
                          Text(rule.kind == 'task'
                              ? '任务提醒'
                              : '避免应用：${rule.packageName}'),
                          Text(
                              '本地时间 ${_localTime(rule.startsAtMs)} 至 ${_localTime(rule.endsAtMs)}（结束时刻不包含）'),
                          Text('冷却 ${rule.cooldownMinutes} 分钟'),
                          const Text('确认后仍为停用，可在监督页手动启用。'),
                        ]))),
          FilledButton(
              onPressed: ready ? _controller.confirmDraft : null,
              child: Text('确认新增 ${draft.rules.length} 条停用规则')),
          TextButton(
              onPressed: ready ? _controller.cancelDraft : null,
              child: const Text('取消草案')),
        ],
        const SizedBox(height: 24),
      ]),
    );
  }

  String _localTime(int epoch) =>
      DateTime.fromMillisecondsSinceEpoch(epoch).toLocal().toString();
}
