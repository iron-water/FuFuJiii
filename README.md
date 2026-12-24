# FuFuJiii

基于 Mindful（`v1.3.5+145` / GPL-2.0）二次开发的 Android 本地监控、提醒、PRoot 执行沙箱与单 Agent 助手，以及面向原生 `.NET for Android` 与 `FuFuCode` FUMO 内核的迁移线。

## 当前双轨结构

- **轨道 A · Flutter + Kotlin（`app/`）**：默认入口已切至单 Agent 界面（`AgentHomeScreen` / `AgentChatScreen`，旧四栏保留在 `/legacyHome`）；集成 20 个严格本地工具（监督规则、观察时间线、N9/N10 通知交互与文字回复、Momentum M1 承诺与判决、Shizuku `13.1.5` 受限四权限、PRoot + Alpine 执行沙箱、Android Keystore AES-GCM 密钥存储）。
- **轨道 B · `.NET for Android`（`app-dotnet/`，`io.fufujiii.dotnet.preview`）**：纯 C# 实现 `FuFuJiii.Core` 与 `FuFuJiii.Android`，嵌入 `FuFuCode` FUMO 引擎、`MinisProviderConfig`、Go 静态 `tsnet` 模型代理及 6 域宿主控制器。

## 各轨入口

- Flutter / Kotlin 轨道：[`app/README.md`](app/README.md) · [`app/docs/ORIGIN.md`](app/docs/ORIGIN.md)
- `.NET for Android` 轨道：[`app-dotnet/README.md`](app-dotnet/README.md)
- 隐私与卫生守卫：`pwsh -NoProfile -File scripts/ci/privacy-guard.ps1`

## 边界说明

- AI 模型端点、密钥及连接需由机主显式配置与触发；模块单测或隔离测试通过不代表真机、OEM 后台或真实模型端到端验收通过。
- 开发工具链（`.tools/`）、只读参考（`.reference/`）、历史证据（`artifacts/`）、本机运行态（`.fufucode/`、`.claude/`）、本地文档与本机 `adbkey` 均不提交 Git。
