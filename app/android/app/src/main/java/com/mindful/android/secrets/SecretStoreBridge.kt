package com.mindful.android.secrets

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import io.flutter.plugin.common.MethodCall
import io.flutter.plugin.common.MethodChannel
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/**
 * Device-bound secret storage for `fufujiii.secrets.v1`.
 *
 * Values are encrypted with an AES-256-GCM key that never leaves the Android
 * Keystore; only the ciphertext is kept in a private SharedPreferences file,
 * which is also excluded from backup and device transfer. If the Keystore key
 * becomes unusable (lock-screen reset, restore onto another device), the
 * ciphertext is dropped and the secret reads as absent instead of failing.
 */
class SecretStoreBridge(context: Context) : MethodChannel.MethodCallHandler {
    private val prefs = context.applicationContext
        .getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)

    override fun onMethodCall(call: MethodCall, result: MethodChannel.Result) {
        try {
            val name = call.argument<String>("name")
            if (name == null || name !in ALLOWED_NAMES) {
                result.error("invalid_argument", "unknown secret name", null)
                return
            }
            when (call.method) {
                "has" -> result.success(read(name) != null)
                "read" -> result.success(read(name))
                "write" -> {
                    val value = call.argument<String>("value")
                    if (value.isNullOrBlank() || value.length > MAX_VALUE_LENGTH ||
                        value.contains('\n') || value.contains('\r')
                    ) {
                        result.error("invalid_argument", "invalid secret value", null)
                        return
                    }
                    write(name, value)
                    result.success(true)
                }
                "delete" -> {
                    prefs.edit().remove(name).commit()
                    result.success(true)
                }
                else -> result.notImplemented()
            }
        } catch (e: Exception) {
            // Never echo the value or ciphertext back to Dart.
            result.error("secret_store_failed", e.javaClass.simpleName, null)
        }
    }

    private fun read(name: String): String? {
        val stored = prefs.getString(name, null) ?: return null
        return try {
            val bytes = Base64.decode(stored, Base64.NO_WRAP)
            if (bytes.size <= IV_LENGTH) throw IllegalStateException("corrupt")
            val cipher = Cipher.getInstance(TRANSFORMATION)
            cipher.init(
                Cipher.DECRYPT_MODE,
                existingKey() ?: throw IllegalStateException("missing key"),
                GCMParameterSpec(TAG_BITS, bytes, 0, IV_LENGTH),
            )
            String(cipher.doFinal(bytes, IV_LENGTH, bytes.size - IV_LENGTH), Charsets.UTF_8)
        } catch (e: Exception) {
            prefs.edit().remove(name).commit()
            null
        }
    }

    private fun write(name: String, value: String) {
        val cipher = Cipher.getInstance(TRANSFORMATION)
        cipher.init(Cipher.ENCRYPT_MODE, existingKey() ?: createKey())
        val iv = cipher.iv
        require(iv.size == IV_LENGTH) { "unexpected iv" }
        val sealed = iv + cipher.doFinal(value.toByteArray(Charsets.UTF_8))
        if (!prefs.edit().putString(name, Base64.encodeToString(sealed, Base64.NO_WRAP)).commit()) {
            throw IllegalStateException("persist failed")
        }
    }

    private fun existingKey(): SecretKey? {
        val keyStore = KeyStore.getInstance(KEYSTORE).apply { load(null) }
        return (keyStore.getEntry(KEY_ALIAS, null) as? KeyStore.SecretKeyEntry)?.secretKey
    }

    private fun createKey(): SecretKey {
        val generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, KEYSTORE)
        generator.init(
            KeyGenParameterSpec.Builder(
                KEY_ALIAS,
                KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT,
            )
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .setRandomizedEncryptionRequired(true)
                .build()
        )
        return generator.generateKey()
    }

    companion object {
        const val CHANNEL = "fufujiii.secrets.v1"
        private const val PREFS_NAME = "fufujiii_secrets_v1"
        private const val KEYSTORE = "AndroidKeyStore"
        private const val KEY_ALIAS = "fufujiii.secrets.v1.aes"
        private const val TRANSFORMATION = "AES/GCM/NoPadding"
        private const val IV_LENGTH = 12
        private const val TAG_BITS = 128
        private const val MAX_VALUE_LENGTH = 4096
        private val ALLOWED_NAMES = setOf("agentApiKey")
    }
}
