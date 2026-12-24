# FuFuJiii .NET for Android

> **2026-12-24 方向说明**：主线已确认为 `app-dotnet/` 并升级 `.NET 11`，在自有 OpenMinis 式 PRoot 沙箱内建设接近 `FuFuCode` 的能力，并与 `FumoHost` 平级双向可控。当前 `.csproj` 仍为 `net10.0`（本机仅装 `.NET 11.0.101` 与 Android Studio JBR `21.0.10`）。以下保留原 0.3 预览说明。

Android 迁移预览。入口是单 Agent 问答页，使用原版 FUMO 处理消息流和工具续轮。安装包 `io.fufujiii.dotnet.preview` 拥有独立数据目录。

## 构建

使用 .NET 10 SDK、`android` workload、Android SDK 与 JDK。FUMO 从独立源码目录引用，当前验证基线为 FuFuCode `4046c119acf4992cacd30449a15303a0d700eb7b`。在 FuFuJiii 仓库根目录运行：

```powershell
dotnet build app-dotnet/FuFuJiii.Android/FuFuJiii.Android.csproj `
  "-p:FumoProject=../FuFuCode/src/FuFuCode.Fumo/FuFuCode.Fumo.csproj" `
  "-p:AndroidSdkDirectory=$env:LOCALAPPDATA/Android/Sdk" `
  "-p:JavaSdkDirectory=C:/Program Files/Android/Android Studio/jbr"
```

项目默认查找和 FuFuJiii 同级的 `FuFuCode`。APK 位于 `app-dotnet/FuFuJiii.Android/bin/Debug/net10.0-android/`。

## 体验

- 初次启动进入离线验证模式。点「把『明早读书』保存为提醒草稿」填入输入框，再发送。确认卡展示将保存的条目，选择允许一次或拒绝后可看到真实本机回执。底部胶囊切换「对话」「草稿」「设置」，输入框位于对话页的导航上方。
- 「设置」接受 OpenAI Chat Completions 兼容的 HTTP/HTTPS 基址和模型 ID，可导入 Minis 导出的 JSON，刷新 `/v1/models` 或自定义基址的模型目录，并在本机恢复上次选择。更换模型会开启新对话，API 密钥可选择用 Android Keystore 加密保存。应用重启只恢复配置，不自动发起推理。
- 本机草稿只有一个槽位。确认保存会替换现有草稿，草稿不会安排系统提醒。运行中可停止，离开页面会取消当前回合，已确认并写入的草稿继续保留。
