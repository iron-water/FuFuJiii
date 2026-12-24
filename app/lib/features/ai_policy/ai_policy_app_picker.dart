import 'package:flutter/material.dart';
import 'package:mindful/models/app_info.dart';

/// Keeps local application metadata inside the sheet. Only explicit package
/// selections leave it, and only when the owner confirms.
class AiPolicyAppPicker extends StatefulWidget {
  const AiPolicyAppPicker({
    super.key,
    required this.initialPackages,
    required this.loader,
  });

  final Set<String> initialPackages;
  final Future<List<AppInfo>> Function() loader;

  @override
  State<AiPolicyAppPicker> createState() => _AiPolicyAppPickerState();
}

class _AiPolicyAppPickerState extends State<AiPolicyAppPicker> {
  late final _selected = Set<String>.of(widget.initialPackages);
  List<AppInfo> _apps = const [];
  String _query = '';
  bool _loading = true;
  bool _failed = false;

  @override
  void initState() {
    super.initState();
    _load();
  }

  Future<void> _load() async {
    setState(() {
      _loading = true;
      _failed = false;
    });
    try {
      final apps = await widget.loader();
      if (!mounted) return;
      // AppInfo's equality/hashCode are not consistent. Deduplicate by package
      // identity directly, without changing the shared model.
      final unique = <String, AppInfo>{};
      for (final app in apps) {
        if (app.packageName.trim().isNotEmpty) {
          unique.putIfAbsent(app.packageName, () => app);
        }
      }
      final sorted = unique.values.toList()
        ..sort((a, b) {
          final byName = a.name.toLowerCase().compareTo(b.name.toLowerCase());
          return byName != 0 ? byName : a.packageName.compareTo(b.packageName);
        });
      setState(() => _apps = sorted);
    } catch (_) {
      if (!mounted) return;
      setState(() => _failed = true);
    } finally {
      if (mounted) setState(() => _loading = false);
    }
  }

  @override
  Widget build(BuildContext context) {
    final query = _query.trim().toLowerCase();
    final visible = _apps
        .where((app) =>
            app.name.toLowerCase().contains(query) ||
            app.packageName.toLowerCase().contains(query))
        .toList();
    final selected = _selected.toList()..sort();
    return Padding(
      padding: EdgeInsets.only(bottom: MediaQuery.viewInsetsOf(context).bottom),
      child: SafeArea(
        child: SizedBox(
          height: MediaQuery.sizeOf(context).height * .75,
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.stretch,
            children: [
              Expanded(
                child: CustomScrollView(slivers: [
                  SliverToBoxAdapter(
                      child: Column(
                    crossAxisAlignment: CrossAxisAlignment.stretch,
                    children: [
                      const Padding(
                        padding: EdgeInsets.all(16),
                        child: Text('选择允许建议的应用'),
                      ),
                      const Padding(
                        padding: EdgeInsets.symmetric(horizontal: 16),
                        child: Text('列表仅在本机显示。确认后仅使用所选包名。'
                            '手填包名会保留；如需移除，请点击对应包名的删除按钮。'),
                      ),
                      Padding(
                        padding: const EdgeInsets.all(16),
                        child: TextField(
                          decoration: const InputDecoration(
                            labelText: '搜索应用名称或包名',
                            prefixIcon: Icon(Icons.search),
                          ),
                          onChanged: (value) => setState(() => _query = value),
                        ),
                      ),
                      Text('已选择 ${selected.length} 个包名',
                          textAlign: TextAlign.center),
                      if (selected.isNotEmpty)
                        ConstrainedBox(
                          constraints: const BoxConstraints(maxHeight: 96),
                          child: SingleChildScrollView(
                            padding: const EdgeInsets.symmetric(horizontal: 16),
                            child: Wrap(
                              spacing: 8,
                              children: [
                                for (final package in selected)
                                  InputChip(
                                    label: Text(package),
                                    onDeleted: _loading
                                        ? null
                                        : () => setState(
                                            () => _selected.remove(package)),
                                  ),
                              ],
                            ),
                          ),
                        ),
                    ],
                  )),
                  if (!_loading && !_failed && visible.isNotEmpty)
                    SliverList.builder(
                      itemCount: visible.length,
                      itemBuilder: (context, index) => _appTile(visible[index]),
                    )
                  else
                    SliverToBoxAdapter(
                      child: Padding(
                        padding: const EdgeInsets.all(16),
                        child: _status(),
                      ),
                    ),
                ]),
              ),
              Padding(
                padding: const EdgeInsets.all(12),
                child: Row(
                  mainAxisAlignment: MainAxisAlignment.end,
                  children: [
                    TextButton(
                      onPressed: () => Navigator.pop(context),
                      child: const Text('取消'),
                    ),
                    const SizedBox(width: 12),
                    FilledButton(
                      onPressed: _loading || _failed
                          ? null
                          : () =>
                              Navigator.pop(context, Set<String>.of(_selected)),
                      child: const Text('确认选择'),
                    ),
                  ],
                ),
              ),
            ],
          ),
        ),
      ),
    );
  }

  Widget _status() {
    if (_loading) {
      return const Center(
        child: Column(mainAxisSize: MainAxisSize.min, children: [
          CircularProgressIndicator(),
          Text('正在读取本机应用…'),
        ]),
      );
    }
    if (_failed || _apps.isEmpty) {
      return Center(
        child: Column(mainAxisSize: MainAxisSize.min, children: [
          Padding(
            padding: const EdgeInsets.symmetric(horizontal: 16),
            child: Text(
              _failed
                  ? '无法读取本机应用。已有包名保留，可重试或取消后手填。'
                  : '未读取到可选择的应用，可能没有可用应用或读取失败。'
                      '已有包名保留，可重试或取消后手填。',
            ),
          ),
          TextButton(onPressed: _load, child: const Text('重新读取')),
        ]),
      );
    }
    return const Center(child: Text('没有匹配的应用。'));
  }

  Widget _appTile(AppInfo app) => CheckboxListTile(
        key: ValueKey('ai-app-${app.packageName}'),
        title: Text(app.name.isEmpty ? app.packageName : app.name),
        subtitle: Text(app.packageName),
        value: _selected.contains(app.packageName),
        onChanged: (checked) => setState(() {
          if (checked == true) {
            _selected.add(app.packageName);
          } else {
            _selected.remove(app.packageName);
          }
        }),
      );
}
