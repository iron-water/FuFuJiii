import 'package:flutter/material.dart';
import 'package:mindful/core/enums/item_position.dart';
import 'package:mindful/core/extensions/ext_num.dart';
import 'package:mindful/ui/common/content_section_header.dart';
import 'package:mindful/ui/common/default_list_tile.dart';
import 'package:mindful/ui/common/rounded_container.dart';
import 'package:mindful/ui/common/styled_text.dart';

/// Read-only description of the execution sandbox.
///
/// The sandbox is **not implemented**. This screen exists so the capability
/// surface stays honest: it lists what a sandbox would and would not guarantee
/// and states plainly that nothing can be executed yet. Do not add an "execute"
/// control here until the native runner, its timeouts and its output limits are
/// actually wired and verified.
class AssistantSandboxScreen extends StatelessWidget {
  const AssistantSandboxScreen({super.key});

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    return Scaffold(
      appBar: AppBar(title: const Text('执行沙箱')),
      body: ListView(
        padding: const EdgeInsets.fromLTRB(16, 8, 16, 32),
        children: [
          RoundedContainer(
            width: double.infinity,
            margin: const EdgeInsets.only(top: 8),
            padding: const EdgeInsets.all(18),
            color: theme.colorScheme.errorContainer,
            alignment: Alignment.centerLeft,
            child: DefaultTextStyle.merge(
              style: TextStyle(color: theme.colorScheme.onErrorContainer),
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Row(
                    children: [
                      const Icon(Icons.block, size: 20),
                      8.hBox,
                      const Text('尚未启用',
                          style: TextStyle(fontWeight: FontWeight.w600)),
                    ],
                  ),
                  10.vBox,
                  const Text(
                    '执行沙箱还没有接入。当前这个页面只说明它一旦启用会遵守什么约束，'
                    '没有任何可以运行命令的入口。',
                    style: TextStyle(fontSize: 13, height: 1.6),
                  ),
                ],
              ),
            ),
          ),
          const ContentSectionHeader(title: '它不会是什么'),
          DefaultListTile(
            titleText: '不是强安全边界',
            subtitleText: '沙箱里的命令仍可能读到你挂载进去的目录，不能当作不可逃逸的隔离',
            leadingIcon: Icons.warning_amber_outlined,
            position: ItemPosition.top,
          ),
          DefaultListTile(
            titleText: '不会自动执行',
            subtitleText: '任何命令都需要你先看清它要做什么，再明确同意',
            leadingIcon: Icons.visibility_outlined,
            position: ItemPosition.mid,
          ),
          DefaultListTile(
            titleText: '不会碰到设备能力',
            subtitleText: '日历、剪贴板、通知等设备能力单独授权，不随沙箱一起放开',
            leadingIcon: Icons.phonelink_lock_outlined,
            position: ItemPosition.bottom,
          ),
          const ContentSectionHeader(title: '启用后会有的约束'),
          RoundedContainer(
            width: double.infinity,
            padding: const EdgeInsets.all(16),
            color: theme.colorScheme.surfaceContainer,
            alignment: Alignment.centerLeft,
            child: const Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                StyledText('固定的执行超时上限', fontSize: 13, height: 1.7),
                StyledText('固定的输出长度上限，不无限回传', fontSize: 13, height: 1.7),
                StyledText('结束时清理子进程，不留下后台残留', fontSize: 13, height: 1.7),
                StyledText('命令以参数数组传递，不通过 shell 拼接', fontSize: 13, height: 1.7),
                StyledText('只能在会话工作目录内读写', fontSize: 13, height: 1.7),
              ],
            ),
          ),
          const ContentSectionHeader(title: '现状'),
          RoundedContainer(
            width: double.infinity,
            padding: const EdgeInsets.all(16),
            color: theme.colorScheme.surfaceContainer,
            alignment: Alignment.centerLeft,
            child: StyledText(
              '沙箱所需的 Linux 环境与文件系统都还没有落地。'
              '在它真正可用之前，助手只能做本机记录查询和规则草案，不会执行命令。',
              isSubtitle: true,
              height: 1.6,
            ),
          ),
        ],
      ),
    );
  }
}
