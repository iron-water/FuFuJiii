# integration_test 运行安全须知（R4-SAFE-RUNNER）

## 事故背景（必须读）

`flutter test -d <device> integration_test/...` 的 tearDownAll 会自动执行
`adb uninstall <applicationId>`。在 R4-NATIVE(-R1) 会话中，这一自动卸载清掉了
emulator-5584（FuFuJiiiM1）上 `com.mindful.android.fufujiii.debug` 的全部应用数据
（8 条规则、全部 events/observations/feedback、SharedPrefs）。首轮日志可见
`DELETE_FAILED_INTERNAL_ERROR`（且目标包名漏掉 `.fufujiii.debug` 后缀），后续轮次
卸载实际成功但日志不打印成功行。这是工具自动副作用，不是"没删数据"。

运行集成测试前必须遵守以下专用空 AVD 隔离规则，避免误删日常模拟器或真机上的应用数据。

## 规则

1. **绝不在有任何真实数据的设备上跑 `flutter test -d`**。产品/日常调试
   模拟器（FuFuJiiiM1 = emulator-5584）和真机一律禁止。
2. 只能在**专用空测试 AVD** 上跑：AVD 名必须精确为 `FuFuJiiiIntegrationOnly`，
   serial 必须精确为 `emulator-5586`，且该 AVD 上不得存在
   `com.mindful.android` 或 `com.mindful.android.fufujiii.debug` 任一已装包
   （装上就意味着已有数据，harness tearDown 会删）。
3. 统一入口：`scripts/verify-native-bridge.ps1`，例如：

   ```powershell
   pwsh -NoProfile -File scripts\verify-native-bridge.ps1 `
       -Serial emulator-5586 `
       -TestTarget integration_test/ai_policy_native_test.dart
   ```

   runner 会在跑测试前做只读校验（AVD 名、包清单），不符即拒绝；
   **不提供 Force/Wipe/SkipSafety**，也不会替你创建 AVD、卸载、清数据、
   改时钟或 kill-server。你要先自己备好干净的 `FuFuJiiiIntegrationOnly` AVD。
4. harness 的 tearDownAll 仍会尝试卸载被测包——在隔离空 AVD 上这只影响
   临时 harness 数据；每次跑完该 AVD 应视为已脏，下次跑前由人重建。
5. 不要把"测试 3/3 绿"当成数据安全的证据：绿只说明用例通过，不说明
   tearDown 没有副作用。
