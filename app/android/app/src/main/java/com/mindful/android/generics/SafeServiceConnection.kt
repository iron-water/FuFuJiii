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
package com.mindful.android.generics

import android.app.Service
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.ServiceConnection
import android.os.IBinder
import android.util.Log
import com.mindful.android.helpers.storage.SharedPrefsHelper
import com.mindful.android.utils.Utils
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

/**
 * SafeServiceConnection is a generic class that facilitates the connection, binding, and management of an Android Service.
 * It provides methods to start, bind, unbind, and check the connection status of the service.
 *
 * @param <T> The type of Service this class is designed to connect to.</T>
 */
class SafeServiceConnection<T : Service>(
    private val context: Context,
    private val serviceClass: Class<T>,
) : ServiceConnection {

    @Volatile
    var service: T? = null
        private set
    val isActive: Boolean get() = service != null

    private var mBinding = false
    @Volatile
    private var connectionLatch: CountDownLatch? = null
    private var mOnServiceConnected: ((service: T) -> Unit)? = null

    override fun onServiceConnected(name: ComponentName, binder: IBinder) {
        try {
            val binderService = (binder as ServiceBinder<T>?)?.service

            binderService?.let {
                service = it
                synchronized(this) {
                    mBinding = true
                    connectionLatch?.countDown()
                }
                mOnServiceConnected?.invoke(it)
            }
        } catch (ignored: Exception) {
        }
    }

    override fun onServiceDisconnected(name: ComponentName) {
        // The platform already considers this binding disconnected. Mark it
        // locally instead of calling unbind again (which throws on some OEMs).
        synchronized(this) {
            mBinding = false
            service = null
            connectionLatch = null
        }
    }

    /**
     * Checks if the service is currently connected.
     *
     * @return True if the service is connected; false otherwise.
     */
//    val isConnected: Boolean get() = service != null

    /**
     * Binds the service if it is currently running.
     *
     * @return True when a bind request was issued (or was already active),
     * false when the service is not running or the platform rejected it.
     */
    fun bindService(requireRunning: Boolean = true): Boolean {
        if (service != null) return true
        synchronized(this) {
            if (mBinding) return true
            if (requireRunning && !Utils.isServiceRunning(context, serviceClass)) return false
            connectionLatch = CountDownLatch(1)
        }
        val accepted = try {
            val bindIntent = Intent(context, serviceClass)
            bindIntent.setAction(ServiceBinder.ACTION_BIND_TO_MINDFUL)
            context.bindService(
                bindIntent,
                this,
                Context.BIND_WAIVE_PRIORITY,
            )
        } catch (e: Exception) {
            SharedPrefsHelper.insertCrashLogToPrefs(context, e)
            Log.e(
                "Mindful.SafeServiceConnection",
                "bindService: Failed to bind " + serviceClass.name,
                e
            )
            false
        }
        synchronized(this) {
            if (accepted) {
                mBinding = true
            } else {
                connectionLatch = null
            }
        }
        return accepted
    }

    /**
     * Unbinds the service if it is currently bound.
     */
    fun unBindService() {
        synchronized(this) {
            if (mBinding) {
                try {
                    context.unbindService(this)
                } catch (e: Exception) {
                    SharedPrefsHelper.insertCrashLogToPrefs(context, e)
                    Log.e(
                        "Mindful.SafeServiceConnection",
                        "unBindService: Failed to unbind " + serviceClass.name,
                        e
                    )
                } finally {
                    mBinding = false
                    service = null
                    connectionLatch = null
                }
            }
        }
    }

    /**
     * Waits for the asynchronous onServiceConnected callback. Safe to call from
     * a Worker thread; never call it on the main thread.
     */
    fun awaitConnected(timeoutMs: Long = 5_000L): T? {
        if (service != null) return service
        val latch = synchronized(this) { connectionLatch } ?: return null
        return try {
            if (latch.await(timeoutMs, TimeUnit.MILLISECONDS)) service else null
        } catch (_: InterruptedException) {
            Thread.currentThread().interrupt()
            null
        }
    }

    /**
     * Starts and binds the service if it is not already running.
     */
    fun startAndBind(): Boolean {
        if (!Utils.isServiceRunning(context, serviceClass)) {
            try {
                context.startService(
                    Intent(
                        context,
                        serviceClass
                    ).setAction(ServiceBinder.ACTION_START_MINDFUL_SERVICE)
                )
            } catch (e: Exception) {
                SharedPrefsHelper.insertCrashLogToPrefs(context, e)
                Log.e(
                    "Mindful.SafeServiceConnection",
                    "startAndBind: Failed to start " + serviceClass.name,
                    e
                )
                return false
            }
        }
        // startService may still be in the process of creating the component;
        // bindService will connect once it is ready and starts it if necessary.
        return bindService(requireRunning = false)
    }

    /**
     * Sets a callback to be invoked when the service successfully connects.
     *
     * @param callback The callback to be triggered upon successful connection.
     */
    fun setOnConnectedCallback(callback: ((service: T) -> Unit)) {
        mOnServiceConnected = callback
    }
}
