# FuFuJiii .NET for Android

`app-dotnet/` 使用 .NET 11，在本机运行 FUMO 会话和 PRoot 沙箱工具。跨设备 `FumoHost` 远控仍在规划中。

Android 迁移预览。入口是单 Agent 问答页，使用原版 FUMO 处理消息流和工具续轮。安装包 `io.fufujiii.dotnet.preview` 拥有独立数据目录。

## 构建

Windows 构建需要 .NET 11 SDK、`android` workload、Android SDK 平台 37.2、NDK `27.0.12077973` 和 JDK 21。Core 只引用 `FuFuCode.Fumo.Kernel` 和 `FuFuCode.Fumo.Protocols`。默认查找和 FuFuJiii 同级的 FuFuCode 仓库。若放在其他位置，可为以下两条 .NET 命令添加 `-p:FumoSourceDir=<FuFuCode 的 src 绝对路径>`。

在 FuFuJiii 仓库根目录执行以下命令。

```powershell
dotnet test app-dotnet/FuFuJiii.Core.Tests/FuFuJiii.Core.Tests.csproj
dotnet build app-dotnet/FuFuJiii.Android/FuFuJiii.Android.csproj `
  "-p:AndroidSdkDirectory=$env:LOCALAPPDATA/Android/Sdk" `
  "-p:JavaSdkDirectory=C:/Program Files/Android/Android Studio/jbr"
```

默认 NDK 位于 `$env:LOCALAPPDATA/Android/Sdk/ndk/27.0.12077973`，可用 `-p:AndroidNdkDir=<NDK 目录>` 覆盖。构建从仓根 `shared/sandbox/` 读取 `exec.c`、`assets/sandbox/` 与 `jniLibs/arm64-v8a/`，无需 `app/`。运行资产只适用于 ARM64。调试包同时包含 ARM64 和 x86_64 的 .NET 运行时。

可在本机校验签名包内的沙箱清单和启动器，无需安装。

```powershell
python scripts/sandbox/verify_apk.py app-dotnet/FuFuJiii.Android/bin/Debug/net11.0-android/io.fufujiii.dotnet.preview-Signed.apk
```

## 体验

- 初次启动进入离线验证模式。点「把『明早读书』保存为提醒草稿」填入输入框，再发送。确认卡展示将保存的条目，选择允许一次或拒绝后可看到真实本机回执。底部胶囊切换「对话」「草稿」「设置」，输入框位于对话页的导航上方。
- 「设置」接受 OpenAI Chat Completions 兼容的 HTTP/HTTPS 基址和模型 ID，可导入 Minis 导出的 JSON，刷新 `/v1/models` 或自定义基址的模型目录，并在本机恢复上次选择。更换模型会开启新对话，API 密钥可选择用 Android Keystore 加密保存。应用重启只恢复配置，不自动发起推理。
- 本机草稿只有一个槽位。确认保存会替换现有草稿，草稿不会安排系统提醒。运行中可停止，离开页面会取消当前回合，已确认并写入的草稿继续保留。
