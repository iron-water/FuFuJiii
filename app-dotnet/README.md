# FuFuJiii .NET for Android

`app-dotnet/` 使用 .NET 11，在本机运行 FUMO 会话和 PRoot 沙箱工具。跨设备 `FumoHost` 远控仍在规划中。

Android 迁移预览。入口是单 Agent 问答页，使用原版 FUMO 处理消息流和工具续轮。安装包 `io.fufujiii.dotnet.preview` 拥有独立数据目录。

## 构建

Windows 构建需要 .NET 11 SDK、`android` workload、Android SDK 平台 37.2、NDK `27.0.12077973` 和 JDK 21。Core 只引用 `FuFuCode.Fumo.Kernel` 和 `FuFuCode.Fumo.Protocols`。默认查找和 FuFuJiii 同级的 FuFuCode 仓库。若放在其他位置，可为以下两条 .NET 命令添加 `-p:FumoSourceDir=<FuFuCode 的 src 绝对路径>`。

内核需包含 `KernelEventLog.RecoveryNotice` 和日志末行恢复支持。首次构建请运行完整的 `dotnet build` 以生成 AIDL 和 Java 绑定。Shizuku 使用 13.1.5 的 API、Provider、AIDL 和 shared，默认通过 Maven 恢复。已有 Gradle 缓存时可给 Android 构建命令追加 `-p:ShizukuGradleCache=<Gradle 用户目录>/caches/modules-2/files-2.1`，构建会校验四份 AAR 的 SHA-256。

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

- 首次启动进入离线验证模式。点「把『明早读书』设为本机监督规则」可试用工具审批。允许后会修改本机监督规则。只想体验流程时可以选择拒绝并查看回执。
- 点「项目」查看本机对话、新建项目或置顶当前对话。「+」在当前项目新建对话，同一项目共享工作区。启动时优先打开置顶对话，未置顶时恢复上次选择。每个对话使用独立的 `.jsonl` 事件日志和 `.jsonl.assets/` 附件目录。旧预览版 `agent-sessions.json` 留在原处，不会导入。
- 「设置 → 模型与凭据」支持 Chat Completions、Responses、Anthropic Messages 和 Google Gemini。可导入 Minis JSON，刷新目录并查看上下文长度及图片输入能力。端点使用 HTTPS，本机回环允许 HTTP。更换端点或协议后需要重新填写密钥。可选择使用 Android Keystore 加密保存。空闲时切换模型会保留当前对话。
- 切到后台后，本机前台服务继续运行。打开通知权限后可从通知处理待确认操作。涉及系统设置时请回到应用内确认。提案两分钟后失效。可在「设置 → 设备与运行环境 → Android 权限」申请电池优化豁免。系统仍可能终止进程，重新启动时恢复已写入的记录，未完成操作不会自动获批。
- 在聊天框输入 `/remind +15m 起身活动` 创建一次性本地提醒。用 `/reminders` 查看列表，用 `/cancel-reminder r1` 取消对应编号。提醒命令保存在本机，不发给模型。服务运行时约每 15 秒检查一次，受系统休眠和通知权限影响可能延迟，恢复后补发。
- 在「设置 → 本机数据 → 专注数据库备份」导出私有 SQLite 快照。Shizuku 为可选能力，授权操作仅限本应用的四项权限，并需要前台确认。
