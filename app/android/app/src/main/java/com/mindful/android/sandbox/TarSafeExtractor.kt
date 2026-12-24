package com.mindful.android.sandbox

import java.io.FilterInputStream
import java.io.InputStream
import java.nio.charset.StandardCharsets
import java.nio.file.Files
import java.nio.file.LinkOption
import java.nio.file.Path
import java.nio.file.StandardOpenOption
import java.security.MessageDigest

/**
 * Strict POSIX ustar extractor. No PAX/GNU extensions and no installation scripts are executed.
 * The chmod callback exists so the host-free extractor can be unit tested on a JVM.
 */
internal class TarSafeExtractor(
    private val chmod: (Path, Int) -> Unit = { _, _ -> },
) {
    companion object {
        private const val BLOCK = 512
        private const val MAX_ENTRIES = 100_000
        private const val MAX_LINKS = 20_000
        private const val MAX_TOTAL_BYTES = 1024L * 1024 * 1024
        private const val MAX_FILE_BYTES = 256L * 1024 * 1024
        private const val MAX_PATH_BYTES = 4096
    }

    private var entries = 0
    private var links = 0
    private var totalBytes = 0L
    private lateinit var root: Path

    fun extract(input: InputStream, maxBytes: Long, destination: Path): String {
        require(maxBytes > 0)
        Files.createDirectories(destination)
        root = destination.toAbsolutePath().normalize()
        entries = 0
        links = 0
        totalBytes = 0
        val stream = CountingDigestStream(input, maxBytes)
        val header = ByteArray(BLOCK)
        var sawEnd = false
        while (true) {
            val read = readFully(stream, header, allowEofAtStart = true)
            if (read == 0) {
                if (!sawEnd) throw SandboxException("truncated_archive")
                break
            }
            if (read != BLOCK) throw SandboxException("truncated_archive")
            if (header.all { it.toInt() == 0 }) {
                if (sawEnd) break
                val second = readFully(stream, header, allowEofAtStart = false)
                if (second != BLOCK || !header.all { it.toInt() == 0 }) {
                    throw SandboxException("truncated_archive")
                }
                sawEnd = true
                break
            }
            if (entries++ >= MAX_ENTRIES) throw SandboxException("archive_too_many_entries")
            readEntry(stream, header)
        }
        // Drain trailing zero padding so the manifest hash covers the complete uncompressed tar.
        val drain = ByteArray(8192)
        while (stream.read(drain) >= 0) Unit
        return stream.hexDigest()
    }

    private fun readEntry(stream: InputStream, header: ByteArray) {
        if (!header.copyOfRange(257, 262).contentEquals("ustar".toByteArray(StandardCharsets.US_ASCII)) ||
            !header.copyOfRange(263, 265).contentEquals("00".toByteArray(StandardCharsets.US_ASCII))
        ) {
            throw SandboxException("unsupported_tar_header")
        }
        verifyChecksum(header)
        val type = header[156].toInt().toChar()
        if (type !in charArrayOf('\u0000', '0', '5', '7', '1', '2')) {
            throw SandboxException("unsupported_tar_entry")
        }
        val size = parseOctal(header, 124, 12)
        val mode = (parseOctal(header, 100, 8) and 0xfff).toInt()
        val name = field(header, 0, 100)
        val prefix = field(header, 345, 155)
        val rawPath = if (prefix.isEmpty()) name else "$prefix/$name"
        val segments = archiveSegments(rawPath)
        val isDirectory = type == '5'
        if (isDirectory) {
            if (size != 0L) throw SandboxException("invalid_tar_entry")
            ensureDirectory(segments, mode)
            return
        }
        if (type == '1' || type == '2') {
            if (size != 0L) throw SandboxException("invalid_tar_entry")
            if (links++ >= MAX_LINKS) throw SandboxException("archive_too_many_links")
            val linkField = field(header, 157, 100)
            if (type == '2') createSymlink(segments, linkField) else createHardlink(segments, linkField)
            return
        }
        if (size > MAX_FILE_BYTES) throw SandboxException("archive_entry_too_large")
        if (size > MAX_TOTAL_BYTES - totalBytes) throw SandboxException("archive_too_large")
        if (size > Int.MAX_VALUE) throw SandboxException("archive_entry_too_large")
        totalBytes += size
        writeFile(stream, segments, mode, size.toInt())
    }

    private fun writeFile(stream: InputStream, segments: List<String>, mode: Int, size: Int) {
        val path = safeLeaf(segments)
        if (Files.exists(path, LinkOption.NOFOLLOW_LINKS)) {
            if (Files.isSymbolicLink(path) || Files.isDirectory(path, LinkOption.NOFOLLOW_LINKS)) {
                throw SandboxException("unsafe_archive_path")
            }
        }
        Files.newOutputStream(
            path,
            StandardOpenOption.CREATE,
            StandardOpenOption.TRUNCATE_EXISTING,
            StandardOpenOption.WRITE,
        ).use { output ->
            val buffer = ByteArray(64 * 1024)
            var remaining = size
            while (remaining > 0) {
                val read = stream.read(buffer, 0, minOf(buffer.size, remaining))
                if (read < 0) throw SandboxException("truncated_archive")
                if (read == 0) continue
                output.write(buffer, 0, read)
                remaining -= read
            }
            output.flush()
        }
        chmod(path, mode)
        skipPadding(stream, size)
    }

    private fun ensureDirectory(segments: List<String>, mode: Int) {
        val path = safePath(segments)
        if (Files.exists(path, LinkOption.NOFOLLOW_LINKS)) {
            if (Files.isSymbolicLink(path) || !Files.isDirectory(path, LinkOption.NOFOLLOW_LINKS)) {
                throw SandboxException("unsafe_archive_path")
            }
        } else {
            Files.createDirectory(path)
        }
        chmod(path, mode)
    }

    private fun createSymlink(segments: List<String>, rawTarget: String) {
        if (rawTarget.isEmpty() || rawTarget.length > MAX_PATH_BYTES || rawTarget.any { it == '\\' || it == '\u0000' }) {
            throw SandboxException("unsafe_archive_link")
        }
        val linkPath = safeLeaf(segments)
        if (Files.exists(linkPath, LinkOption.NOFOLLOW_LINKS)) throw SandboxException("unsafe_archive_path")
        val parent = segments.dropLast(1)
        val target = normalizeLinkTarget(parent, rawTarget)
        val relative = relativePath(parent, target)
        if (relative.isEmpty()) throw SandboxException("unsafe_archive_link")
        Files.createSymbolicLink(linkPath, java.nio.file.Paths.get(relative))
    }

    private fun createHardlink(segments: List<String>, rawTarget: String) {
        val targetSegments = archiveSegments(rawTarget.removePrefix("/"))
        val target = safeLeaf(targetSegments)
        if (!Files.isRegularFile(target, LinkOption.NOFOLLOW_LINKS) || Files.isSymbolicLink(target)) {
            throw SandboxException("unsafe_archive_link")
        }
        val linkPath = safeLeaf(segments)
        if (Files.exists(linkPath, LinkOption.NOFOLLOW_LINKS)) throw SandboxException("unsafe_archive_path")
        Files.createLink(linkPath, target)
    }

    private fun safeLeaf(segments: List<String>): Path {
        if (segments.isEmpty()) throw SandboxException("unsafe_archive_path")
        val parent = safePath(segments.dropLast(1))
        val leaf = parent.resolve(segments.last())
        if (leaf.normalize() != leaf || !leaf.startsWith(root)) throw SandboxException("unsafe_archive_path")
        return leaf
    }

    private fun safePath(segments: List<String>): Path {
        var current = root
        for (segment in segments) {
            current = current.resolve(segment)
            if (Files.exists(current, LinkOption.NOFOLLOW_LINKS)) {
                if (Files.isSymbolicLink(current) || !Files.isDirectory(current, LinkOption.NOFOLLOW_LINKS)) {
                    throw SandboxException("unsafe_archive_path")
                }
            } else {
                Files.createDirectory(current)
            }
        }
        if (!current.normalize().startsWith(root) || current.normalize() != current) {
            throw SandboxException("unsafe_archive_path")
        }
        return current
    }

    private fun archiveSegments(raw: String): List<String> {
        if (raw.isEmpty() || raw.length > MAX_PATH_BYTES || raw.startsWith('/') ||
            raw.any { it == '\\' || it == '\u0000' }
        ) {
            throw SandboxException("unsafe_archive_path")
        }
        val result = ArrayList<String>()
        for (segment in raw.split('/')) {
            if (segment.isEmpty() || segment == ".") continue
            if (segment == "..") throw SandboxException("unsafe_archive_path")
            if (segment.length > 255) throw SandboxException("unsafe_archive_path")
            result.add(segment)
        }
        if (result.isEmpty()) throw SandboxException("unsafe_archive_path")
        return result
    }

    /** Resolves a guest link target lexically. Absolute and above-root targets are clamped at guest root. */
    private fun normalizeLinkTarget(linkParent: List<String>, rawTarget: String): List<String> {
        val target = ArrayList<String>()
        if (!rawTarget.startsWith('/')) target.addAll(linkParent)
        for (segment in rawTarget.split('/')) {
            when (segment) {
                "", "." -> Unit
                ".." -> if (target.isNotEmpty()) target.removeAt(target.size - 1)
                else -> {
                    if (segment.length > 255) throw SandboxException("unsafe_archive_link")
                    target.add(segment)
                }
            }
        }
        return target
    }

    private fun relativePath(from: List<String>, to: List<String>): String {
        var common = 0
        while (common < from.size && common < to.size && from[common] == to[common]) common++
        val parts = ArrayList<String>()
        repeat(from.size - common) { parts.add("..") }
        parts.addAll(to.subList(common, to.size))
        return parts.joinToString("/")
    }

    private fun verifyChecksum(header: ByteArray) {
        val expected = parseOctal(header, 148, 8)
        var sum = 0L
        for (i in header.indices) {
            sum += if (i in 148..155) 0x20 else header[i].toInt() and 0xff
        }
        if (sum != expected) throw SandboxException("invalid_tar_checksum")
    }

    private fun parseOctal(header: ByteArray, offset: Int, length: Int): Long {
        var value = 0L
        var digits = 0
        for (i in offset until offset + length) {
            val b = header[i].toInt() and 0xff
            if (b == 0 || b == 0x20) continue
            if (b !in 0x30..0x37) throw SandboxException("invalid_tar_header")
            value = Math.addExact(Math.multiplyExact(value, 8L), (b - 0x30).toLong())
            digits++
            if (digits > 11) throw SandboxException("invalid_tar_header")
        }
        return value
    }

    private fun field(header: ByteArray, offset: Int, length: Int): String {
        var end = offset
        while (end < offset + length && header[end].toInt() != 0) end++
        if (end < offset + length && header.copyOfRange(end, offset + length).any { it.toInt() != 0 }) {
            throw SandboxException("invalid_tar_header")
        }
        return String(header, offset, end - offset, StandardCharsets.ISO_8859_1)
    }

    private fun skipPadding(stream: InputStream, size: Int) {
        val padding = (BLOCK - size % BLOCK) % BLOCK
        if (padding == 0) return
        val buffer = ByteArray(padding)
        if (readFully(stream, buffer, allowEofAtStart = false) != padding) {
            throw SandboxException("truncated_archive")
        }
    }

    private fun readFully(stream: InputStream, buffer: ByteArray, allowEofAtStart: Boolean): Int {
        var offset = 0
        while (offset < buffer.size) {
            val read = stream.read(buffer, offset, buffer.size - offset)
            if (read < 0) {
                if (offset == 0 && allowEofAtStart) return 0
                throw SandboxException("truncated_archive")
            }
            if (read == 0) continue
            offset += read
        }
        return offset
    }

    private class CountingDigestStream(
        input: InputStream,
        private val maxBytes: Long,
    ) : FilterInputStream(input) {
        private val digest = MessageDigest.getInstance("SHA-256")
        private var count = 0L

        override fun read(): Int {
            val value = super.read()
            if (value >= 0) record(value.toByte())
            return value
        }

        override fun read(buffer: ByteArray, offset: Int, length: Int): Int {
            val read = super.read(buffer, offset, length)
            if (read > 0) {
                record(buffer, offset, read)
            }
            return read
        }

        private fun record(value: Byte) {
            count++
            if (count > maxBytes) throw SandboxException("archive_too_large")
            digest.update(value)
        }

        private fun record(buffer: ByteArray, offset: Int, length: Int) {
            count += length
            if (count > maxBytes) throw SandboxException("archive_too_large")
            digest.update(buffer, offset, length)
        }

        fun hexDigest(): String = digest.digest().joinToString("") { "%02x".format(it.toInt() and 0xff) }
    }
}
