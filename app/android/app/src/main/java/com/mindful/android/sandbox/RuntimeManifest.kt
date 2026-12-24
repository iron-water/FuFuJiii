package com.mindful.android.sandbox

import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject

internal data class RuntimeArchive(
    val asset: String,
    val sha256: String,
    val maxBytes: Long,
)

internal data class RuntimeBinary(
    val name: String,
    val sha256: String,
)

internal data class RuntimeManifest(
    val version: String,
    val abi: String,
    val minSdk: Int,
    val archives: List<RuntimeArchive>,
    val binaries: List<RuntimeBinary>,
    val packages: List<String>,
) {
    companion object {
        private val HASH = Regex("[0-9a-fA-F]{64}")
        private val VERSION = Regex("[A-Za-z0-9._-]{1,64}")
        private val BINARY = Regex("[A-Za-z0-9._-]{1,128}")
        private const val MAX_ARCHIVES = 4
        private const val MAX_BINARIES = 16
        private const val MAX_PACKAGES = 64
        private const val MAX_ARCHIVE_BYTES = 512L * 1024 * 1024

        fun parse(text: String): RuntimeManifest {
            val root = try {
                JSONObject(text)
            } catch (_: JSONException) {
                throw SandboxException("invalid_runtime_manifest")
            }
            requireKeys(root, setOf("schemaVersion", "version", "abi", "minSdk", "archives", "binaries", "packages"))
            if (root.getIntStrict("schemaVersion") != 1) throw SandboxException("invalid_runtime_manifest")
            val version = root.getString("version")
            require(VERSION.matches(version) && version != "." && version != "..") { "version" }
            val abi = root.getString("abi")
            if (abi != "arm64-v8a") throw SandboxException("unsupported_abi")
            val minSdk = root.getIntStrict("minSdk")
            require(minSdk in 26..1000) { "minSdk" }

            val archivesJson = root.getJSONArray("archives")
            require(archivesJson.length() in 1..MAX_ARCHIVES) { "archives" }
            val archives = (0 until archivesJson.length()).map { index ->
                val item = archivesJson.getJSONObject(index)
                requireKeys(item, setOf("asset", "sha256", "maxBytes"))
                val asset = item.getString("asset")
                require(safeAssetPath(asset)) { "asset" }
                val sha = item.getString("sha256")
                require(HASH.matches(sha)) { "archive sha256" }
                val maxBytes = item.getLongStrict("maxBytes")
                require(maxBytes in 1..MAX_ARCHIVE_BYTES) { "archive maxBytes" }
                RuntimeArchive(asset, sha.lowercase(), maxBytes)
            }

            val binariesJson = root.getJSONArray("binaries")
            require(binariesJson.length() in 2..MAX_BINARIES) { "binaries" }
            val seenBinaries = HashSet<String>()
            val binaries = (0 until binariesJson.length()).map { index ->
                val item = binariesJson.getJSONObject(index)
                requireKeys(item, setOf("name", "sha256"))
                val name = item.getString("name")
                require(BINARY.matches(name) && name != "." && name != "..") { "binary name" }
                require(seenBinaries.add(name)) { "duplicate binary" }
                val sha = item.getString("sha256")
                require(HASH.matches(sha)) { "binary sha256" }
                RuntimeBinary(name, sha.lowercase())
            }

            val packagesJson = root.getJSONArray("packages")
            require(packagesJson.length() in 1..MAX_PACKAGES) { "packages" }
            val packages = (0 until packagesJson.length()).map { index ->
                val value = packagesJson.getString(index)
                require(value.isNotEmpty() && value.length <= 128 && value.none { it == '\u0000' }) { "package" }
                value
            }

            return RuntimeManifest(version, abi, minSdk, archives, binaries, packages)
        }

        private fun safeAssetPath(value: String): Boolean {
            if (!value.startsWith("sandbox/") || value.startsWith("/") || value.length > 512) return false
            if (value.any { it == '\\' || it == '\u0000' || it == ':' }) return false
            val segments = value.split('/')
            return segments.isNotEmpty() && segments.none { it.isEmpty() || it == "." || it == ".." }
        }

        private fun requireKeys(value: JSONObject, expected: Set<String>) {
            val keys = value.keys()
            val actual = HashSet<String>()
            while (keys.hasNext()) actual.add(keys.next())
            if (actual != expected) throw SandboxException("invalid_runtime_manifest")
        }

        private fun JSONObject.getString(name: String): String =
            opt(name) as? String ?: throw SandboxException("invalid_runtime_manifest")

        private fun JSONObject.getIntStrict(name: String): Int =
            opt(name) as? Int ?: throw SandboxException("invalid_runtime_manifest")

        private fun JSONObject.getLongStrict(name: String): Long = when (val value = opt(name)) {
            is Int -> value.toLong()
            is Long -> value
            else -> throw SandboxException("invalid_runtime_manifest")
        }

        private fun JSONObject.getJSONArray(name: String): JSONArray =
            opt(name) as? JSONArray ?: throw SandboxException("invalid_runtime_manifest")

        private fun JSONObject.getJSONObject(name: String): JSONObject =
            opt(name) as? JSONObject ?: throw SandboxException("invalid_runtime_manifest")
    }
}
