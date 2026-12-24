import 'package:flutter/material.dart';
import 'package:mindful/core/services/method_channel_service.dart';
import 'package:mindful/features/ai_policy/ai_policy_app_picker.dart';
import 'package:mindful/features/ai_policy/ai_policy_models.dart';
import 'package:mindful/models/app_info.dart';

import 'ai_review_controller.dart';

class AiReviewScreen extends StatefulWidget {
  const AiReviewScreen({
    super.key,
    this.controller,
    this.appLoader,
    this.onUseSuggestion,
  });

  final AiReviewController? controller;
  final Future<List<AppInfo>> Function()? appLoader;
  final AiReviewUseSuggestion? onUseSuggestion;

  @override
  State<AiReviewScreen> createState() => _AiReviewScreenState();
}

class _AiReviewScreenState extends State<AiReviewScreen>
    with WidgetsBindingObserver {
  late final _controller = widget.controller ?? AiReviewController();
  final _endpoint = TextEditingController();
  final _model = TextEditingController();
  final _key = TextEditingController();
  final _goal = TextEditingController();
  final _packages = TextEditingController();
  bool _configEdited = false;
  bool _pickingApps = false;

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addObserver(this);
    _controller.addListener(_changed);
    _goal.text = _controller.goal;
    _packages.text = (_controller.allowedPackages.toList()..sort()).join(', ');
    _initialize();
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
        builder: (_) => AiPolicyAppPicker(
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
    if (state == AppLifecycleState.resumed) {
      _controller.refreshSnapshot(clearError: false);
    }
  }

  @override
  void dispose() {
    WidgetsBinding.instance.removeObserver(this);
    _controller.removeListener(_changed);
    // An injected controller is also page-owned; secrets cannot survive closing.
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
    final result = _controller.result;
    return Scaffold(
      appBar: AppBar(title: const Text('AI 近期复盘'), actions: [
        IconButton(
          tooltip: '刷新当前安排',
          onPressed: ready ? _controller.refreshSnapshot : null,
          icon: const Icon(Icons.refresh),
        ),
      ]),
      body: ListView(padding: const EdgeInsets.all(16), children: [
        const Text('描述近期安排与目标，点击分析后获取复盘和下一步建议。建议由你选择，不会自动写规则或启用监督。'),
        const SizedBox(height: 12),
        TextField(
            controller: _goal,
            enabled: ready,
            minLines: 3,
            maxLines: 7,
            maxLength: 4000,
            decoration: const InputDecoration(labelText: '目标与近期安排'),
            onChanged: _inputChanged),
        TextField(
            controller: _packages,
            enabled: ready,
            autocorrect: false,
            enableSuggestions: false,
            decoration:
                const InputDecoration(labelText: '允许应用包名（最多20个，空格或逗号分隔）'),
            onChanged: _inputChanged),
        Align(
            alignment: Alignment.centerLeft,
            child: TextButton.icon(
              onPressed: ready ? _chooseApps : null,
              icon: const Icon(Icons.apps),
              label: const Text('从本机应用中选择'),
            )),
        SelectableText(
            _controller.allowedPackages.isEmpty
                ? '允许应用：无'
                : '允许应用：${(_controller.allowedPackages.toList()..sort()).join('、')}',
            key: const Key('ai-review-packages')),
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
            decoration: const InputDecoration(labelText: 'API 密钥（仅本次页面）'),
            onChanged: _configChanged),
        const Text('端点和模型可保存；密钥仅保留在本次页面，不会传给规则草案页面。'),
        Align(
            alignment: Alignment.centerLeft,
            child: TextButton(
              onPressed: ready ? _controller.saveConfig : null,
              child: const Text('保存端点和模型'),
            )),
        CheckboxListTile(
          key: const Key('ai-review-context'),
          contentPadding: EdgeInsets.zero,
          title: const Text('附带本地保留记录计数（仅本次页面）'),
          subtitle: const Text('改变发送范围会使旧复盘失效，不会自动发送。'),
          value: _controller.includeLocalContext,
          onChanged: ready
              ? (value) => _controller.setIncludeLocalContext(value ?? false)
              : null,
        ),
        const Text('将发送目标、当前时间/时区，以及任务及允许应用规则，含标题时段、启停和冷却字段；'
            '其他应用规则未发送，这只是可发送子集，不是完整安排。规则 ID 不发送。'),
        Text(_controller.includeLocalContext
            ? '还将发送本地保留记录计数、监督/服务状态及仅允许包名前台变化次数。'
                '不发送原始观察、提醒、反馈记录或其中的ID、时间、标题、正文。'
            : '不发送本地观察、提醒、反馈记录或其计数。'),
        const Text('观察约5秒抽样，最多保留200条，记录可能中断；未知或无记录不是未使用，'
            '计数不是完整历史或精确时长。无记录也可分析，但证据有限。'
            '不发送聊天、截图或设备应用列表。只有点击分析才联网，无自动重试。'),
        Text(
            '请求端点：${_controller.config.fullEndpointUrl.isEmpty ? '未配置' : _controller.config.fullEndpointUrl}'),
        ExpansionTile(title: const Text('查看实际发送预览'), children: [
          SelectableText(_controller.sendingPreview,
              key: const Key('ai-review-preview')),
          const Text('发送前会重新读取当前安排并更新此预览，响应后再次核对。密钥只用于请求授权，不在预览中。'),
        ]),
        FilledButton(
            key: const Key('ai-review-analyze'),
            onPressed: ready ? _controller.analyze : null,
            child: const Text('分析并给出建议')),
        TextButton(
            onPressed: !_controller.initializing && !_pickingApps
                ? _controller.cancel
                : null,
            child: const Text('取消本次复盘')),
        if (_controller.busy) const LinearProgressIndicator(),
        if (_controller.error != null)
          Text(_controller.error!,
              key: const Key('ai-review-error'),
              style: TextStyle(color: Theme.of(context).colorScheme.error)),
        if (_controller.notice != null)
          Text(_controller.notice!, key: const Key('ai-review-notice')),
        if (result != null) ...[
          const Divider(),
          const Text('AI复盘与建议', key: Key('ai-review-result')),
          Text(result.summary),
          if (result.limitations.isNotEmpty) ...[
            const Text('本次分析的限制'),
            for (final limitation in result.limitations) Text('• $limitation'),
          ],
          if (result.suggestions.isEmpty)
            const Text('本次没有下一步建议，可保留当前安排或补充目标后重新分析。'),
          if (widget.onUseSuggestion == null && result.suggestions.isNotEmpty)
            const Text('规则草案入口尚未接入，当前不能采纳建议。'),
          for (var index = 0; index < result.suggestions.length; index++)
            Card(
                child: Padding(
                    padding: const EdgeInsets.all(12),
                    child: Column(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      children: [
                        Text(result.suggestions[index].title),
                        Text(result.suggestions[index].reason),
                        Text('下一步目标：${result.suggestions[index].nextGoal}'),
                        FilledButton(
                            key: ValueKey('ai-review-use-$index'),
                            onPressed: ready &&
                                    !_controller.suggestionUsed &&
                                    widget.onUseSuggestion != null
                                ? () => _controller.useSuggestion(
                                    index, widget.onUseSuggestion)
                                : null,
                            child: const Text('以此生成规则草案')),
                        const Text('仅进入草案页面；仍需你重新填写密钥、显式生成并确认后才新增停用规则。'),
                      ],
                    ))),
        ],
        const SizedBox(height: 24),
      ]),
    );
  }
}
