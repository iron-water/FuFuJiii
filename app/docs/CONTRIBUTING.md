# FuFuJiii 本地开发与构建

应用源码位于仓库的 `app/` 目录。使用本项目已有工作副本，不需要另行克隆上游仓库。

工具路径与依赖要求见[本地构建说明](../../docs/operations/build-and-release.md)。从仓库根目录执行现有[验证脚本](../../scripts/verify.ps1)：

```powershell
pwsh -NoProfile -File scripts/verify.ps1 -Task Dependencies
pwsh -NoProfile -File scripts/verify.ps1 -Task Analyze
pwsh -NoProfile -File scripts/verify.ps1 -Task Test
pwsh -NoProfile -File scripts/verify.ps1 -Task NativeTest
pwsh -NoProfile -File scripts/verify.ps1 -Task Build
```

`Dependencies` 会解析依赖，可能访问软件源；`Build` 使用现有依赖构建 debug APK。上述命令是使用说明，本文没有执行构建。

`Analyze` 和 `Test` 在当前脚本中仅覆盖 supervision 的指定目录；`NativeTest` 执行 Android debug 单元测试。它们不代表全仓分析、真实设备行为或真实 AI 端点验收。历史交付快照见[交付记录档案](../../docs/archive/records/2026-11/CURRENT-DELIVERY.md)，最新现状见[项目总览](../../docs/FOR-HUMANS/for-me/项目总览.md)。

修改 Dart 本地化源文件后，可在 `app/` 运行 `flutter gen-l10n`。只有确需更新数据库等生成代码时才运行相应生成器，并审查生成差异。不要为文档或品牌修改重建数据库、迁移包标识或覆盖用户数据。

遵循仓库根目录 [AGENTS.md](../../AGENTS.md) 的所有权与交付约定。没有约定的公开贡献服务、强制上游分支或版权转让安排；原作者声明与 [GPL-2.0](../LICENSE) 保留，见[来源说明](ORIGIN.md)。
