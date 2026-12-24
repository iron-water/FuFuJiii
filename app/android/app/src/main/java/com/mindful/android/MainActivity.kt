/*
 *
 *  *
 *  *  * Copyright (c) 2024 Mindful (https://github.com/akaMrNagar/Mindful)
 *  *  * Author : Pawan Nagar (https://github.com/akaMrNagar)
 *  *  *
 *  *  * This source code is licensed under the GPL-2.0 license license found in the
 *  *  * LICENSE file in the root directory of this source tree.
 *  *
 *
 */
package com.mindful.android

import android.content.Intent
import android.os.Bundle
import androidx.activity.result.ActivityResultLauncher
import androidx.activity.result.contract.ActivityResultContracts
import com.mindful.android.helpers.AlarmTasksSchedulingHelper.scheduleMidnightResetTask
import com.mindful.android.helpers.device.NotificationHelper
import com.mindful.android.helpers.storage.SharedPrefsHelper
import io.flutter.embedding.android.FlutterFragmentActivity
import io.flutter.embedding.engine.FlutterEngine
import com.mindful.android.secrets.SecretStoreBridge
import io.flutter.plugin.common.MethodChannel
import com.mindful.android.supervision.SupervisionBridge
import com.mindful.android.supervision.NotificationReplyBridge
import com.mindful.android.momentum.MomentumBridge
import com.mindful.android.shizuku.ShizukuBridge
import com.mindful.android.sandbox.SandboxBridge

class MainActivity : FlutterFragmentActivity() {
    private lateinit var fgMethodCallHandler: FgMethodCallHandler
    private lateinit var vpnPermissionLauncher: ActivityResultLauncher<Intent>
    private var supervisionBridge: SupervisionBridge? = null
    private var notificationRepliesChannel: MethodChannel? = null
    private var momentumBridge: MomentumBridge? = null
    private var momentumChannel: MethodChannel? = null
    private var shizukuBridge: ShizukuBridge? = null
    private var shizukuChannel: MethodChannel? = null
    private var sandboxBridge: SandboxBridge? = null
    private var sandboxChannel: MethodChannel? = null
    private var secretsChannel: MethodChannel? = null

    override fun onCreate(savedInstanceState: Bundle?) {

        // Store uncaught exceptions
        Thread.setDefaultUncaughtExceptionHandler { _: Thread?, exception: Throwable ->
            SharedPrefsHelper.insertCrashLogToPrefs(
                this, exception
            )
        }

        // Register notification channels
        NotificationHelper.registerNotificationChannels(this)

        // Register VPN permission launcher
        vpnPermissionLauncher = registerForActivityResult(
            ActivityResultContracts.StartActivityForResult()
        ) { }

        // initialize method channel and bind to services
        fgMethodCallHandler = FgMethodCallHandler(
            context = this,
            activity = this,
            vpnPermLauncher = vpnPermissionLauncher
        )

        // Schedule midnight 12 task if already not scheduled
        scheduleMidnightResetTask(this, true)
        super.onCreate(savedInstanceState)
    }


    override fun configureFlutterEngine(flutterEngine: FlutterEngine) {
        sandboxChannel?.setMethodCallHandler(null)
        sandboxBridge?.close()
        sandboxBridge = SandboxBridge(applicationContext)
        sandboxChannel = MethodChannel(flutterEngine.dartExecutor.binaryMessenger, "fufujiii.sandbox.v1")
            .also { it.setMethodCallHandler(sandboxBridge) }
        shizukuChannel?.setMethodCallHandler(null)
        shizukuBridge?.close()
        shizukuBridge = ShizukuBridge(this)
        shizukuChannel = MethodChannel(flutterEngine.dartExecutor.binaryMessenger, "fufujiii.shizuku.v1")
            .also { it.setMethodCallHandler(shizukuBridge) }
        notificationRepliesChannel?.setMethodCallHandler(null)
        notificationRepliesChannel = MethodChannel(
            flutterEngine.dartExecutor.binaryMessenger, "fufujiii.notificationReplies.v1"
        ).also { it.setMethodCallHandler(NotificationReplyBridge(applicationContext)) }
        momentumChannel?.setMethodCallHandler(null)
        momentumBridge = MomentumBridge(this)
        momentumChannel = MethodChannel(
            flutterEngine.dartExecutor.binaryMessenger, "fufujiii.momentum.v1"
        ).also { it.setMethodCallHandler { call, result ->
            momentumBridge?.onMethodCall(call, result) ?: result.notImplemented()
        } }
        secretsChannel?.setMethodCallHandler(null)
        secretsChannel = MethodChannel(
            flutterEngine.dartExecutor.binaryMessenger, SecretStoreBridge.CHANNEL
        ).also { it.setMethodCallHandler(SecretStoreBridge(applicationContext)) }
        supervisionBridge = SupervisionBridge(this)
        MethodChannel(flutterEngine.dartExecutor.binaryMessenger, "fufujiii.supervision.v1")
            .setMethodCallHandler { call, result ->
                supervisionBridge?.onMethodCall(call, result) ?: result.notImplemented()
            }
        val methodChannel = MethodChannel(
            flutterEngine.dartExecutor.binaryMessenger,
            AppConstants.FLUTTER_METHOD_CHANNEL_FG
        )
        methodChannel.setMethodCallHandler(fgMethodCallHandler)

        // Get the self start status
        val isSelfStart =
            intent.getBooleanExtra(AppConstants.INTENT_EXTRA_IS_SELF_RESTART, false)

        // Update self start status on flutter side
        methodChannel.invokeMethod("updateSelfStartStatus", isSelfStart)
        super.configureFlutterEngine(flutterEngine)
    }


    override fun onDestroy() {
        secretsChannel?.setMethodCallHandler(null)
        secretsChannel = null
        sandboxChannel?.setMethodCallHandler(null)
        sandboxChannel = null
        sandboxBridge?.close()
        sandboxBridge = null
        shizukuChannel?.setMethodCallHandler(null)
        shizukuChannel = null
        shizukuBridge?.close()
        shizukuBridge = null
        notificationRepliesChannel?.setMethodCallHandler(null)
        notificationRepliesChannel = null
        momentumChannel?.setMethodCallHandler(null)
        momentumChannel = null
        momentumBridge?.dispose()
        momentumBridge = null
        supervisionBridge?.dispose()
        supervisionBridge = null
        fgMethodCallHandler.dispose()
        super.onDestroy()
    }

    companion object {
        private const val TAG = "Mindful.MainActivity"
    }
}
