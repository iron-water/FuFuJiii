# FuFuJiii 产物核对

本项目历史候选包记录见[交付记录档案](../../docs/archive/records/2026-11/CURRENT-DELIVERY.md)，最新产物实况见[构建与产物管理](../../docs/operations/build-and-release.md)。不要将上游商店签名或上游发布包的证书当作 FuFuJiii 的发布证明。

在 PowerShell 中计算待核对 APK 的摘要：

```powershell
Get-FileHash -LiteralPath 'C:/path/to/FuFuJiii-candidate.apk' -Algorithm SHA256
```

将摘要与对应交付记录中的具体产物比对。文件名本身不能证明包身份，也不能将旧候选的运行结果用于新候选。

如需查看 APK 的签名，可使用本机 Android SDK build-tools 中的 `apksigner`：

```text
apksigner verify --print-certs --verbose C:/path/to/FuFuJiii-candidate.apk
```

当前开发候选使用本地 debug 签名；本文不提供未经核对的固定证书指纹，不声称经过 Google Play 签名或商店发布。哈希核对确认具体字节，签名核对确认签名身份；二者均不证明功能、安全性或产品验收通过。

构建步骤见[构建说明](CONTRIBUTING.md)。真实端点、目标真机和 OEM 验收仍有缺口，以交付记录为准。
