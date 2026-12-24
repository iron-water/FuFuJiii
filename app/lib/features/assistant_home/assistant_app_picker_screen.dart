import 'package:flutter/material.dart';
import 'package:mindful/core/enums/item_position.dart';
import 'package:mindful/core/extensions/ext_num.dart';
import 'package:mindful/core/services/method_channel_service.dart';
import 'package:mindful/models/app_info.dart';
import 'package:mindful/ui/common/application_icon.dart';
import 'package:mindful/ui/common/content_section_header.dart';
import 'package:mindful/ui/common/default_list_tile.dart';
import 'package:mindful/ui/common/rounded_container.dart';
import 'package:mindful/ui/common/styled_text.dart';

/// App picker that returns the chosen package names to its caller.
///
/// The value is a `List<String>` of package names, popped through
/// `Navigator.pop`, so callers can share the same allow-list semantics the AI
/// policy flow already uses. Manual package entry is supported because some
/// launchers do not expose every installed app.
class AssistantAppPickerScreen extends StatefulWidget {
  const AssistantAppPickerScreen({
    super.key,
    this.initialPackages = const <String>{},
    this.loader,
    this.onDone,
  });

  final Set<String> initialPackages;
  final Future<List<AppInfo>> Function()? loader;

  /// Receives the chosen package names when the user confirms.
  ///
  /// When provided, the caller decides what to do with the selection (for
  /// example, push it into the policy draft). Otherwise the names are returned
  /// through `Navigator.pop`.
  final Future<void> Function(List<String> packages)? onDone;

  @override
  State<AssistantAppPickerScreen> createState() =>
      _AssistantAppPickerScreenState();
}

class _AssistantAppPickerScreenState extends State<AssistantAppPickerScreen> {
  late final Set<String> _selected = Set<String>.of(widget.initialPackages);
  late final TextEditingController _query = TextEditingController();
  late final TextEditingController _manual = TextEditingController();
  List<AppInfo> _apps = const [];
  bool _loading = true;
  String? _error;

  @override
  void initState() {
    super.initState();
    _load();
  }

  @override
  void dispose() {
    _query.dispose();
    _manual.dispose();
    super.dispose();
  }

  Future<void> _load() async {
    setState(() => _loading = true);
    try {
      final loader =
          widget.loader ?? MethodChannelService.instance.fetchDeviceAppsInfo;
      final apps = await loader();
      if (!mounted) return;
      setState(() {
        _apps = List<AppInfo>.of(apps)
          ..sort(
              (a, b) => a.name.toLowerCase().compareTo(b.name.toLowerCase()));
        _error = null;
      });
    } catch (e) {
      if (!mounted) return;
      setState(() => _error = '无法读取应用列表：$e');
    } finally {
      if (mounted) setState(() => _loading = false);
    }
  }

  void _toggle(String packageName) {
    setState(() {
      if (!_selected.remove(packageName)) _selected.add(packageName);
    });
  }

  Future<void> _finish() async {
    final packages = _selected.toList(growable: false);
    final done = widget.onDone;
    if (done != null) {
      await done(packages);
      return;
    }
    if (!mounted) return;
    Navigator.of(context).pop(packages);
  }

  void _addManual() {
    final value = _manual.text.trim();
    if (value.isEmpty) return;
    // Must match the native validator exactly
    // (`SupervisionRules.packageNamePattern`), otherwise a name that passes
    // here is rejected on whole-batch save at draft confirmation time.
    final valid =
        RegExp(r'^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)+$');
    if (!valid.hasMatch(value)) {
      ScaffoldMessenger.of(context).showSnackBar(
        const SnackBar(content: Text('包名格式不正确，例如 com.example.app')),
      );
      return;
    }
    setState(() => _selected.add(value));
    _manual.clear();
  }

  List<AppInfo> get _filtered {
    final q = _query.text.trim().toLowerCase();
    if (q.isEmpty) return _apps;
    return _apps
        .where((a) =>
            a.name.toLowerCase().contains(q) ||
            a.packageName.toLowerCase().contains(q))
        .toList(growable: false);
  }

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    final filtered = _filtered;
    return Scaffold(
      appBar: AppBar(
        title: Text('选择应用${_selected.isEmpty ? '' : ' · ${_selected.length}'}'),
        actions: [
          Padding(
            padding: const EdgeInsets.only(right: 8),
            child: TextButton(
              onPressed: _finish,
              child: const Text('完成'),
            ),
          ),
        ],
      ),
      body: Column(
        children: [
          Padding(
            padding: const EdgeInsets.fromLTRB(16, 8, 16, 4),
            child: TextField(
              controller: _query,
              onChanged: (_) => setState(() {}),
              decoration: const InputDecoration(
                isDense: true,
                hintText: '搜索应用名或包名…',
                prefixIcon: Icon(Icons.search),
                border: OutlineInputBorder(),
              ),
            ),
          ),
          Expanded(
            child: ListView(
              padding: const EdgeInsets.fromLTRB(16, 4, 16, 24),
              children: [
                if (_error != null)
                  RoundedContainer(
                    width: double.infinity,
                    padding: const EdgeInsets.all(14),
                    color: theme.colorScheme.errorContainer,
                    alignment: Alignment.centerLeft,
                    child: Text(_error!,
                        style: TextStyle(
                            color: theme.colorScheme.onErrorContainer)),
                  ),
                _manualEntry(theme),
                const ContentSectionHeader(title: '已安装应用'),
                if (_loading)
                  const Padding(
                    padding: EdgeInsets.symmetric(vertical: 24),
                    child: Center(child: CircularProgressIndicator()),
                  )
                else if (filtered.isEmpty)
                  Padding(
                    padding: const EdgeInsets.symmetric(vertical: 24),
                    child: StyledText('没有匹配的应用。可在上方手填包名。',
                        isSubtitle: true, textAlign: TextAlign.center),
                  )
                else
                  for (var i = 0; i < filtered.length; i++)
                    DefaultListTile(
                      titleText: filtered[i].name,
                      subtitleText: filtered[i].packageName,
                      leading: ApplicationIcon(appInfo: filtered[i]),
                      trailing: _selected.contains(filtered[i].packageName)
                          ? Icon(Icons.check_circle,
                              color: theme.colorScheme.primary)
                          : const Icon(Icons.circle_outlined),
                      position: i == 0
                          ? ItemPosition.top
                          : i == filtered.length - 1
                              ? ItemPosition.bottom
                              : ItemPosition.mid,
                      onPressed: () => _toggle(filtered[i].packageName),
                    ),
                if (_selected.isNotEmpty) ...[
                  const ContentSectionHeader(title: '已选择'),
                  Wrap(
                    spacing: 8,
                    runSpacing: 8,
                    children: [
                      for (final pkg in _selected)
                        InputChip(
                          label:
                              Text(pkg, style: const TextStyle(fontSize: 11)),
                          onDeleted: () => _toggle(pkg),
                        ),
                    ],
                  ),
                  10.vBox,
                  StyledText(
                    '选中的应用决定建议可以落在哪些包上。'
                    '已有规则会作为基线整体发送（用于版本校验），其中可能包含其他包名。',
                    isSubtitle: true,
                    height: 1.5,
                  ),
                ],
              ],
            ),
          ),
        ],
      ),
    );
  }

  Widget _manualEntry(ThemeData theme) => Padding(
        padding: const EdgeInsets.only(top: 8, bottom: 4),
        child: Row(
          crossAxisAlignment: CrossAxisAlignment.end,
          children: [
            Expanded(
              child: TextField(
                controller: _manual,
                onSubmitted: (_) => _addManual(),
                decoration: const InputDecoration(
                  isDense: true,
                  labelText: '手填包名',
                  hintText: 'com.example.app',
                  border: OutlineInputBorder(),
                ),
              ),
            ),
            8.hBox,
            FilledButton.tonal(onPressed: _addManual, child: const Text('添加')),
          ],
        ),
      );
}
