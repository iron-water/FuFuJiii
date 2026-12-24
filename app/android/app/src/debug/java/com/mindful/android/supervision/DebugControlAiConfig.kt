package com.mindful.android.supervision

import android.content.Context
import android.util.AtomicFile
import org.json.JSONObject
import java.io.File
import java.net.URI

/** Same application-support file as path_provider_android / FileAiPolicyConfigStore. No key field. */
internal class DebugControlAiConfig(context: Context) {
    private val file = File(context.filesDir, "ai_policy_config.json")

    fun get(): Map<String, String> = synchronized(LOCK) {
        try {
            if (!file.exists() && !File(file.path + ".bak").exists()) {
                return@synchronized mapOf("fullEndpointUrl" to "", "model" to "")
            }
            val bytes = AtomicFile(file).openRead().use { input ->
                val output = java.io.ByteArrayOutputStream()
                val buffer = ByteArray(4096)
                while (true) {
                    val count = input.read(buffer)
                    if (count < 0) break
                    if (output.size() + count > DebugControlProtocol.MAX_REQUEST_BYTES) {
                        throw DebugControlProtocol.Failure("config_storage_error")
                    }
                    output.write(buffer, 0, count)
                }
                output.toByteArray()
            }
            val map = DebugControlProtocol.parseObject(bytes)
            DebugControlProtocol.exactKeys(map, setOf("fullEndpointUrl", "model"))
            val config = mapOf("fullEndpointUrl" to (map["fullEndpointUrl"] as? String
                ?: throw DebugControlProtocol.Failure("config_storage_error")),
                "model" to (map["model"] as? String
                    ?: throw DebugControlProtocol.Failure("config_storage_error")))
            // Flutter may have saved an unconfigured form. Never return a legacy endpoint
            // containing userinfo/fragment, or unknown fields that could hold credentials.
            if (config.values.all { it.isEmpty() }) config else validate(config)
        } catch (_: Exception) {
            throw DebugControlProtocol.Failure("config_storage_error")
        }
    }

    fun set(arguments: Map<String, Any?>): Map<String, String> = synchronized(LOCK) {
        val config = validate(arguments)
        val bytes = JSONObject(config).toString().toByteArray(Charsets.UTF_8)
        if (bytes.size > DebugControlProtocol.MAX_REQUEST_BYTES) {
            throw DebugControlProtocol.Failure("request_too_large")
        }
        val atomic = AtomicFile(file)
        var stream: java.io.FileOutputStream? = null
        try {
            stream = atomic.startWrite()
            stream.write(bytes)
            // finishWrite's framework implementation can swallow sync/rename failures.
            // Sync explicitly and verify the committed bytes before acknowledging success.
            stream.fd.sync()
            atomic.finishWrite(stream)
            stream = null
            if (get() != config) throw DebugControlProtocol.Failure("config_storage_error")
            config
        } catch (_: Exception) {
            if (stream != null) runCatching { atomic.failWrite(stream) }
            throw DebugControlProtocol.Failure("config_storage_error")
        }
    }

    companion object {
        private val LOCK = Any()

        fun validate(arguments: Map<String, Any?>): Map<String, String> {
            DebugControlProtocol.exactKeys(arguments, setOf("fullEndpointUrl", "model"))
            val endpoint = arguments["fullEndpointUrl"] as? String
                ?: throw DebugControlProtocol.Failure("invalid_config")
            val model = arguments["model"] as? String
                ?: throw DebugControlProtocol.Failure("invalid_config")
            val uri = try { URI(endpoint) } catch (_: Exception) {
                throw DebugControlProtocol.Failure("invalid_config")
            }
            if (uri.scheme != "https" || uri.host.isNullOrEmpty() || uri.rawUserInfo != null ||
                uri.rawFragment != null || model.isBlank()) {
                throw DebugControlProtocol.Failure("invalid_config")
            }
            return mapOf("fullEndpointUrl" to endpoint, "model" to model)
        }
    }
}
