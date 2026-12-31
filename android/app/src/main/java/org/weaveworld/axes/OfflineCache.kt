package org.weaveworld.axes

import android.content.Context
import android.net.Uri
import android.os.ParcelFileDescriptor
import android.os.Build
import android.os.Environment
import android.content.pm.PackageManager
import android.provider.DocumentsContract
import android.util.AtomicFile
import android.system.Os
import org.json.JSONObject
import java.io.File
import java.io.FileNotFoundException
import java.io.InputStream
import java.security.MessageDigest

/** A cache entry can live privately or in the user-selected, shared offline folder. */
class CachedContent(private val context: Context, val uri: Uri) {
    val canSetModified: Boolean get() = uri.scheme == "file" || hasSharedDateAccess(context)
    fun open(): ParcelFileDescriptor = context.contentResolver.openFileDescriptor(uri, "r")
        ?: throw FileNotFoundException(uri.toString())
    fun inputStream(): InputStream = context.contentResolver.openInputStream(uri)
        ?: throw FileNotFoundException(uri.toString())
    fun exists(): Boolean {
        if (uri.scheme == "file") return File(uri.path!!).exists()
        // The local provider can reject a missing tree child before open() with an ancestry-check error.
        // Walk from the granted root instead, so missing files/parents are cache misses and revoked grants still fail.
        var parent = DocumentsContract.getTreeDocumentId(uri)
        for (part in DocumentsContract.getDocumentId(uri).removePrefix("$parent/").split('/')) {
            val id = "$parent/$part"
            var found = false
            context.contentResolver.query(DocumentsContract.buildChildDocumentsUriUsingTree(uri, parent),
                arrayOf(DocumentsContract.Document.COLUMN_DOCUMENT_ID), null, null, null)!!.use {
                while (it.moveToNext()) if (it.getString(0) == id) { found = true; break }
            }
            if (!found) return false
            parent = id
        }
        return true
    }
    fun length(): Long = open().use { it.statSize }
    fun modified(): Long = if (uri.scheme == "file") File(uri.path!!).lastModified() else
        context.contentResolver.query(uri, arrayOf(DocumentsContract.Document.COLUMN_LAST_MODIFIED), null, null, null)!!.use {
            if (it.moveToFirst() && !it.isNull(0)) it.getLong(0) else 0
        }

    fun repairModified(modified: Long, hash: String, expectedModified: Long? = null): Boolean {
        if (expectedModified != null && this.modified() / 1000 != expectedModified / 1000) return false
        if (modified <= 0 || this.modified() == modified) return true
        if (!canSetModified) return false
        context.contentResolver.openFileDescriptor(uri, "rw")!!.use { descriptor ->
            // Hash and update the same open file, even if its pathname is replaced by another app.
            val file = File("/proc/self/fd/${descriptor.fd}")
            val before = file.lastModified()
            val length = Os.fstat(descriptor.fileDescriptor).st_size
            val digest = MessageDigest.getInstance("SHA-256")
            val buffer = ByteArray(64 * 1024)
            var offset = 0L
            while (true) {
                val count = Os.pread(descriptor.fileDescriptor, buffer, 0, buffer.size, offset)
                if (count <= 0) break
                digest.update(buffer, 0, count); offset += count
            }
            if (digest.digest().joinToString("") { "%02x".format(it) } != hash || file.lastModified() != before ||
                Os.fstat(descriptor.fileDescriptor).st_size != length) return false
            check(file.setLastModified(modified)) { "Storage cannot preserve the file's modification date" }
        }
        return true
    }

    companion object {
        fun hasSharedDateAccess(context: Context): Boolean = if (Build.VERSION.SDK_INT >= 30)
            Environment.isExternalStorageManager() else
            context.checkSelfPermission(android.Manifest.permission.WRITE_EXTERNAL_STORAGE) == PackageManager.PERMISSION_GRANTED
    }

    fun copyTo(destination: File, overwrite: Boolean = false): File {
        check(overwrite || !destination.exists()) { "Destination already exists" }
        inputStream().use { input -> destination.outputStream().use(input::copyTo) }
        val modified = modified()
        if (modified > 0) check(destination.setLastModified(modified)) { "Cannot preserve copied file date" }
        return destination
    }
}

data class OfflineEntry(val path: String, val directory: Boolean, val uri: Uri)

/** Private metadata owns only the files Axes created. Unknown files in the chosen folder are never overwritten. */
class OfflineCache(private val context: Context) {
    var transfers: TransferPolicy = TransferPolicy()
    val privateDirectory = File(context.filesDir, "content").apply { mkdirs() }
    private val record = AtomicFile(File(context.filesDir, "offline.json"))
    private val state = try { JSONObject(record.openRead().use { it.readBytes().toString(Charsets.UTF_8) }) }
        catch (_: FileNotFoundException) { JSONObject().put("connections", JSONObject()).put("files", JSONObject()) }
    private val files get() = state.getJSONObject("files")
    val root: Uri? @Synchronized get() = state.optString("root").takeIf(String::isNotEmpty)?.let(Uri::parse)

    @Synchronized fun configure(uri: Uri) {
        require(uri.authority == "com.android.externalstorage.documents") { "Choose an Axes folder on this device" }
        require(root == null || root == uri) { "The offline folder is already configured" }
        // Verify the grant before saving it. The system picker grants this folder, not all device storage.
        context.contentResolver.query(DocumentsContract.buildDocumentUriUsingTree(uri,
            DocumentsContract.getTreeDocumentId(uri)), arrayOf(DocumentsContract.Document.COLUMN_DOCUMENT_ID),
            null, null, null)!!.use { check(it.moveToFirst()) { "Offline folder is unavailable" } }
        state.put("root", uri.toString())
        save()
    }

    @Synchronized fun content(id: String): CachedContent {
        val entry = files.optJSONObject(id)
        val recovery = File(privateDirectory, id)
        return CachedContent(context, if (entry == null || entry.has("writing") && recovery.exists()) Uri.fromFile(recovery)
            else Uri.parse(entry.getString("uri")))
    }

    @Synchronized fun sharedUri(id: String): Uri? = files.optJSONObject(id)?.getString("uri")?.let(Uri::parse)

    @Synchronized fun folder(connection: Connection, path: String): Uri {
        val tree = root ?: error("Choose the shared offline folder first")
        val connections = state.getJSONObject("connections")
        val name = connections.optString(connection.id).ifEmpty {
            connection.name.replace(Regex("[/\\\\\\u0000]"), "_") + " (${connection.id.take(8)})"
        }
        var parent = DocumentsContract.buildDocumentUriUsingTree(tree, DocumentsContract.getTreeDocumentId(tree))
        for (part in listOf(name) + path.split('/').filter(String::isNotEmpty)) {
            require(part != "." && part != "..") { "Invalid offline path" }
            val children = DocumentsContract.buildChildDocumentsUriUsingTree(tree, DocumentsContract.getDocumentId(parent))
            var found: Uri? = null
            context.contentResolver.query(children, arrayOf(DocumentsContract.Document.COLUMN_DOCUMENT_ID,
                DocumentsContract.Document.COLUMN_DISPLAY_NAME, DocumentsContract.Document.COLUMN_MIME_TYPE), null, null, null)!!.use {
                while (it.moveToNext()) if (it.getString(1).equals(part, ignoreCase = true)) {
                    check(it.getString(1) == part) { "Offline folder differs only in letter case: $part" }
                    check(it.getString(2) == DocumentsContract.Document.MIME_TYPE_DIR) { "A file occupies offline folder $part" }
                    found = DocumentsContract.buildDocumentUriUsingTree(tree, it.getString(0)); break
                }
            }
            parent = found ?: DocumentsContract.createDocument(context.contentResolver, parent,
                DocumentsContract.Document.MIME_TYPE_DIR, part) ?: error("Cannot create offline folder $part")
        }
        if (!connections.has(connection.id)) { connections.put(connection.id, name); save() }
        return parent
    }

    @Synchronized fun scan(connection: Connection): List<OfflineEntry> {
        val entries = mutableListOf<OfflineEntry>()
        val folders = ArrayDeque<Pair<String, Uri>>()
        folders.add("" to folder(connection, ""))
        while (folders.isNotEmpty()) {
            val (path, parent) = folders.removeFirst()
            val children = DocumentsContract.buildChildDocumentsUriUsingTree(root!!, DocumentsContract.getDocumentId(parent))
            context.contentResolver.query(children, arrayOf(DocumentsContract.Document.COLUMN_DOCUMENT_ID,
                DocumentsContract.Document.COLUMN_DISPLAY_NAME, DocumentsContract.Document.COLUMN_MIME_TYPE), null, null, null)!!.use {
                while (it.moveToNext()) {
                    val child = OfflineEntry(if (path.isEmpty()) it.getString(1) else "$path/${it.getString(1)}",
                        it.getString(2) == DocumentsContract.Document.MIME_TYPE_DIR,
                        DocumentsContract.buildDocumentUriUsingTree(root!!, it.getString(0)))
                    if (TransferPolicy.ignoredPath.containsMatchIn(child.path)) continue
                    entries.add(child)
                    if (child.directory) folders.add(child.path to child.uri)
                }
            }
        }
        return entries
    }

    @Synchronized fun adopt(document: Document, uri: Uri, hash: String) {
        files.put(document.id, JSONObject().put("uri", uri.toString()).put("path", document.path).put("hash", hash)
            .put("modified", CachedContent(context, uri).modified()))
        save()
        val privateFile = File(privateDirectory, document.id)
        if (privateFile.exists()) {
            if (sha256(privateFile) == hash) check(privateFile.delete()) { "Cannot remove redundant private cache" }
            else {
                val retained = File(context.filesDir, "recovery/${java.util.UUID.randomUUID()}/${document.name}")
                retained.parentFile!!.mkdirs()
                check(privateFile.renameTo(retained)) { "Cannot retain the previous private cache" }
            }
        }
    }

    @Synchronized fun replace(document: Document, connection: Connection, source: File) {
        if (root == null || !document.pinned && !files.has(document.id)) {
            check(source.renameTo(File(privateDirectory, document.id))) { "Cannot save cached file" }
            return
        }
        val hash = sha256(source)
        val modified = source.lastModified()
        val recovery = File(privateDirectory, document.id)
        if (source != recovery) check(source.renameTo(recovery)) { "Cannot retain complete offline write" }
        var entry = files.optJSONObject(document.id)
        if (entry == null) {
            val parent = folder(connection, document.parent)
            val tree = root!!
            val children = DocumentsContract.buildChildDocumentsUriUsingTree(tree, DocumentsContract.getDocumentId(parent))
            var existing: Uri? = null
            context.contentResolver.query(children, arrayOf(DocumentsContract.Document.COLUMN_DOCUMENT_ID,
                DocumentsContract.Document.COLUMN_DISPLAY_NAME), null, null, null)!!.use {
                while (it.moveToNext()) if (it.getString(1).equals(document.name, ignoreCase = true)) {
                    check(it.getString(1) == document.name) { "Offline filename differs only in letter case: ${document.path}" }
                    existing = DocumentsContract.buildDocumentUriUsingTree(tree, it.getString(0))
                    check(sha256(CachedContent(context, existing!!)) == hash) {
                        "An untracked file already exists in the offline folder: ${document.path}. Use Sync offline changes to import it."
                    }
                    break
                }
            }
            // Adopting identical bytes also recovers a crash between queuing an import and recording its shared URI.
            val uri = existing ?: DocumentsContract.createDocument(context.contentResolver, parent, mimeType(document), document.name)
                ?: error("Cannot create offline file ${document.path}")
            context.contentResolver.query(uri, arrayOf(DocumentsContract.Document.COLUMN_DISPLAY_NAME), null, null, null)!!.use {
                check(it.moveToFirst() && it.getString(0) == document.name) {
                    DocumentsContract.deleteDocument(context.contentResolver, uri)
                    "This filename cannot be represented in the shared folder: ${document.name}"
                }
            }
            entry = JSONObject().put("uri", uri.toString()).put("path", document.path)
            if (existing != null) entry.put("hash", hash)
            files.put(document.id, entry)
            if (existing != null) save()
        } else {
            check(entry.getString("path") == document.path) { "Offline filename needs to be updated" }
            if (!entry.has("writing") && entry.has("hash")) check(!changed(document.id, document.localModified)) {
                "Offline file changed during synchronization; retry to keep the edit"
            }
        }
        if (!entry.has("writing") && entry.optString("hash") == hash) {
            val cached = content(document.id)
            if (cached.canSetModified) check(cached.repairModified(modified, hash)) { "Offline file changed while preserving its date" }
            entry.put("modified", cached.modified()); save()
            recovery.delete(); return
        }
        // Preserve the complete private staging file until the shared write and its checksum are committed.
        entry.put("writing", hash); save()
        context.contentResolver.openFileDescriptor(Uri.parse(entry.getString("uri")), "rw")!!.use { descriptor ->
            val stats = Os.fstatvfs(descriptor.fileDescriptor)
            transfers.reserveSpace(stats.f_bavail * stats.f_frsize, recovery.length()).use {
                context.contentResolver.openOutputStream(Uri.parse(entry.getString("uri")), "wt")!!.use { output ->
                    recovery.inputStream().use { it.copyTo(output) }
                }
            }
        }
        check(sha256(CachedContent(context, Uri.parse(entry.getString("uri")))) == hash) { "Cannot verify shared offline file" }
        val cached = CachedContent(context, Uri.parse(entry.getString("uri")))
        if (cached.canSetModified) check(cached.repairModified(modified, hash)) { "Offline file changed while preserving its date" }
        entry.put("hash", hash).put("modified", cached.modified()).remove("writing"); save()
        recovery.delete()
    }

    @Synchronized fun changed(id: String, expectedModified: Long? = null, verifyContents: Boolean = true): Boolean {
        val entry = files.optJSONObject(id) ?: return false
        val privateFile = File(privateDirectory, id)
        if (entry.has("writing")) {
            // A restart may interrupt a shared write; its complete staging copy remains private.
            if (privateFile.exists() && sha256(privateFile) == entry.getString("writing")) return false
            check(sha256(CachedContent(context, Uri.parse(entry.getString("uri")))) == entry.getString("writing")) {
                "Interrupted offline write needs its private copy"
            }
            entry.put("hash", entry.getString("writing")).put("modified", content(id).modified()).remove("writing"); save()
        }
        if (!content(id).exists()) { files.remove(id); save(); return false }
        val cached = content(id)
        val modified = cached.modified()
        val previous = entry.optLong("modified", expectedModified ?: modified)
        if (!entry.has("modified")) { entry.put("modified", previous); save() }
        val stat = cached.open().use { Os.fstat(it.fileDescriptor) }
        val identity = "${stat.st_dev}:${stat.st_ino}"
        val now = System.currentTimeMillis()
        // Metadata is a background hint only. Startup, manual checks and daily audits still read the bytes.
        if (!verifyContents && modified > 0 && entry.optLong("checkedAt") in (now - 86_400_000 + 1)..now &&
            entry.optLong("checkedSize", -1) == stat.st_size && entry.optLong("checkedModified", -1) == modified &&
            entry.optString("checkedIdentity") == identity && entry.optString("checkedHash") == entry.optString("hash"))
            return previous >= 0 && previous / 1000 != modified / 1000
        val hash = sha256(cached)
        val after = cached.open().use { Os.fstat(it.fileDescriptor) }
        if (after.st_dev != stat.st_dev || after.st_ino != stat.st_ino || after.st_size != stat.st_size || cached.modified() != modified)
            return true
        val changed = hash != entry.optString("hash") || previous >= 0 && modified > 0 && previous / 1000 != modified / 1000
        if (!changed) {
            entry.put("checkedSize", stat.st_size).put("checkedModified", modified).put("checkedIdentity", identity)
                .put("checkedHash", hash).put("checkedAt", now)
            save()
        }
        return changed
    }

    @Synchronized fun accept(id: String, hash: String) {
        files.getJSONObject(id).put("hash", hash).put("modified", content(id).modified()); save()
    }

    @Synchronized fun rename(document: Document) {
        val entry = files.optJSONObject(document.id) ?: return
        if (entry.getString("path") == document.path) return
        val source = Uri.parse(entry.getString("uri"))
        val sourceId = DocumentsContract.getDocumentId(source)
        val children = DocumentsContract.buildChildDocumentsUriUsingTree(root!!, sourceId.substringBeforeLast('/'))
        context.contentResolver.query(children, arrayOf(DocumentsContract.Document.COLUMN_DOCUMENT_ID,
            DocumentsContract.Document.COLUMN_DISPLAY_NAME), null, null, null)!!.use {
            while (it.moveToNext()) check(it.getString(0) == sourceId || !it.getString(1).equals(document.name, ignoreCase = true)) {
                "Another file occupies the offline rename destination: ${document.path}"
            }
        }
        val uri = DocumentsContract.renameDocument(context.contentResolver, source, document.name)
            ?: error("Cannot rename offline file")
        entry.put("uri", uri.toString()).put("path", document.path); save()
    }

    @Synchronized fun delete(id: String) {
        files.optJSONObject(id)?.let {
            check(DocumentsContract.deleteDocument(context.contentResolver, Uri.parse(it.getString("uri")))) {
                "Cannot remove offline file"
            }
            files.remove(id); save()
        }
        File(privateDirectory, id).delete()
    }

    private fun save() {
        val output = record.startWrite()
        try { output.write(state.toString().toByteArray(Charsets.UTF_8)); record.finishWrite(output) }
        catch (e: Exception) { record.failWrite(output); throw e }
    }
}

fun sha256(content: CachedContent): String {
    val digest = MessageDigest.getInstance("SHA-256")
    content.inputStream().use { input ->
        val buffer = ByteArray(64 * 1024)
        while (true) { val count = input.read(buffer); if (count < 0) break; digest.update(buffer, 0, count) }
    }
    return digest.digest().joinToString("") { "%02x".format(it) }
}
