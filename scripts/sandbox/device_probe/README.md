# 保留产品数据的手机沙箱检查

这是**独立 Android APK**，包名固定 `com.fufujiii.sandbox.probe`。它在自己的 UID、数据目录里复用 FuFuJiii 的 Kotlin 沙箱源码、C launcher 和运行资产；不包含 Flutter UI、模型调用或产品数据库，也不申请网络、存储、Shizuku 或无障碍权限。

不用 `flutter test -d` / integration_test / connectedAndroidTest，不自动 install、uninstall、clear-data。构建脚本仅生成 APK。设备动作必须单独检查并执行。

## 步骤

1. 显式选择机主允许的 serial / user 0；记录产品安装身份。首次安装前确认检查包不存在；若已存在，先对账，不清数据。
2. 设置本次进程的 `JAVA_HOME`（JDK 21）及 `ANDROID_HOME`，在仓库根执行：

```powershell
./app/android/gradlew.bat -p scripts/sandbox/device_probe assembleDebug --max-workers=1
python scripts/sandbox/verify_apk.py scripts/sandbox/device_probe/build/outputs/apk/debug/FuFuJiiiSandboxProbe-debug.apk
```

3. 用 `aapt2 dump badging` / output-metadata.json 核实包名后，手动安装上述**独立** APK；不对产品包运行安装。检查包的有界更新可使用 `-r`；遇系统拒绝/确认等待须停止并交给机主，不绕过安全设置。
4. shell-only provider 仅允许固定 `run` / `status`，不接受任意命令：

```powershell
adb -s <serial> shell content call --user 0 --uri content://com.fufujiii.sandbox.probe --method run
adb -s <serial> shell content call --user 0 --uri content://com.fufujiii.sandbox.probe --method status
adb -s <serial> shell run-as com.fufujiii.sandbox.probe cat files/probe-report.json
```

5. 结果结束后仅停止检查包：`adb -s <serial> shell am force-stop --user 0 com.fufujiii.sandbox.probe`。重新读取进程与产品安装身份并记录。保留检查包/报告，不自动卸载。再次运行须明确重启检查进程；不清数据。

## 断言与边界

9 项：健康检查、Shell/工作区写入、Python JSON/sqlite3/ssl/中文、exit 7、stdout+stderr 120004 bytes 限量、真实超时、已 running 再取消、预取消禁止启动、不同 session 工作区互不混用。

`cleanup=unknown` 保留真实边界；通过不证明恶意脱离进程完全回收，不证明 PRoot 强文件/网络隔离。通过不等于产品 Flutter MethodChannel/真实模型/UI 全链路验收。安装元数据相同不等于全业务数据逐字节备份；本工具根本不读取或写入产品业务数据。
