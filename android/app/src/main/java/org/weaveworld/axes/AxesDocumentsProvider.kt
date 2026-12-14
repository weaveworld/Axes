package org.weaveworld.axes

import android.database.Cursor
import android.database.MatrixCursor
import android.os.Bundle
import android.os.CancellationSignal
import android.os.Handler
import android.os.HandlerThread
import android.os.ParcelFileDescriptor
import android.os.ProxyFileDescriptorCallback
import android.os.storage.StorageManager
import android.provider.DocumentsContract
import android.provider.DocumentsContract.Document as AndroidDocument
import android.provider.DocumentsContract.Root
import android.provider.DocumentsProvider
import android.webkit.MimeTypeMap
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import java.io.File
import java.io.FileNotFoundException
import java.io.RandomAccessFile
import java.util.concurrent.ConcurrentHashMap

class AxesDocumentsProvider : DocumentsProvider() {
    private val repository get() = (context!!.applicationContext as AxesApplication).repository
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val loading = ConcurrentHashMap.newKeySet<String>()
    private val failures = ConcurrentHashMap<String, Pair<Long, String>>()
    private val io by lazy { Handler(HandlerThread("Axes file access").apply { start() }.looper) }
    override fun onCreate() = true

    override fun queryRoots(projection: Array<out String>?): Cursor = runBlocking(Dispatchers.IO) {
        MatrixCursor(projection ?: ROOT_COLUMNS).apply {
            repository.dao.connections().forEach { connection ->
                addRow(columnNames.map { column -> when (column) {
                    Root.COLUMN_ROOT_ID -> connection.id
                    Root.COLUMN_DOCUMENT_ID -> "root:${connection.id}"
                    Root.COLUMN_TITLE -> connection.name
                    Root.COLUMN_SUMMARY -> "Axes · ${if (connection.paused) "Paused" else "WebDAV"}"
                    Root.COLUMN_FLAGS -> Root.FLAG_SUPPORTS_CREATE or Root.FLAG_SUPPORTS_IS_CHILD
                    Root.COLUMN_ICON -> R.drawable.axes_earth
                    Root.COLUMN_MIME_TYPES -> "*/*"
                    else -> null
                } }.toTypedArray<Any?>())
            }
        }
    }

    override fun queryDocument(documentId: String, projection: Array<out String>?): Cursor = runBlocking(Dispatchers.IO) {
        MatrixCursor(projection ?: DOCUMENT_COLUMNS).apply { append(documentId) }
    }

    override fun queryChildDocuments(parentDocumentId: String, projection: Array<out String>?, sortOrder: String?): Cursor = runBlocking(Dispatchers.IO) {
        val connectionId: String
        val path: String
        if (parentDocumentId.startsWith("root:")) { connectionId = parentDocumentId.removePrefix("root:"); path = "" }
        else {
            val parent = repository.dao.document(parentDocumentId) ?: throw FileNotFoundException()
            connectionId = parent.connectionId; path = parent.path
        }
        MatrixCursor(projection ?: DOCUMENT_COLUMNS).apply {
            repository.dao.children(connectionId, if (path.isEmpty()) "" else "$path/")
                .filter { it.remote || it.cached || it.dirty || it.directory }
                .sortedWith(compareBy<Document> { !it.directory }.thenBy { it.name.lowercase() }).forEach { append(it.id) }
            setNotificationUri(context!!.contentResolver,
                DocumentsContract.buildChildDocumentsUri("${context!!.packageName}.documents", parentDocumentId))
            if (repository.dao.collection(connectionId, path) == null && repository.dao.connection(connectionId)?.paused == false) {
                val failure = failures[parentDocumentId]?.takeIf { android.os.SystemClock.elapsedRealtime() - it.first < 30_000 }
                extras = Bundle().apply {
                    if (failure != null) putString(DocumentsContract.EXTRA_ERROR, failure.second)
                    else putBoolean(DocumentsContract.EXTRA_LOADING, true)
                }
                if (failure == null && loading.add(parentDocumentId)) scope.launch {
                    try { repository.refresh(connectionId, path); failures.remove(parentDocumentId) } catch (e: Exception) {
                        failures[parentDocumentId] = android.os.SystemClock.elapsedRealtime() to (e.message ?: "Cannot load folder")
                        repository.dao.put(Event(connectionId = connectionId, message = e.message ?: "Cannot load folder", error = true))
                    } finally {
                        loading.remove(parentDocumentId)
                        context!!.contentResolver.notifyChange(DocumentsContract.buildChildDocumentsUri(
                            "${context!!.packageName}.documents", parentDocumentId), null)
                    }
                }
            }
        }
    }

    private fun MatrixCursor.append(id: String) {
        if (id.startsWith("root:")) {
            val connection = repository.dao.connection(id.removePrefix("root:")) ?: throw FileNotFoundException()
            addRow(columnNames.map { column -> when (column) {
                AndroidDocument.COLUMN_DOCUMENT_ID -> id
                AndroidDocument.COLUMN_DISPLAY_NAME -> connection.name
                AndroidDocument.COLUMN_MIME_TYPE -> AndroidDocument.MIME_TYPE_DIR
                AndroidDocument.COLUMN_FLAGS -> AndroidDocument.FLAG_DIR_SUPPORTS_CREATE
                else -> null
            } }.toTypedArray<Any?>())
        } else {
            val document = repository.dao.document(id) ?: throw FileNotFoundException()
            addRow(columnNames.map { column -> when (column) {
                AndroidDocument.COLUMN_DOCUMENT_ID -> id
                AndroidDocument.COLUMN_DISPLAY_NAME -> document.name
                AndroidDocument.COLUMN_MIME_TYPE -> mimeType(document)
                AndroidDocument.COLUMN_SIZE -> document.size.takeIf { it >= 0 }
                AndroidDocument.COLUMN_LAST_MODIFIED -> document.modified
                AndroidDocument.COLUMN_FLAGS -> if (document.directory) AndroidDocument.FLAG_DIR_SUPPORTS_CREATE else
                    AndroidDocument.FLAG_SUPPORTS_WRITE or AndroidDocument.FLAG_SUPPORTS_DELETE or AndroidDocument.FLAG_SUPPORTS_RENAME
                AndroidDocument.COLUMN_SUMMARY -> when {
                    document.dirty -> "Waiting to upload"
                    document.pinned && document.directory -> "Kept offline"
                    document.pinned && document.cached && !document.stale -> "Available offline"
                    document.pinned -> "Waiting for offline copy"
                    document.cached -> "Cached"
                    else -> "Online"
                }
                else -> null
            } }.toTypedArray<Any?>())
        }
    }

    override fun openDocument(documentId: String, mode: String, signal: CancellationSignal?): ParcelFileDescriptor {
        signal?.throwIfCanceled()
        if ('w' in mode) {
            val flags = ParcelFileDescriptor.parseMode(mode)
            val lease = runBlocking { repository.beginEdit(documentId, flags and ParcelFileDescriptor.MODE_TRUNCATE != 0) }
            try {
                return ParcelFileDescriptor.open(lease.file, flags, io) { error ->
                    scope.launch {
                        try { repository.finishEdit(lease, failed = error != null) } catch (e: Exception) {
                            repository.dao.document(documentId)?.let {
                                repository.dao.put(Event(connectionId = it.connectionId,
                                    message = "Edit retained for recovery: ${error?.message ?: e.message}", error = true))
                            }
                        }
                    }
                }
            } catch (e: Exception) {
                runBlocking { repository.finishEdit(lease, failed = true) }
                throw e
            }
        }
        // Size and reads must refer to one open file, including offline fallback and discarded edits.
        val file = lazy {
            signal?.throwIfCanceled()
            RandomAccessFile(runBlocking { repository.cachedFile(documentId) }, "r")
        }
        return context!!.getSystemService(StorageManager::class.java).openProxyFileDescriptor(
            ParcelFileDescriptor.MODE_READ_ONLY, object : ProxyFileDescriptorCallback() {
                override fun onGetSize(): Long = file.value.length()
                override fun onRead(offset: Long, size: Int, data: ByteArray): Int {
                    signal?.throwIfCanceled()
                    file.value.seek(offset)
                    return file.value.read(data, 0, size).coerceAtLeast(0)
                }
                override fun onRelease() { if (file.isInitialized()) file.value.close() }
            }, io)
    }

    override fun createDocument(parentDocumentId: String, mimeType: String, displayName: String): String = runBlocking {
        val parent = kotlinx.coroutines.withContext(Dispatchers.IO) {
            if (parentDocumentId.startsWith("root:")) parentDocumentId.removePrefix("root:") to ""
            else repository.dao.document(parentDocumentId)?.let { it.connectionId to it.path } ?: throw FileNotFoundException()
        }
        if (mimeType == AndroidDocument.MIME_TYPE_DIR) {
            repository.createFolder(parent.first, parent.second, displayName)
            kotlinx.coroutines.withContext(Dispatchers.IO) {
                repository.dao.documentAt(parent.first, if (parent.second.isEmpty()) displayName else "${parent.second}/$displayName")!!.id
            }
        } else {
            val empty = File.createTempFile("new", ".upload", context!!.cacheDir)
            try { repository.importFile(parent.first, parent.second, displayName, empty) } finally { empty.delete() }
        }
    }

    override fun deleteDocument(documentId: String) { runBlocking { repository.delete(documentId) } }
    override fun renameDocument(documentId: String, displayName: String): String {
        runBlocking { repository.rename(documentId, displayName) }
        return documentId
    }

    override fun isChildDocument(parentDocumentId: String, documentId: String): Boolean = runBlocking(Dispatchers.IO) {
        val document = repository.dao.document(documentId) ?: return@runBlocking false
        if (parentDocumentId.startsWith("root:")) document.connectionId == parentDocumentId.removePrefix("root:")
        else repository.dao.document(parentDocumentId)?.let {
            it.connectionId == document.connectionId && document.path.startsWith("${it.path}/")
        } ?: false
    }

    override fun findDocumentPath(parentDocumentId: String?, childDocumentId: String): DocumentsContract.Path = runBlocking(Dispatchers.IO) {
        val document = repository.dao.document(childDocumentId)
        val connectionId = if (childDocumentId.startsWith("root:")) childDocumentId.removePrefix("root:")
            else document?.connectionId ?: throw FileNotFoundException()
        if (repository.dao.connection(connectionId) == null) throw FileNotFoundException()
        val ids = mutableListOf("root:$connectionId")
        if (document != null) {
            var path = ""
            for (segment in document.path.split('/')) {
                path = if (path.isEmpty()) segment else "$path/$segment"
                ids.add(repository.dao.documentAt(connectionId, path)?.id ?: throw FileNotFoundException())
            }
        }
        val offset = if (parentDocumentId == null) 0 else ids.indexOf(parentDocumentId)
        if (offset < 0) throw FileNotFoundException()
        DocumentsContract.Path(connectionId.takeIf { parentDocumentId == null }, ids.drop(offset))
    }

    companion object {
        private val ROOT_COLUMNS = arrayOf(Root.COLUMN_ROOT_ID, Root.COLUMN_DOCUMENT_ID, Root.COLUMN_TITLE,
            Root.COLUMN_SUMMARY, Root.COLUMN_FLAGS, Root.COLUMN_ICON, Root.COLUMN_MIME_TYPES)
        private val DOCUMENT_COLUMNS = arrayOf(AndroidDocument.COLUMN_DOCUMENT_ID, AndroidDocument.COLUMN_DISPLAY_NAME,
            AndroidDocument.COLUMN_MIME_TYPE, AndroidDocument.COLUMN_FLAGS, AndroidDocument.COLUMN_SIZE,
            AndroidDocument.COLUMN_LAST_MODIFIED, AndroidDocument.COLUMN_SUMMARY)
    }
}

fun mimeType(document: Document): String = if (document.directory) AndroidDocument.MIME_TYPE_DIR
    else MimeTypeMap.getSingleton().getMimeTypeFromExtension(document.name.substringAfterLast('.', "").lowercase()) ?: "application/octet-stream"
