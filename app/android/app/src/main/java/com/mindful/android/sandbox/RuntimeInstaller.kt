package com.mindful.android.sandbox

import android.content.Context
import android.os.StatFs
import android.system.Os
import java.io.File
import java.io.FileOutputStream
import java.io.InputStream
import java.nio.ByteBuffer
import java.nio.charset.CodingErrorAction
import java.nio.charset.StandardCharsets
import java.nio.file.Files
import java.nio.file.LinkOption
import java.security.MessageDigest
import java.util.UUID
import java.util.zip.GZIPInputStream

internal class RuntimeInstaller(private val context: Context, private val runtimeDir: File) {
    private val nativeDir = File(context.applicationInfo.nativeLibraryDir)

    fun manifest(): RuntimeManifest {
        val bytes = context.assets.open("sandbox/runtime.json").use { input ->
            val buffer = ByteArray(65537)
            var size = 0
            while (size < buffer.size) {
                val n = input.read(buffer, size, buffer.size - size)
                if (n < 0) break
                if (n > 0) size += n
            }
            if (size > 65536) throw SandboxException("invalid_runtime_manifest")
            buffer.copyOf(size)
        }
        val text = StandardCharsets.UTF_8.newDecoder()
            .onMalformedInput(CodingErrorAction.REPORT).onUnmappableCharacter(CodingErrorAction.REPORT)
            .decode(ByteBuffer.wrap(bytes)).toString()
        return try { RuntimeManifest.parse(text) } catch (e: SandboxException) { throw e }
        catch (_: Exception) { throw SandboxException("invalid_runtime_manifest") }
    }

    fun install(manifest: RuntimeManifest): File {
        if (!runtimeDir.mkdirs() && !runtimeDir.isDirectory) throw SandboxException("storage_error")
        verifyBinaries(manifest)
        val fingerprint = manifestFingerprint(manifest)
        val destination = File(runtimeDir, manifest.version)
        val marker = File(destination, ".complete")
        val rootfs = File(destination, "rootfs")
        if (marker.isFile && marker.length() <= 128 && marker.readText() == fingerprint && rootfs.isDirectory) {
            return rootfs
        }
        // Never replace a published version in-place (even if its manifest was repackaged).
        if (destination.exists()) throw SandboxException("runtime_version_conflict")
        val budget = manifest.archives.sumOf { it.maxBytes }
        if (budget > 1024L * 1024 * 1024) throw SandboxException("runtime_too_large")
        if (StatFs(runtimeDir.absolutePath).availableBytes < budget + 32L * 1024 * 1024) {
            throw SandboxException("insufficient_storage")
        }
        val staging = File(runtimeDir, ".staging-${UUID.randomUUID()}")
        if (!staging.mkdir()) throw SandboxException("storage_error")
        try {
            val stagingRoot = File(staging, "rootfs")
            if (!stagingRoot.mkdir()) throw SandboxException("storage_error")
            for (archive in manifest.archives) {
                // SHA is over the distributed tar.gz bytes, verified BEFORE extraction.
                val actual = context.assets.open(archive.asset).use { sha256(it, MAX_COMPRESSED_BYTES) }
                if (actual != archive.sha256) throw SandboxException("archive_hash_mismatch")
                context.assets.open(archive.asset).use { compressed ->
                    GZIPInputStream(compressed.buffered()).use { tar ->
                        TarSafeExtractor { path, mode -> Os.chmod(path.toString(), mode and 0x1ff) }
                            .extract(tar, archive.maxBytes, stagingRoot.toPath())
                    }
                }
            }
            FileOutputStream(File(staging, ".complete")).use {
                it.write(fingerprint.toByteArray(StandardCharsets.US_ASCII))
                it.fd.sync()
            }
            if (!staging.renameTo(destination)) throw SandboxException("runtime_publish_failed")
            return File(destination, "rootfs")
        } finally {
            if (staging.exists()) deleteStaging(staging)
        }
    }

    fun verifyBinaries(manifest: RuntimeManifest) {
        val names = manifest.binaries.map { it.name }.toSet()
        if (!names.containsAll(setOf("libproot.so", "libproot-loader.so"))) {
            throw SandboxException("missing_runtime_binary_manifest")
        }
        for (binary in manifest.binaries) {
            val file = File(nativeDir, binary.name)
            if (!file.isFile) throw SandboxException("missing_runtime_binary")
            val actual = file.inputStream().use { sha256(it, MAX_COMPRESSED_BYTES) }
            if (actual != binary.sha256) throw SandboxException("binary_hash_mismatch")
        }
        // Built from this app's C source, intentionally not pinned in runtime.json.
        if (!File(nativeDir, "libfufujiii_sandbox_exec.so").isFile) throw SandboxException("missing_launcher")
    }

    private fun manifestFingerprint(manifest: RuntimeManifest): String {
        val digest = MessageDigest.getInstance("SHA-256")
        (listOf(manifest.version, manifest.abi, manifest.minSdk.toString()) +
            manifest.archives.flatMap { listOf(it.asset, it.sha256, it.maxBytes.toString()) } +
            manifest.binaries.flatMap { listOf(it.name, it.sha256) } + manifest.packages).forEach {
            val bytes = it.toByteArray(StandardCharsets.UTF_8)
            digest.update(ByteBuffer.allocate(4).putInt(bytes.size).array())
            digest.update(bytes)
        }
        return digest.digest().joinToString("") { "%02x".format(it.toInt() and 255) }
    }

    private fun deleteStaging(file: File) {
        // Do not follow guest symlinks while removing only this call's unpublished staging tree.
        if (!Files.isSymbolicLink(file.toPath()) && Files.isDirectory(file.toPath(), LinkOption.NOFOLLOW_LINKS)) {
            file.listFiles()?.forEach { deleteStaging(it) }
        }
        file.delete()
    }

    private fun sha256(input: InputStream, maxBytes: Long): String {
        val digest = MessageDigest.getInstance("SHA-256")
        val buffer = ByteArray(65536)
        var total = 0L
        while (true) {
            val n = input.read(buffer)
            if (n < 0) break
            total += n
            if (total > maxBytes) throw SandboxException("asset_too_large")
            digest.update(buffer, 0, n)
        }
        return digest.digest().joinToString("") { "%02x".format(it.toInt() and 255) }
    }

    companion object { private const val MAX_COMPRESSED_BYTES = 512L * 1024 * 1024 }
}
