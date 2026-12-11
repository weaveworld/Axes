package org.weaveworld.axes

import android.content.Context
import android.provider.DocumentsContract
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.io.File
import java.io.IOException
import java.security.MessageDigest
import java.util.UUID

data class EditLease(val file: File, val documentId: String, val baseEtag: String?, val baseHash: String?)

class Repository(private val context: Context, private val db: AxesDatabase, private val vault: CredentialVault) {
    val dao = db.dao()
    val busy = MutableStateFlow<String?>(null)
    private val syncGate = Mutex() // One sync pass or connection reconfiguration at a time.
    private val gate = Mutex() // One state/transfer step, released between files and folder listings.
    private val content = File(context.filesDir, "content").apply { mkdirs() }
    private val payloads = File(context.filesDir, "pending").apply { mkdirs() }
    private val edits = File(context.filesDir, "edits").apply { mkdirs() }
    private val openEditors = mutableSetOf<String>()
    @Volatile private var recovered = false

    suspend fun addConnection(name: String, url: String, username: String, password: String): String = withContext(Dispatchers.IO) {
        gate.withLock {
            val client = DavClient(url.trim(), username, password)
            val listing = client.list("", null)
            val connection = Connection(UUID.randomUUID().toString(), name.trim().ifEmpty { client.root.host }, client.root.toString(), username)
            vault.save(connection.id, password)
            db.runInTransaction { dao.put(connection); applyListing(connection.id, "", listing) }
            requestSync(context)
            connection.id
        }
    }

    suspend fun pause(id: String) = withContext(Dispatchers.IO) {
        dao.togglePause(id)
        if (dao.connection(id)?.paused == false) requestSync(context)
    }

    suspend fun updateConnection(id: String, name: String, username: String, password: String) = withContext(Dispatchers.IO) {
        syncGate.withLock {
            gate.withLock {
                val connection = dao.connection(id) ?: throw IOException("Connection no longer exists")
                require(username == connection.username) { "Add a separate connection for another account" }
                val listing = DavClient(connection.url, username, password).list("", dao.collection(id, "")?.token)
                vault.save(id, password)
                db.runInTransaction {
                    dao.configure(id, name.trim().ifEmpty { connection.name }, username)
                    applyListing(id, "", listing)
                }
            }
        }
        requestSync(context)
    }

    suspend fun removeConnection(id: String) = withContext(Dispatchers.IO) {
        syncGate.withLock {
            gate.withLock {
                recoverEdits()
                require(dao.operations(id).isEmpty()) { "Resolve pending transfers before removing this connection" }
                require(openEditors.none { dao.document(it)?.connectionId == id }) {
                    "Close editors before removing this connection"
                }
                val documents = dao.documents(id)
                db.runInTransaction {
                    documents.forEach { dao.removeDocument(it.id) }
                    dao.removeCollections(id); dao.removeEvents(id); dao.removeConnection(id)
                }
                documents.forEach { File(content, it.id).delete() }
                vault.remove(id)
                notifyDocuments()
            }
        }
    }

    suspend fun refresh(connectionId: String, path: String) = withContext(Dispatchers.IO) {
        gate.withLock {
            recoverEdits()
            val previousBusy = busy.value
            busy.value = "Refreshing ${path.ifEmpty { "files" }}"
            try {
                val connection = dao.connection(connectionId) ?: return@withLock
                require(!connection.paused) { "This connection is paused" }
                val listing = DavClient(connection.url, connection.username, vault.password(connectionId))
                    .list(path, dao.collection(connectionId, path)?.token)
                db.runInTransaction { applyListing(connectionId, path, listing) }
                notifyDocuments()
            } finally { busy.value = previousBusy }
        }
    }

    private fun applyListing(connectionId: String, path: String, listing: DavListing) {
        val old = dao.children(connectionId, if (path.isEmpty()) "" else "$path/").associateBy(Document::path)
        val pending = dao.operations(connectionId).associateBy(Operation::documentId)
        val parentPinned = dao.documentAt(connectionId, path)?.pinned == true
        listing.entries.forEach { entry ->
            val existing = old[entry.path]
            // A new server file at a previously deleted path must not evict the only remaining local copy.
            val document = if (existing != null && !existing.remote && existing.cached && !existing.dirty &&
                existing.id !in pending && existing.id !in openEditors && !existing.directory) {
                val retainedPath = "${existing.path} (retained ${existing.id})"
                dao.put(existing.copy(path = retainedPath))
                null
            } else existing
            val current = document ?: Document(UUID.randomUUID().toString(), connectionId, entry.path, entry.directory)
            if (current.directory != entry.directory) throw IOException("File and folder conflict: ${entry.path}")
            dao.put(current.copy(etag = entry.etag, size = if (current.dirty) current.size else entry.size,
                modified = if (current.dirty) current.modified else entry.modified,
                remote = true, pinned = current.pinned || parentPinned,
                stale = current.stale || current.cached && !current.dirty && (entry.etag == null ||
                    entry.etag.startsWith("W/") || current.contentEtag != entry.etag),
                error = pending[current.id]?.error))
        }
        val removed = listing.deleted + if (listing.full) old.keys - listing.entries.map(DavEntry::path).toSet() else emptySet()
        removed.forEach { deleted ->
            if (old[deleted]?.directory == true) dao.removeCollectionTree(connectionId, deleted)
            for (document in dao.subtree(connectionId, deleted).sortedByDescending { it.path.length }) {
                // Remove empty metadata, but retain local bytes, editor leases, pending work and their parents.
                val retain = document.cached || document.dirty || document.id in pending || document.id in openEditors ||
                    document.directory && dao.children(connectionId, "${document.path}/").isNotEmpty()
                if (!retain) dao.removeDocument(document.id)
                else if (document.remote) dao.put(document.copy(remote = false,
                    error = pending[document.id]?.error ?: "Deleted remotely; local copy retained"))
            }
        }
        // The metadata snapshot and its token are committed in the same Room transaction.
        dao.put(CollectionState(connectionId, path, listing.token))
    }

    suspend fun cachedFile(id: String): File = withContext(Dispatchers.IO) {
        // Reading existing bytes does not need the lock held by a network transfer. Touch only the access timestamp.
        if (recovered) {
            val document = dao.document(id)
            val file = File(content, id)
            if (document != null && !document.directory && document.cached && file.exists() &&
                (document.dirty || !document.remote || !document.stale && document.contentEtag == document.etag) &&
                (!document.dirty || sha256(file) == document.contentHash)) {
                dao.accessed(id, System.currentTimeMillis())
                return@withContext file
            }
        }
        gate.withLock { recoverEdits(); ensureCached(id) }
    }

    private fun ensureCached(id: String, allowStale: Boolean = true): File {
        val document = dao.document(id) ?: throw IOException("File no longer exists")
        require(!document.directory) { "Select a file" }
        val file = File(content, id)
        if (document.dirty && (!file.exists() || sha256(file) != document.contentHash)) {
            val operation = dao.documentOperations(id).lastOrNull { it.kind == "UPLOAD" }
                ?: throw IOException("Pending local content is missing; synchronization stopped")
            val payload = File(payloads, operation.payload!!)
            require(payload.exists()) { "Pending local content is missing; synchronization stopped" }
            check(sha256(payload) == document.contentHash) { "Pending local content is damaged" }
            payload.copyTo(file, overwrite = true)
        }
        if (file.exists() && (document.dirty || !document.remote || !document.stale && document.contentEtag == document.etag)) {
            dao.put(document.copy(cached = true, accessed = System.currentTimeMillis()))
            return file
        }
        val connection = dao.connection(document.connectionId) ?: throw IOException("Connection no longer exists")
        val temporary = File(content, "$id.download")
        val previousBusy = busy.value
        busy.value = "Downloading ${document.name}"
        try {
            val tag = DavClient(connection.url, connection.username, vault.password(connection.id))
                .download(document.path, temporary, document.etag, document.size)
            check(temporary.renameTo(file)) { "Cannot finish download" }
            dao.put(document.copy(cached = true, contentEtag = tag ?: document.etag, etag = tag ?: document.etag,
                contentHash = sha256(file), size = file.length(), accessed = System.currentTimeMillis(), stale = false, error = null))
        } catch (e: Exception) {
            // An existing cached version remains usable while offline, even if metadata is newer.
            if (file.exists() && allowStale) {
                dao.put(document.copy(cached = true, stale = true, error = "Using cached copy: ${e.message}"))
                return file
            }
            throw e
        } finally { temporary.delete(); busy.value = previousBusy }
        return file
    }

    suspend fun pin(id: String, value: Boolean) = withContext(Dispatchers.IO) {
        gate.withLock {
            recoverEdits()
            val document = dao.document(id) ?: return@withLock
            (if (document.directory) dao.subtree(document.connectionId, document.path) else listOf(document))
                .forEach { dao.put(it.copy(pinned = value)) }
        }
        requestSync(context)
    }

    suspend fun free(id: String) = withContext(Dispatchers.IO) {
        gate.withLock {
            recoverEdits()
            val document = dao.document(id) ?: return@withLock
            val candidates = if (document.directory) dao.subtree(document.connectionId, document.path) else listOf(document)
            val pending = dao.operations(document.connectionId).mapTo(hashSetOf(), Operation::documentId)
            require(candidates.none { it.dirty || !it.remote || it.id in pending }) {
                "Pending edits or retained local copies must be synchronized or exported first"
            }
            candidates.forEach { File(content, it.id).delete(); dao.put(it.copy(cached = false, pinned = false, contentEtag = null, contentHash = null)) }
        }
    }

    suspend fun importFile(connectionId: String, parent: String, name: String, source: File): String = withContext(Dispatchers.IO) {
        gate.withLock {
            recoverEdits()
            require(name.isNotBlank() && '/' !in name && name != "." && name != "..") { "Choose a valid name" }
            val path = if (parent.isEmpty()) name else "$parent/$name"
            require(dao.documentAt(connectionId, path) == null) { "A file with this name already exists" }
            val document = Document(UUID.randomUUID().toString(), connectionId, path, false, remote = false)
            stage(document, source, null, null)
            requestSync(context)
            document.id
        }
    }

    suspend fun createFolder(connectionId: String, parent: String, name: String) = withContext(Dispatchers.IO) {
        gate.withLock {
            require(name.isNotBlank() && '/' !in name && name != "." && name != "..") { "Choose a valid name" }
            val path = if (parent.isEmpty()) name else "$parent/$name"
            require(dao.documentAt(connectionId, path) == null) { "This name already exists" }
            val document = Document(UUID.randomUUID().toString(), connectionId, path, true, remote = false)
            db.runInTransaction {
                dao.put(document)
                dao.put(Operation(UUID.randomUUID().toString(), document.id, connectionId, "MKCOL", path))
            }
        }
        requestSync(context)
    }

    suspend fun delete(id: String) = withContext(Dispatchers.IO) {
        gate.withLock {
            recoverEdits()
            val document = dao.document(id) ?: return@withLock
            require(!document.directory) { "Folder deletion is not supported yet" }
            require(id !in openEditors) { "Close the editor first" }
            require(dao.documentOperations(id).isEmpty()) { "Wait for pending transfers first" }
            if (!document.remote) {
                dao.removeDocument(id); File(content, id).delete()
            } else {
                require(!document.etag.isNullOrEmpty()) { "Server did not provide an ETag; safe deletion is unavailable" }
                dao.put(Operation(UUID.randomUUID().toString(), id, document.connectionId, "DELETE", document.path, baseEtag = document.etag))
            }
        }
        requestSync(context)
    }

    suspend fun rename(id: String, name: String) = withContext(Dispatchers.IO) {
        gate.withLock {
            recoverEdits()
            val document = dao.document(id) ?: return@withLock
            require(!document.directory) { "Folder renaming is not supported yet" }
            require(id !in openEditors) { "Close the editor first" }
            require(name.isNotBlank() && '/' !in name && name != "." && name != "..") { "Choose a valid name" }
            require(dao.documentOperations(id).isEmpty()) { "Wait for pending transfers first" }
            val destination = if (document.parent.isEmpty()) name else "${document.parent}/$name"
            require(dao.documentAt(document.connectionId, destination) == null) { "This name already exists" }
            require(document.remote && document.etag != null) { "Synchronize this file before renaming it" }
            dao.put(Operation(UUID.randomUUID().toString(), id, document.connectionId, "MOVE", document.path,
                baseEtag = document.etag, destination = destination))
        }
        requestSync(context)
    }

    suspend fun discardPending(id: String) = withContext(Dispatchers.IO) {
        gate.withLock {
            recoverEdits()
            val document = dao.document(id) ?: return@withLock
            require(id !in openEditors) { "Close the editor first" }
            val operations = dao.documentOperations(id)
            if (operations.isEmpty()) return@withLock
            require(!document.directory || dao.children(document.connectionId, "${document.path}/").isEmpty()) {
                "Remove pending files inside this folder first"
            }
            db.runInTransaction {
                operations.forEach { dao.removeOperation(it.id) }
                if (!document.remote) dao.removeDocument(id)
                else dao.put(if (operations.any { it.kind == "UPLOAD" }) document.copy(dirty = false, cached = false,
                    size = -1, contentEtag = null, contentHash = null, error = null) else document.copy(error = null))
            }
            operations.mapNotNull(Operation::payload).forEach { File(payloads, it).delete() }
            if (!document.remote || operations.any { it.kind == "UPLOAD" }) File(content, id).delete()
            notifyDocuments()
        }
    }

    suspend fun beginEdit(id: String, truncate: Boolean): EditLease = withContext(Dispatchers.IO) {
        gate.withLock {
            recoverEdits()
            require(id !in openEditors) { "This file is already open for editing" }
            require(dao.document(id) != null && dao.documentOperations(id).none { it.kind != "UPLOAD" }) {
                "Wait for the pending operation first"
            }
            val cached = ensureCached(id)
            val document = dao.document(id)!!
            val file = File(edits, UUID.randomUUID().toString())
            if (truncate) file.writeBytes(ByteArray(0)) else cached.copyTo(file)
            val lease = EditLease(file, id, document.contentEtag, document.contentHash)
            val journal = File(edits, "${file.name}.tmp")
            journal.writeText(JSONObject().put("documentId", id)
                .put("baseEtag", lease.baseEtag ?: JSONObject.NULL).put("baseHash", lease.baseHash ?: JSONObject.NULL).toString())
            check(journal.renameTo(File(edits, "${file.name}.json"))) { "Cannot record editor state" }
            openEditors.add(id)
            lease
        }
    }

    suspend fun finishEdit(lease: EditLease, failed: Boolean = false) = withContext(Dispatchers.IO) {
        gate.withLock {
            val journal = File(edits, "${lease.file.name}.json")
            try {
                // Only a successful close authorizes upload, even for an editor that opened in read/write mode.
                val metadata = if (failed) journal else File(edits, "${lease.file.name}.ready").also {
                    check(journal.renameTo(it)) { "Cannot record completed edit" }
                }
                completeEdit(lease, failed)
                metadata.delete()
            } finally { openEditors.remove(lease.documentId) }
        }
        if (!failed) requestSync(context)
        notifyDocuments()
    }

    private fun completeEdit(lease: EditLease, incomplete: Boolean) {
        val document = dao.document(lease.documentId) ?: throw IOException("Connection was removed while editing")
        val file = lease.file
        if (!file.exists()) return
        val hash = sha256(file)
        if (hash != lease.baseHash) {
            if (!incomplete) stage(document, file, lease.baseEtag, lease.baseHash)
            else if (file.length() > 0) {
                // A failed writer may have produced only a prefix. Keep it accessible without replacing the original.
                val path = document.path + " (recovered ${file.name})"
                file.copyTo(File(content, file.name), overwrite = true)
                dao.put(Document(file.name, document.connectionId, path, false, remote = false, pinned = true,
                    cached = true, contentHash = hash, size = file.length(), error = "Incomplete edit retained locally"))
            }
            if (incomplete) dao.put(Event(connectionId = document.connectionId,
                message = "Editor did not finish saving ${document.name}. Original unchanged.", error = true))
        }
        file.delete()
    }

    private fun recoverEdits() {
        if (recovered) return
        edits.listFiles().orEmpty().filter { it.extension in setOf("json", "failed", "ready") }.forEach { metadata ->
            val json = try { JSONObject(metadata.readText()) } catch (_: org.json.JSONException) { null }
            val id = json?.optString("documentId")
            if (json == null || id.isNullOrEmpty()) {
                metadata.renameTo(File(edits, "${metadata.nameWithoutExtension}.invalid"))
                dao.put(Event(connectionId = "", message = "Damaged editor record retained: ${metadata.name}", error = true))
                return@forEach
            }
            val file = File(edits, metadata.nameWithoutExtension)
            if (dao.document(id) != null && id !in openEditors) {
                val lease = EditLease(file, id, json.optString("baseEtag").takeUnless { it.isEmpty() || it == "null" },
                    json.optString("baseHash").takeUnless { it.isEmpty() || it == "null" })
                completeEdit(lease, incomplete = metadata.extension != "ready")
                metadata.delete()
            }
        }
        recovered = true
    }

    private fun stage(document: Document, source: File, etag: String?, hash: String?) {
        val payload = File(payloads, UUID.randomUUID().toString())
        source.copyTo(payload)
        val replaced = dao.documentOperations(document.id).filter { it.kind == "UPLOAD" }
        db.runInTransaction {
            replaced.forEach {
                dao.removeOperation(it.id)
            }
            dao.put(document.copy(cached = true, dirty = true, contentEtag = etag, contentHash = sha256(payload),
                size = payload.length(), modified = System.currentTimeMillis(), stale = false, error = null))
            dao.put(Operation(UUID.randomUUID().toString(), document.id, document.connectionId, "UPLOAD", document.path,
                payload = payload.name, baseEtag = etag, baseHash = hash))
        }
        // Commit the immutable payload first. A crash before cache replacement can be repaired from the queue.
        val temporary = File(content, "${document.id}.staged")
        payload.copyTo(temporary, overwrite = true)
        check(temporary.renameTo(File(content, document.id))) { "Cannot save local edit" }
        replaced.forEach { File(payloads, it.payload!!).delete() }
    }

    suspend fun sync(): Boolean = withContext(Dispatchers.IO) {
        syncGate.withLock {
            gate.withLock { recoverEdits() }
            var successful = true
            try {
                connections@ for (connection in dao.connections().filterNot(Connection::paused)) {
                    gate.withLock { busy.value = "Synchronizing ${connection.name}" }
                    try {
                        val client = DavClient(connection.url, connection.username, vault.password(connection.id))
                        for (queued in dao.operations(connection.id)) {
                            currentCoroutineContext().ensureActive()
                            val active = gate.withLock {
                                if (dao.connection(connection.id)?.paused != false) return@withLock false
                                // An edit between sync steps may have replaced this queued revision.
                                val operation = dao.operation(queued.id) ?: return@withLock true
                                try { execute(client, operation) } catch (e: Exception) {
                                    if (e is kotlinx.coroutines.CancellationException) throw e
                                    successful = false
                                    dao.put(operation.copy(error = e.message ?: "Transfer failed"))
                                    dao.document(operation.documentId)?.let { dao.put(it.copy(error = e.message)) }
                                    dao.put(Event(connectionId = connection.id, message = "${operation.path}: ${e.message}", error = true))
                                }
                                true
                            }
                            if (!active) continue@connections
                        }
                        var pinFailure: String? = null
                        val folders = java.util.ArrayDeque<String>()
                        folders.add("")
                        dao.collections(connection.id).map(CollectionState::path).filter(String::isNotEmpty).forEach(folders::add)
                        val visited = hashSetOf<String>()
                        while (folders.isNotEmpty()) {
                            currentCoroutineContext().ensureActive()
                            val path = folders.removeFirst()
                            if (!visited.add(path)) continue
                            val pinned = gate.withLock {
                                if (dao.connection(connection.id)?.paused != false) return@withLock null
                                if (path.isNotEmpty() && dao.documentAt(connection.id, path)?.remote != true)
                                    return@withLock emptyList<Document>()
                                val listing = client.list(path, dao.collection(connection.id, path)?.token)
                                db.runInTransaction { applyListing(connection.id, path, listing) }
                                dao.children(connection.id, if (path.isEmpty()) "" else "$path/").filter { it.pinned && it.remote }
                            } ?: continue@connections
                            for (document in pinned) {
                                currentCoroutineContext().ensureActive()
                                if (document.directory) folders.add(document.path)
                                else {
                                    val active = gate.withLock {
                                        if (dao.connection(connection.id)?.paused != false) return@withLock false
                                        val current = dao.document(document.id)
                                        if (current?.pinned == true && current.remote) {
                                            try {
                                                ensureCached(current.id, allowStale = false)
                                            } catch (e: Exception) {
                                                if (e is kotlinx.coroutines.CancellationException) throw e
                                                successful = false
                                                val message = e.message ?: "Offline download failed"
                                                dao.put(current.copy(error = message))
                                                val detail = "${current.path}: $message"
                                                pinFailure = detail
                                                dao.put(Event(connectionId = connection.id, message = detail, error = true))
                                            }
                                        }
                                        true
                                    }
                                    if (!active) continue@connections
                                }
                            }
                        }
                        val failed = dao.operations(connection.id).firstOrNull { it.error != null }
                        val error = failed?.let { "${it.path}: ${it.error}" } ?: pinFailure
                        if (error == null) dao.synced(connection.id, System.currentTimeMillis())
                        else dao.syncFailed(connection.id, error)
                    } catch (e: Exception) {
                        if (e is kotlinx.coroutines.CancellationException) throw e
                        successful = false
                        dao.syncFailed(connection.id, e.message)
                        dao.put(Event(connectionId = connection.id, message = e.message ?: "Synchronization failed", error = true))
                    }
                }
                gate.withLock {
                    // A fixed 512 MiB budget applies only to clean, unpinned cache files.
                    val candidates = dao.evictionCandidates()
                    var total = candidates.sumOf { File(content, it.id).length() }
                    candidates.forEach {
                        if (total > 512L * 1024 * 1024) {
                            val file = File(content, it.id)
                            val size = file.length()
                            if (file.delete()) {
                                total -= size; dao.put(it.copy(cached = false, contentEtag = null, contentHash = null))
                            }
                        }
                    }
                    dao.trimEvents(); notifyDocuments()
                }
                successful
            } finally {
                withContext(NonCancellable) { gate.withLock { busy.value = null } }
            }
        }
    }

    private fun execute(client: DavClient, operation: Operation) {
        val document = dao.document(operation.documentId) ?: throw IOException("Transfer metadata is missing")
        when (operation.kind) {
            "UPLOAD" -> {
                val payload = File(payloads, operation.payload!!)
                val hash = requireNotNull(document.contentHash) { "Missing upload checksum" }
                if (!payload.exists() || sha256(payload) != hash) {
                    val cached = File(content, document.id)
                    check(cached.exists() && sha256(cached) == hash) { "No intact local copy of the pending upload" }
                    cached.copyTo(payload, overwrite = true)
                    check(sha256(payload) == hash) { "Cannot restore pending upload" }
                }
                var tag: String?
                try { tag = client.upload(operation.path, payload, operation.baseEtag) } catch (e: DavException) {
                    if (e.status != 412) throw e
                    val actual = client.stat(operation.path)
                    val remote = File(payloads, "${operation.id}.remote")
                    try {
                        tag = if (actual == null) null else
                            client.download(operation.path, remote, actual.etag, actual.size) ?: actual.etag
                        val remoteHash = if (actual == null) null else sha256(remote)
                        when {
                            remoteHash == hash -> Unit // A previous PUT succeeded before the process lost its response.
                            actual == null -> tag = client.upload(operation.path, payload, null)
                            remoteHash == operation.baseHash && tag != null -> tag = client.upload(operation.path, payload, tag)
                            else -> {
                                val original = document.name.replace(Regex(
                                    "(?: \\(conflict (?:[0-9a-f]{32}|\\d+)\\))+(?=\\.[^.]+$|$)|(?:\\.conflict(?:\\.\\d+)?)+(?=\\.[^.]+$|$)",
                                    RegexOption.IGNORE_CASE), "")
                                val dot = original.lastIndexOf('.').takeIf { it > 0 } ?: original.length
                                var index = 1
                                var name: String
                                var path: String
                                do {
                                    name = original.take(dot) + ".conflict" + (if (index == 1) "" else ".$index") + original.drop(dot)
                                    path = if (document.parent.isEmpty()) name else "${document.parent}/$name"
                                    index++
                                } while (dao.documentAt(document.connectionId, path) != null || client.stat(path) != null)
                                val conflict = Document(UUID.randomUUID().toString(), document.connectionId, path, false, remote = false, pinned = true)
                                db.runInTransaction {
                                    stage(conflict, payload, null, null)
                                    dao.put(document.copy(dirty = false, cached = false, contentEtag = null, contentHash = null,
                                        etag = tag, size = remote.length(), remote = true, error = "Local edit preserved as $name"))
                                    dao.removeOperation(operation.id)
                                    dao.put(Event(connectionId = document.connectionId, message = "Conflict preserved: $name"))
                                }
                                File(content, document.id).delete()
                                payload.delete()
                                return
                            }
                        }
                    } finally { remote.delete() }
                }
                val temporary = File(content, "${document.id}.staged")
                payload.copyTo(temporary, overwrite = true)
                check(temporary.renameTo(File(content, document.id))) { "Cannot restore uploaded content" }
                // Only the PUT/GET response tag identifies these bytes; a later stat may describe someone else's edit.
                db.runInTransaction {
                    dao.put(dao.document(document.id)!!.copy(remote = true, dirty = false, etag = tag, contentEtag = tag,
                        contentHash = hash, size = payload.length(), stale = false, error = null))
                    dao.removeOperation(operation.id)
                }
                payload.delete()
            }
            "MKCOL" -> {
                try { client.mkdir(operation.path) } catch (e: DavException) {
                    if (e.status != 405 || client.stat(operation.path, true)?.directory != true) throw e
                }
                db.runInTransaction {
                    dao.put(document.copy(remote = true, error = null))
                    dao.removeOperation(operation.id)
                }
            }
            "DELETE" -> {
                client.delete(operation.path, operation.baseEtag!!)
                db.runInTransaction {
                    dao.removeOperation(operation.id)
                    dao.removeDocument(document.id)
                }
                File(content, document.id).delete()
            }
            "MOVE" -> {
                val destination = operation.destination!!
                val occupied = dao.documentAt(document.connectionId, destination)
                require(occupied == null || occupied.id == document.id ||
                    !occupied.cached && occupied.remote && !occupied.directory && occupied.etag == operation.baseEtag &&
                    occupied.id !in openEditors && dao.documentOperations(occupied.id).isEmpty()) {
                    "Another file already uses the rename destination"
                }
                val source = client.stat(operation.path)
                if (source != null) client.move(operation.path, destination, operation.baseEtag!!)
                else require(client.stat(destination)?.etag == operation.baseEtag) { "Cannot verify interrupted rename" }
                db.runInTransaction {
                    dao.put(dao.document(document.id)!!.copy(path = destination, error = null))
                    dao.removeOperation(operation.id)
                }
            }
        }
        dao.put(Event(connectionId = document.connectionId, message = "${operation.kind.lowercase().replaceFirstChar(Char::uppercase)}: ${document.name}"))
    }

    private fun notifyDocuments() {
        context.contentResolver.notifyChange(DocumentsContract.buildRootsUri("${context.packageName}.documents"), null)
        dao.connections().forEach { connection ->
            context.contentResolver.notifyChange(DocumentsContract.buildChildDocumentsUri("${context.packageName}.documents", "root:${connection.id}"), null)
        }
        dao.loadedFolders().forEach {
            context.contentResolver.notifyChange(DocumentsContract.buildChildDocumentsUri("${context.packageName}.documents", it.id), null)
        }
    }
}

fun sha256(file: File): String {
    val digest = MessageDigest.getInstance("SHA-256")
    file.inputStream().use { input ->
        val buffer = ByteArray(64 * 1024)
        while (true) { val count = input.read(buffer); if (count < 0) break; digest.update(buffer, 0, count) }
    }
    return digest.digest().joinToString("") { "%02x".format(it) }
}
