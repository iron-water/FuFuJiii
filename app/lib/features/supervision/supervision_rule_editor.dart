import 'package:flutter/material.dart';
import 'package:mindful/core/services/method_channel_service.dart';
import 'package:mindful/models/app_info.dart';
import 'package:mindful/features/supervision/supervision_api.dart';

/// Rule editor extracted from the supervision screen so the new assistant home
/// can host it as its own routed page without duplicating validation.
///
/// Behaviour is unchanged from the embedded version: the same native
/// `SupervisionRule` validation applies, because saving still goes through the
/// caller-supplied [onSave] callback which writes via the supervision bridge.
class SupervisionRuleEditor extends StatefulWidget {
  const SupervisionRuleEditor({
    super.key,
    required this.existing,
    required this.onSave,
  });

  final SupervisionRule? existing;
  final Future<bool> Function(SupervisionRule rule) onSave;

  @override
  State<SupervisionRuleEditor> createState() => _SupervisionRuleEditorState();
}

class _SupervisionRuleEditorState extends State<SupervisionRuleEditor> {
  late final TextEditingController _title = TextEditingController(
    text: widget.existing?.title ?? '',
  );
  late String _kind = widget.existing?.kind ?? 'task';
  late String _packageName = widget.existing?.packageName ?? '';
  late DateTime _start = widget.existing == null
      ? DateTime.now().add(const Duration(minutes: 5))
      : DateTime.fromMillisecondsSinceEpoch(widget.existing!.startsAtMs);
  late DateTime _end = widget.existing == null
      ? DateTime.now().add(const Duration(hours: 1))
      : DateTime.fromMillisecondsSinceEpoch(widget.existing!.endsAtMs);
  late int _cooldown = widget.existing?.cooldownMinutes ?? 10;
  bool _saving = false;
  bool _choosingApp = false;

  @override
  void dispose() {
    _title.dispose();
    super.dispose();
  }

  Future<void> _pickDateTime(bool isStart) async {
    final initial = isStart ? _start : _end;
    final date = await showDatePicker(
      context: context,
      initialDate: initial,
      firstDate: DateTime.now().subtract(const Duration(days: 365)),
      lastDate: DateTime.now().add(const Duration(days: 3650)),
      helpText: isStart ? '选择开始日期' : '选择结束日期',
    );
    if (date == null || !mounted) return;
    final time = await showTimePicker(
      context: context,
      initialTime: TimeOfDay.fromDateTime(initial),
    );
    if (time == null || !mounted) return;
    final value = DateTime(
      date.year,
      date.month,
      date.day,
      time.hour,
      time.minute,
    );
    setState(() {
      if (isStart) {
        _start = value;
      } else {
        _end = value;
      }
    });
  }

  Future<void> _chooseApp() async {
    if (_choosingApp) return;
    setState(() => _choosingApp = true);
    List<AppInfo> apps;
    try {
      apps = await MethodChannelService.instance.fetchDeviceAppsInfo();
    } catch (_) {
      apps = [];
    }
    if (!mounted) return;
    setState(() => _choosingApp = false);
    final selected = await showModalBottomSheet<AppInfo>(
      context: context,
      isScrollControlled: true,
      builder: (context) => SafeArea(
        child: SizedBox(
          height: MediaQuery.sizeOf(context).height * .7,
          child: apps.isEmpty
              ? const Center(child: Text('无法读取设备应用列表。'))
              : ListView.builder(
                  itemCount: apps.length,
                  itemBuilder: (context, index) {
                    final app = apps[index];
                    return ListTile(
                      leading: app.icon.isEmpty
                          ? const Icon(Icons.apps)
                          : Image.memory(app.icon, width: 32, height: 32),
                      title: Text(app.name),
                      subtitle: Text(app.packageName),
                      onTap: () => Navigator.pop(context, app),
                    );
                  },
                ),
        ),
      ),
    );
    if (selected != null && mounted) {
      setState(() {
        _packageName = selected.packageName;
        if (_title.text.trim().isEmpty) _title.text = selected.name;
      });
    }
  }

  Future<void> _submit() async {
    final title = _title.text.trim();
    if (title.isEmpty || title.length > 120) {
      _message('标题需为 1 到 120 个字符。');
      return;
    }
    if (_kind == 'avoidApp' && _packageName.trim().isEmpty) {
      _message('请选择要观察的应用。');
      return;
    }
    if (_end.millisecondsSinceEpoch <= _start.millisecondsSinceEpoch) {
      _message('结束时间必须晚于开始时间。');
      return;
    }
    setState(() => _saving = true);
    final rule = SupervisionRule(
      id: widget.existing?.id ??
          DateTime.now().microsecondsSinceEpoch.toString(),
      title: title,
      kind: _kind,
      packageName: _kind == 'task' ? '' : _packageName.trim(),
      startsAtMs: _start.millisecondsSinceEpoch,
      endsAtMs: _end.millisecondsSinceEpoch,
      enabled: widget.existing?.enabled ?? true,
      cooldownMinutes: _cooldown,
    );
    final saved = await widget.onSave(rule);
    if (mounted) setState(() => _saving = false);
    // The dialog stays open after failures so its controllers retain the user's input.
    if (!saved && mounted) return;
  }

  void _message(String message) => ScaffoldMessenger.of(context)
      .showSnackBar(SnackBar(content: Text(message)));

  @override
  Widget build(BuildContext context) => AlertDialog(
        title: Text(widget.existing == null ? '新建规则' : '编辑规则'),
        content: SizedBox(
          width: 420,
          child: SingleChildScrollView(
            child: Column(
              mainAxisSize: MainAxisSize.min,
              crossAxisAlignment: CrossAxisAlignment.stretch,
              children: [
                TextField(
                  controller: _title,
                  maxLength: 120,
                  decoration: const InputDecoration(labelText: '标题'),
                ),
                const SizedBox(height: 8),
                SegmentedButton<String>(
                  segments: const [
                    ButtonSegment(value: 'task', label: Text('任务提醒')),
                    ButtonSegment(value: 'avoidApp', label: Text('应用提醒')),
                  ],
                  selected: {_kind},
                  onSelectionChanged: _saving
                      ? null
                      : (value) => setState(() => _kind = value.first),
                ),
                if (_kind == 'avoidApp') ...[
                  const SizedBox(height: 12),
                  OutlinedButton.icon(
                    onPressed: _saving || _choosingApp ? null : _chooseApp,
                    icon: const Icon(Icons.apps),
                    label: Text(
                      _choosingApp
                          ? '正在读取…'
                          : _packageName.isEmpty
                              ? '选择应用'
                              : _packageName,
                    ),
                  ),
                ],
                const SizedBox(height: 12),
                OutlinedButton(
                  onPressed: _saving ? null : () => _pickDateTime(true),
                  child: Text('开始：${_format(_start)}'),
                ),
                OutlinedButton(
                  onPressed: _saving ? null : () => _pickDateTime(false),
                  child: Text('结束：${_format(_end)}'),
                ),
                const SizedBox(height: 8),
                DropdownButtonFormField<int>(
                  initialValue: _cooldown,
                  decoration: const InputDecoration(labelText: '提醒冷却时间'),
                  items: (<int>{
                    1,
                    5,
                    10,
                    15,
                    30,
                    60,
                    120,
                    360,
                    720,
                    1440,
                    _cooldown,
                  }.toList()
                        ..sort())
                      .map(
                        (value) => DropdownMenuItem(
                          value: value,
                          child: Text('$value 分钟'),
                        ),
                      )
                      .toList(),
                  onChanged: _saving
                      ? null
                      : (value) {
                          if (value != null) setState(() => _cooldown = value);
                        },
                ),
              ],
            ),
          ),
        ),
        actions: [
          TextButton(
            onPressed: _saving ? null : () => Navigator.pop(context),
            child: const Text('取消'),
          ),
          FilledButton(
            onPressed: _saving ? null : _submit,
            child: _saving
                ? const SizedBox.square(
                    dimension: 18,
                    child: CircularProgressIndicator(strokeWidth: 2),
                  )
                : const Text('保存'),
          ),
        ],
      );

  String _format(DateTime value) =>
      '${MaterialLocalizations.of(context).formatShortDate(value)} ${MaterialLocalizations.of(context).formatTimeOfDay(TimeOfDay.fromDateTime(value))}';
}
