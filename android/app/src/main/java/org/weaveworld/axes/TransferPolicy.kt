package org.weaveworld.axes

import android.database.sqlite.SQLiteFullException
import android.system.ErrnoException
import android.system.OsConstants
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.flow.MutableStateFlow
import java.io.Closeable
import java.io.File
import java.io.IOException

class TransferSpaceException(message: String, val critical: Boolean = false) : IOException(message)

class TransferPolicy(val maximumTransfers: Int = 3, val minimumFreeBytes: Long = 1L shl 30,
    val maximumSnapshotBytes: Long = 16L shl 30) {
    // Acquire the transfer permit before the repository mutex; the reverse order can block transfer completion.
    val slots = Semaphore(maximumTransfers)
    val progress = MutableStateFlow<TransferProgress?>(null)
    val calls: MutableSet<okhttp3.Call> = java.util.concurrent.ConcurrentHashMap.newKeySet()
    // A single reservation total conservatively covers writes to both private and shared storage.
    private var reserved = 0L
    private val snapshots = mutableMapOf<File, Long>()
    private var snapshotBytes = 0L

    @Synchronized fun registerSnapshots(directory: File) {
        snapshots.keys.filter { it.parentFile == directory }.toList().forEach(::forgetSnapshot)
        // Existing payloads can exceed the new limit; only new snapshots are checked against the limit.
        directory.listFiles().orEmpty().filter { it.isFile && it.extension.isEmpty() }.forEach {
            snapshots[it] = it.length(); snapshotBytes += it.length()
        }
    }

    @Synchronized fun reserveSnapshot(file: File, bytes: Long) {
        if (bytes > maximumSnapshotBytes - snapshotBytes) throw TransferSpaceException(
            "Upload staging limit reached (${maximumSnapshotBytes / 1048576} MiB). Existing pending files are retained.")
        snapshots[file] = bytes; snapshotBytes += bytes
    }

    @Synchronized fun deleteSnapshot(file: File) {
        check(!file.exists() || file.delete()) { "Cannot remove confirmed upload snapshot" }
        forgetSnapshot(file)
    }

    @Synchronized fun forgetSnapshot(file: File) { snapshotBytes -= snapshots.remove(file) ?: 0 }

    @Synchronized fun reserveDisk(file: File, bytes: Long): Closeable =
        reserveSpace((if (file.exists()) file else file.parentFile!!).usableSpace, bytes)

    @Synchronized fun reserveSpace(free: Long, bytes: Long): Closeable {
        checkSpace(free, Math.addExact(bytes.coerceAtLeast(0), reserved))
        reserved += bytes.coerceAtLeast(0)
        return Closeable { synchronized(this) { reserved -= bytes.coerceAtLeast(0) } }
    }

    fun checkSpace(free: Long, bytes: Long = 0) {
        if (free < minimumFreeBytes || bytes > free - minimumFreeBytes) throw TransferSpaceException(
            "Insufficient disk space: need ${bytes / 1048576} MiB plus a ${minimumFreeBytes / 1048576} MiB reserve; " +
                "${free / 1048576} MiB is free. Pending work is retained.", free < minimumFreeBytes)
    }

    companion object {
        val ignoredPath = Regex("(?:^|/)[^/]*\\.ffs_(?:db|lock|tmp)(?:/|$)", RegexOption.IGNORE_CASE)
        fun isDiskFull(error: Throwable): Boolean = generateSequence(error) { it.cause }.any {
            it is SQLiteFullException || it is TransferSpaceException && it.critical ||
                it is ErrnoException && it.errno == OsConstants.ENOSPC
        }
    }
}

data class TransferProgress(val path: String, val bytes: Long, val total: Long)
