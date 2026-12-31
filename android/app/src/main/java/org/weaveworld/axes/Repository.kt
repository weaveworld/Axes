package org.weaveworld.axes

import android.content.Context
import android.content.Intent
import android.net.Uri
import android.provider.DocumentsContract
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.sync.withPermit
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.io.File
import java.io.IOException
import java.security.MessageDigest
import java.util.UUID

data class EditLease(val file: File, val documentId: String, val baseEtag: String?, val baseHash: String?,
    val baseModified: Long = 0)

class Repository(private val context: Context, private val db: AxesDatabase, private val vault: CredentialVault) {
    val dao = db.dao()
    val busy = MutableStateFlow<String?>(null)
    private val syncGate = Mutex() // One sync pass or connection reconfiguration at a time.
    private val gate = Mutex() // One state/transfer step, released between files and folder listings.
    private val transferSettings = context.getSharedPreferences("transfers", Context.MODE_PRIVATE)
    var transfers = TransferPolicy(transferSettings.getInt("maximumTransfers", 3),
        transferSettings.getLong("minimumFreeBytes", 1L shl 30), transferSettings.getLong("maximumSnapshotBytes", 16L shl 30))
        private set
    val storageError = MutableStateFlow<String?>(null)
    private val transferring = mutableSetOf<String>()
    val offline = OfflineCache(context)
    private val content = offline.privateDirectory
    private val payloads = File(context.filesDir, "pending").apply { mkdirs() }
    private val edits = File(context.filesDir, "edits").apply { mkdirs() }
    private val openEditors = mutableSetOf<String>()
    @Volatile private var recovered = false
    private var auditedSinceStart = false

    init { offline.transfers = transfers; transfers.registerSnapshots(payloads) }

    fun verifyUploads(id: String): Boolean = transferSettings.getBoolean("verify.$id", true)
    fun setUploadVerification(id: String, enabled: Boolean) {
        check(transferSettings.edit().putBoolean("verify.$id", enabled).commit()) { "Cannot save transfer settings" }
    }

    val unmeteredOnly get() = transferSettings.getBoolean("unmeteredOnly", false)
    val chargingOnly get() = transferSettings.getBoolean("chargingOnly", false)
    fun configureNetwork(unmetered: Boolean, charging: Boolean) {
        check(transferSettings.edit().putBoolean("unmeteredOnly", unmetered).putBoolean("chargingOnly", charging).commit()) {
            "Cannot save background synchronization preferences"
        }
        schedulePeriodicSync(context)
    }

    suspend fun approveDeletions(reviewed: List<Operation>) = withContext(Dispatchers.IO) {
        gate.withLock { db.runInTransaction {
            reviewed.forEach { old -> dao.operation(old.id)?.let { current ->
                if (current.kind == "DELETE" && current.path == old.path && current.baseEtag == old.baseEtag)
                    dao.put(current.copy(reviewRequired = false, deletionApproved = true, error = null))
            } }
        } }
        requestSync(context, manual = true)
    }

    suspend fun configureTransfers(maximum: Int, reserve: Long, snapshots: Long) = withContext(Dispatchers.IO) {
        syncGate.withLock { gate.withLock {
            require(maximum in 1..16 && reserve >= 0 && snapshots >= 0) { "Choose positive transfer limits" }
            check(transferSettings.edit().putInt("maximumTransfers", maximum).putLong("minimumFreeBytes", reserve)
                .putLong("maximumSnapshotBytes", snapshots).commit()) { "Cannot save transfer settings" }
            transfers = TransferPolicy(maximum, reserve, snapshots)
            transfers.registerSnapshots(payloads); offline.transfers = transfers
            storageError.value = null
        } }
    }

    private fun localContent(document: Document): CachedContent {
        val source = if (document.dirty) dao.documentOperations(document.id).lastOrNull { it.kind.startsWith("UPLOAD") }?.source else null
        return if (source == null) offline.content(document.id) else CachedContent(context, Uri.parse(source))
    }

    private fun retireOperation(operation: Operation, document: Document, confirmedHash: String?) {
        // Retire only owned private copies; keep shared sources in place and archive unconfirmed revisions.
        val source = operation.source?.let(Uri::parse)?.takeIf { it.scheme == "file" }?.path?.let(::File)
            ?.takeIf { it.parentFile == content && it.extension == "pending" }
        for (file in listOfNotNull(operation.payload?.let { File(payloads, it) }, source).distinct()) {
            if (file.exists() && (confirmedHash == null || sha256(file) != confirmedHash)) {
                val destination = File(context.filesDir, "recovery/${operation.id}/${file.name}/${document.name}")
                destination.parentFile!!.mkdirs()
                check(file.renameTo(destination)) { "Cannot retain a superseded pending revision" }
                transfers.forgetSnapshot(file)
            } else transfers.deleteSnapshot(file)
        }
    }

    private fun queueShared(document: Document, uri: Uri, etag: String?, baseHash: String?) {
        // Queue the existing URI without copying the backlog; freeze its bytes when the transfer starts.
        val file = CachedContent(context, uri)
        val hash = sha256(file)
        val replaced = dao.documentOperations(document.id).filter { it.kind.startsWith("UPLOAD") }
        offline.adopt(document, uri, hash)
        db.runInTransaction {
            dao.put(document.copy(cached = true, pinned = true, dirty = true, contentHash = hash, contentEtag = etag,
                size = file.length(), modified = file.modified(), stale = false, error = null))
            replaced.forEach { dao.removeOperation(it.id) }
            dao.put(Operation(UUID.randomUUID().toString(), document.id, document.connectionId, "UPLOAD", document.path,
                baseEtag = etag, baseHash = baseHash, source = uri.toString()))
        }
        replaced.forEach { retireOperation(it, document, hash) }
    }

    suspend fun configureOfflineFolder(uri: Uri) = withContext(Dispatchers.IO) {
        syncGate.withLock { gate.withLock {
            context.contentResolver.takePersistableUriPermission(uri,
                Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION)
            offline.configure(uri)
            recoverEdits()
            reconcileOffline()
        } }
        requestSync(context)
    }

    private fun reconcileOffline(verifyContents: Boolean = true) {
        for (connection in dao.connections()) {
            for (stored in dao.documents(connection.id)) {
                var document = stored
                if (document.id in transferring || TransferPolicy.ignoredPath.containsMatchIn(document.path)) continue
                if (document.directory) {
                    if (document.pinned && offline.root != null) offline.folder(connection, document.path)
                    continue
                }
                val privateFile = File(content, document.id)
                if (!document.dirty && document.cached && document.localModified == null) {
                    val cached = offline.content(document.id)
                    if (cached.exists()) {
                        val baseline = if (cached.canSetModified && document.modified > 0 && !document.stale &&
                            document.contentEtag == document.etag) document.modified else cached.modified()
                        document = document.copy(localModified = baseline)
                        dao.put(document)
                    }
                }
                if (!document.dirty && document.remote && document.cached && document.localModified != null &&
                    offline.sharedUri(document.id) == null && privateFile.exists() &&
                    privateFile.lastModified() / 1000 != document.localModified / 1000 && sha256(privateFile) == document.contentHash) {
                    stage(document, privateFile, document.contentEtag, document.contentHash, publish = false)
                    continue
                }
                if (offline.root == null) continue
                if (offline.sharedUri(document.id) != null) {
                    offline.rename(document)
                    if (offline.changed(document.id, document.localModified, verifyContents)) {
                        require(document.id !in openEditors && dao.documentOperations(document.id).none { !it.kind.startsWith("UPLOAD") }) {
                            "Close the editor or finish the pending operation for ${document.path}"
                        }
                        val pending = dao.documentOperations(document.id).firstOrNull { it.kind.startsWith("UPLOAD") }
                        queueShared(document, offline.sharedUri(document.id)!!, pending?.baseEtag ?: document.contentEtag,
                            pending?.baseHash ?: document.contentHash)
                    }
                }
                if (document.pinned && document.dirty && offline.sharedUri(document.id) == null) {
                    val operation = dao.documentOperations(document.id).lastOrNull { it.kind.startsWith("UPLOAD") }
                        ?: error("Pending local content is missing: ${document.path}")
                    val source = operation.source?.let(Uri::parse)
                    if (source?.scheme == "content") {
                        val shared = CachedContent(context, source)
                        check(shared.exists() && sha256(shared) == document.contentHash) { "Pending shared content is damaged" }
                        offline.adopt(document, source, document.contentHash!!)
                    } else if (!privateFile.exists()) {
                        val payload = source?.takeIf { it.scheme == "file" }?.path?.let(::File)
                            ?: operation.payload?.let { File(payloads, it) } ?: error("Pending local source is unavailable")
                        check(payload.exists() && sha256(payload) == document.contentHash) { "Pending local content is damaged" }
                        transfers.reserveDisk(privateFile, payload.length()).use { payload.copyTo(privateFile) }
                        check(privateFile.setLastModified(payload.lastModified())) { "Cannot restore pending file date" }
                    }
                }
                val sharedSource = document.dirty && dao.documentOperations(document.id)
                    .lastOrNull { it.kind.startsWith("UPLOAD") }?.source?.startsWith("content:") == true
                if ((document.pinned || offline.sharedUri(document.id) != null) && privateFile.exists() && !sharedSource)
                    offline.replace(dao.document(document.id)!!, connection, privateFile)
            }
        }
    }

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
                reconcileOffline()
                require(dao.operations(id).isEmpty()) { "Resolve pending transfers before removing this connection" }
                require(openEditors.none { dao.document(it)?.connectionId == id }) {
                    "Close editors before removing this connection"
                }
                val documents = dao.documents(id)
                documents.forEach { offline.delete(it.id) }
                db.runInTransaction {
                    documents.forEach { dao.removeDocument(it.id) }
                    dao.removeCollections(id); dao.removeEvents(id); dao.removeConnection(id)
                }
                vault.remove(id)
                transferSettings.edit().remove("verify.$id").apply()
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
        listing.entries.filterNot { TransferPolicy.ignoredPath.containsMatchIn(it.path) }.forEach { entry ->
            val existing = old[entry.path]
            // A new server file at a previously deleted path must not evict the only remaining local copy.
            val document = if (existing != null && !existing.remote && existing.cached && !existing.dirty &&
                existing.id !in pending && existing.id !in openEditors && !existing.directory) {
                val retainedPath = "${existing.path} (retained ${existing.id})"
                offline.rename(existing.copy(path = retainedPath))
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
        removed.filterNot { TransferPolicy.ignoredPath.containsMatchIn(it) }.forEach { deleted ->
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

    suspend fun cachedFile(id: String): CachedContent = withContext(Dispatchers.IO) {
        if (storageError.value != null) {
            val document = dao.document(id) ?: throw IOException("File no longer exists")
            val cached = localContent(document)
            require(document.cached && cached.exists() && (!document.dirty || sha256(cached) == document.contentHash)) {
                "Free space before downloading this file"
            }
            return@withContext cached
        }
        // Reading existing bytes does not need the lock held by a network transfer. Touch only the access timestamp.
        if (recovered) {
            val document = dao.document(id)
            val file = document?.let(::localContent) ?: offline.content(id)
            if (document != null && !document.directory && document.cached && file.exists() &&
                (document.dirty || !document.remote || !document.stale && document.contentEtag == document.etag) &&
                (!document.dirty || sha256(file) == document.contentHash)) {
                dao.accessed(id, System.currentTimeMillis())
                return@withContext file
            }
        }
        transfers.slots.withPermit { gate.withLock { recoverEdits(); reconcileOffline(); ensureCached(id) } }
    }

    private fun ensureCached(id: String, allowStale: Boolean = true, verifyContents: Boolean = true,
        requestOwner: Any? = null): CachedContent {
        var document = dao.document(id) ?: throw IOException("File no longer exists")
        require(!document.directory) { "Select a file" }
        var file = localContent(document)
        if (!document.dirty && document.cached && document.localModified == null && file.exists()) {
            val baseline = if (file.canSetModified && document.modified > 0 && !document.stale &&
                document.contentEtag == document.etag) document.modified else file.modified()
            document = document.copy(localModified = baseline)
            dao.put(document)
        }
        if (document.dirty && (!file.exists() || sha256(file) != document.contentHash)) {
            val operation = dao.documentOperations(id).lastOrNull { it.kind.startsWith("UPLOAD") }
                ?: throw IOException("Pending local content is missing; synchronization stopped")
            val payload = File(payloads, requireNotNull(operation.payload) { "Pending local source is unavailable" })
            require(payload.exists()) { "Pending local content is missing; synchronization stopped" }
            check(sha256(payload) == document.contentHash) { "Pending local content is damaged" }
            val temporary = File(content, "$id.repair")
            transfers.reserveDisk(temporary, payload.length()).use { payload.copyTo(temporary, overwrite = true) }
            check(temporary.setLastModified(payload.lastModified())) { "Cannot restore pending file date" }
            offline.replace(document, dao.connection(document.connectionId)!!, temporary)
            file = offline.content(id)
        }
        if (file.exists() && (document.dirty || !document.remote || !document.stale && document.contentEtag == document.etag)) {
            if (!document.dirty && document.remote && (offline.sharedUri(id) != null && offline.changed(id, document.localModified, verifyContents) ||
                document.localModified != null && file.modified() / 1000 != document.localModified / 1000 &&
                    sha256(file) == document.contentHash)) {
                if (offline.sharedUri(id) != null) queueShared(document, file.uri, document.contentEtag, document.contentHash)
                else stage(document, File(file.uri.path!!), document.contentEtag, document.contentHash, publish = false)
                requestSync(context)
                return localContent(dao.document(id)!!)
            }
            if (!document.dirty && document.remote && document.contentHash != null && document.etag != null &&
                !document.etag.startsWith("W/") && file.canSetModified)
                check(file.repairModified(document.modified, document.contentHash, document.localModified)) {
                    "Cached file changed while repairing its date"
                }
            if (!document.dirty && offline.sharedUri(id) != null && document.contentHash != null)
                offline.accept(id, document.contentHash)
            dao.put(document.copy(cached = true, accessed = System.currentTimeMillis(),
                localModified = if (document.dirty) document.localModified else file.modified()))
            return file
        }
        val connection = dao.connection(document.connectionId) ?: throw IOException("Connection no longer exists")
        val temporary = File(content, "$id.download")
        val previousBusy = busy.value
        busy.value = "Downloading ${document.name}"
        try {
            val downloaded = DavClient(connection.url, connection.username, vault.password(connection.id), transfers, requestOwner)
                .download(document.path, temporary, document.etag, document.size, resume = true)
            val tag = downloaded.etag
            val modified = downloaded.modified.takeIf { it > 0 } ?: document.modified.takeIf {
                tag != null && tag == document.etag && !tag.startsWith("W/")
            } ?: 0
            if (modified > 0) check(temporary.setLastModified(modified)) { "Cannot preserve download date" }
            offline.replace(document, connection, temporary)
            file = offline.content(id)
            dao.put(document.copy(cached = true, contentEtag = tag ?: document.etag, etag = tag ?: document.etag,
                contentHash = sha256(file), size = file.length(), modified = modified,
                accessed = System.currentTimeMillis(), stale = false, error = null, localModified = file.modified()))
        } catch (e: Exception) {
            // An existing cached version remains usable while offline, even if metadata is newer.
            if (file.exists() && allowStale) {
                dao.put(document.copy(cached = true, stale = true, error = "Using cached copy: ${e.message}"))
                return file
            }
            throw e
        } finally { busy.value = previousBusy }
        return file
    }

    suspend fun pin(id: String, value: Boolean) = withContext(Dispatchers.IO) {
        gate.withLock {
            recoverEdits()
            val document = dao.document(id) ?: return@withLock
            val candidates = if (document.directory) dao.subtree(document.connectionId, document.path) else listOf(document)
            require(candidates.none { it.id in transferring }) { "Wait for the active file transfers to finish" }
            candidates.forEach { dao.put(it.copy(pinned = value)) }
            reconcileOffline()
        }
        requestSync(context)
    }

    suspend fun free(id: String) = withContext(Dispatchers.IO) {
        gate.withLock {
            recoverEdits()
            reconcileOffline()
            val document = dao.document(id) ?: return@withLock
            val candidates = if (document.directory) dao.subtree(document.connectionId, document.path) else listOf(document)
            val pending = dao.operations(document.connectionId).mapTo(hashSetOf(), Operation::documentId)
            require(candidates.none { it.dirty || !it.remote || it.id in pending }) {
                "Pending edits or retained local copies must be synchronized or exported first"
            }
            candidates.forEach { offline.delete(it.id); dao.put(it.copy(cached = false, pinned = false, contentEtag = null, contentHash = null)) }
        }
    }

    suspend fun importFile(connectionId: String, parent: String, name: String, source: File): String = withContext(Dispatchers.IO) {
        gate.withLock {
            recoverEdits()
            require(name.isNotBlank() && '/' !in name && name != "." && name != "..") { "Choose a valid name" }
            val path = if (parent.isEmpty()) name else "$parent/$name"
            require(!TransferPolicy.ignoredPath.containsMatchIn(path)) { "This file is excluded from synchronization" }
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
            require(!TransferPolicy.ignoredPath.containsMatchIn(path)) { "This folder is excluded from synchronization" }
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
            reconcileOffline()
            val document = dao.document(id) ?: return@withLock
            require(!document.directory) { "Folder deletion is not supported yet" }
            require(id !in openEditors) { "Close the editor first" }
            require(dao.documentOperations(id).isEmpty()) { "Wait for pending transfers first" }
            if (!document.remote) {
                offline.delete(id); dao.removeDocument(id)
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
            reconcileOffline()
            val document = dao.document(id) ?: return@withLock
            require(!document.directory) { "Folder renaming is not supported yet" }
            require(id !in openEditors) { "Close the editor first" }
            require(name.isNotBlank() && '/' !in name && name != "." && name != "..") { "Choose a valid name" }
            require(dao.documentOperations(id).isEmpty()) { "Wait for pending transfers first" }
            val destination = if (document.parent.isEmpty()) name else "${document.parent}/$name"
            require(!TransferPolicy.ignoredPath.containsMatchIn(destination)) { "This name is excluded from synchronization" }
            require(dao.documentAt(document.connectionId, destination) == null) { "This name already exists" }
            require(document.remote && document.etag != null) { "Synchronize this file before renaming it" }
            dao.put(Operation(UUID.randomUUID().toString(), id, document.connectionId, "MOVE", document.path,
                baseEtag = document.etag, destination = destination))
        }
        requestSync(context)
    }

    suspend fun discardPending(id: String) = withContext(Dispatchers.IO) {
        gate.withLock {
            require(id !in transferring) { "Wait for this file's transfer to finish" }
            recoverEdits()
            reconcileOffline()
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
                else dao.put(if (operations.any { it.kind.startsWith("UPLOAD") }) document.copy(dirty = false, cached = false,
                    size = -1, contentEtag = null, contentHash = null, error = null) else document.copy(error = null))
            }
            operations.forEach { retireOperation(it, document, document.contentHash) }
            if (!document.remote || operations.any { it.kind.startsWith("UPLOAD") }) offline.delete(id)
            notifyDocuments()
        }
    }

    suspend fun beginEdit(id: String, truncate: Boolean): EditLease = withContext(Dispatchers.IO) {
        transfers.slots.withPermit { gate.withLock {
            require(id !in transferring) { "Wait for this file's transfer to finish" }
            recoverEdits()
            reconcileOffline()
            require(id !in openEditors) { "This file is already open for editing" }
            require(dao.document(id) != null && dao.documentOperations(id).none { !it.kind.startsWith("UPLOAD") }) {
                "Wait for the pending operation first"
            }
            val cached = ensureCached(id)
            val document = dao.document(id)!!
            val file = File(edits, UUID.randomUUID().toString())
            if (truncate) file.writeBytes(ByteArray(0)) else cached.copyTo(file)
            val lease = EditLease(file, id, document.contentEtag, document.contentHash, file.lastModified())
            val journal = File(edits, "${file.name}.tmp")
            journal.writeText(JSONObject().put("documentId", id)
                .put("baseEtag", lease.baseEtag ?: JSONObject.NULL).put("baseHash", lease.baseHash ?: JSONObject.NULL)
                .put("baseModified", lease.baseModified).toString())
            check(journal.renameTo(File(edits, "${file.name}.json"))) { "Cannot record editor state" }
            openEditors.add(id)
            lease
        } }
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
        if (hash != lease.baseHash || !incomplete && lease.baseModified > 0 && file.lastModified() / 1000 != lease.baseModified / 1000) {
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
                    json.optString("baseHash").takeUnless { it.isEmpty() || it == "null" }, json.optLong("baseModified", 0))
                completeEdit(lease, incomplete = metadata.extension != "ready")
                metadata.delete()
            }
        }
        recovered = true
    }

    private fun stage(document: Document, source: File, etag: String?, hash: String?, publish: Boolean = true) {
        val revision = File(content, "${document.id}-${UUID.randomUUID()}.pending")
        transfers.reserveDisk(revision, source.length()).use { source.copyTo(revision) }
        check(revision.setLastModified(source.lastModified())) { "Cannot preserve upload date" }
        val replaced = dao.documentOperations(document.id).filter { it.kind.startsWith("UPLOAD") }
        val contentHash = sha256(revision)
        db.runInTransaction {
            replaced.forEach {
                dao.removeOperation(it.id)
            }
            dao.put(document.copy(cached = true, dirty = true, contentEtag = etag, contentHash = contentHash,
                size = revision.length(), modified = revision.lastModified(), stale = false, error = null))
            dao.put(Operation(UUID.randomUUID().toString(), document.id, document.connectionId, "UPLOAD", document.path,
                baseEtag = etag, baseHash = hash, source = Uri.fromFile(revision).toString()))
        }
        replaced.forEach { retireOperation(it, document, contentHash) }
        // The source is now durable. A transfer snapshot is created only when the upload actually starts.
        if (publish && offline.root != null && (document.pinned || offline.sharedUri(document.id) != null)) {
            val temporary = File(content, "${document.id}.staged")
            transfers.reserveDisk(temporary, revision.length()).use { revision.copyTo(temporary, overwrite = true) }
            check(temporary.setLastModified(revision.lastModified())) { "Cannot preserve staged file date" }
            offline.replace(dao.document(document.id)!!, dao.connection(document.connectionId)!!, temporary)
        }
    }

    suspend fun sync(offlineConnectionId: String? = null, retryPending: Boolean = false,
        background: Boolean = false, requestOwner: Any? = null): Boolean = withContext(Dispatchers.IO) {
        syncGate.withLock {
            if (retryPending) storageError.value = null
            if (storageError.value != null) return@withLock false
            val verifyContents = !background || retryPending || offlineConnectionId != null || !auditedSinceStart
            try {
                transfers.checkSpace(context.filesDir.usableSpace)
                gate.withLock {
                    recoverEdits()
                    if (offlineConnectionId != null) {
                        val connection = dao.connection(offlineConnectionId) ?: error("Connection no longer exists")
                        require(!connection.paused) { "Resume this connection before synchronizing offline changes" }
                        require(offline.root != null) { "Choose the shared offline folder first" }
                        busy.value = "Scanning offline changes in ${connection.name}"
                        for (entry in offline.scan(connection)) {
                            currentCoroutineContext().ensureActive()
                            val current = dao.documentAt(connection.id, entry.path)
                            require(current == null || current.directory == entry.directory) {
                                "File and folder conflict: ${entry.path}"
                            }
                            if (entry.directory) {
                                if (current == null) {
                                    val document = Document(UUID.randomUUID().toString(), connection.id, entry.path,
                                        true, remote = false, pinned = true)
                                    db.runInTransaction {
                                        dao.put(document)
                                        dao.put(Operation(UUID.randomUUID().toString(), document.id, connection.id, "MKCOL", entry.path))
                                    }
                                }
                            } else if (current == null || offline.sharedUri(current.id) == null) {
                                val document = current ?: Document(UUID.randomUUID().toString(), connection.id, entry.path,
                                    false, remote = false)
                                require(document.id !in openEditors && dao.documentOperations(document.id).none { !it.kind.startsWith("UPLOAD") }) {
                                    "Finish the pending operation or close the editor for ${entry.path}"
                                }
                                val pending = dao.documentOperations(document.id).firstOrNull { it.kind.startsWith("UPLOAD") }
                                queueShared(document.copy(pinned = true), entry.uri,
                                    if (pending != null) pending.baseEtag else document.contentEtag,
                                    if (pending != null) pending.baseHash else document.contentHash)
                            }
                        }
                        dao.put(Event(connectionId = connection.id, message = "Scanned shared offline changes"))
                    }
                    reconcileOffline(verifyContents)
                    auditedSinceStart = true
                }
                val successful = coroutineScope {
                    dao.connections().filterNot(Connection::paused).map { connection -> async(Dispatchers.IO) connection@ {
                        var successful = true
                        gate.withLock { busy.value = "Synchronizing ${connection.name}" }
                        try {
                            val client = DavClient(connection.url, connection.username, vault.password(connection.id), transfers, requestOwner)
                            val queued = dao.operations(connection.id).sortedWith(compareBy<Operation> {
                                when (it.kind) { "MKCOL" -> 0; "UPLOAD", "UPLOAD_VERIFY" -> 1; else -> 2 }
                            }.thenBy { it.kind.startsWith("UPLOAD") && it.payload == null })
                            val deletions = queued.filter { it.kind == "DELETE" }
                            val documents = dao.documents(connection.id)
                            val tracked = documents.count { it.remote && !it.directory }
                            val sizes = documents.associate { it.id to it.size }
                            if (deletions.size >= 100 || deletions.size >= 20 && deletions.size >= tracked)
                                gate.withLock { deletions.filterNot(Operation::deletionApproved).forEach { old ->
                                    dao.operation(old.id)?.let { dao.put(it.copy(reviewRequired = true)) }
                                } }
                            val queuedIds = queued.mapTo(hashSetOf(), Operation::id)
                            // Keep metadata operations as barriers; upload only independent files concurrently.
                            var index = 0
                            while (index < queued.size) {
                                val group = if (queued[index].kind.startsWith("UPLOAD")) queued.drop(index)
                                    .takeWhile { it.kind.startsWith("UPLOAD") && (it.payload == null) == (queued[index].payload == null) }
                                    else listOf(queued[index])
                                index += group.size
                                val ordered = group.sortedBy { sizes[it.documentId] ?: 0 }
                                val batch = mutableListOf<Operation>()
                                var first = 0; var last = ordered.lastIndex
                                while (first <= last) batch.add(if (batch.size % 4 == 3) ordered[last--] else ordered[first++])
                                coroutineScope {
                                    val next = java.util.concurrent.atomic.AtomicInteger()
                                    // Fixed workers refill a free slot immediately; a slow sibling never holds up a whole batch.
                                    List(minOf(batch.size, transfers.maximumTransfers)) { async(Dispatchers.IO) {
                                        while (true) {
                                            val candidate = batch.getOrNull(next.getAndIncrement()) ?: break
                                            transfers.slots.withPermit {
                                                currentCoroutineContext().ensureActive()
                                                // Automatic passes retain verification failures until an explicit retry.
                                                if (candidate.kind == "UPLOAD_VERIFY" && !retryPending) {
                                                    successful = false
                                                    return@withPermit
                                                }
                                                val operation = gate.withLock {
                                                    if (dao.connection(connection.id)?.paused != false) null else dao.operation(candidate.id)
                                                        ?.takeIf { it.documentId !in openEditors && !TransferPolicy.ignoredPath.containsMatchIn(it.path) }
                                                        ?.also { transferring.add(it.documentId) }
                                                } ?: return@withPermit
                                                try {
                                                    if (operation.reviewRequired && !operation.deletionApproved) {
                                                        successful = false
                                                        return@withPermit
                                                    }
                                                    val document = dao.document(operation.documentId) ?: return@withPermit
                                                    val revision = "${operation.kind}\n${operation.baseEtag}\n${operation.baseHash}\n" +
                                                        "${document.contentHash}\n${document.modified}\n${document.etag}\n${operation.destination}"
                                                    if (background && !retryPending && operation.failedRevision == revision &&
                                                        (operation.nextAttempt == null || operation.nextAttempt > System.currentTimeMillis())) {
                                                        successful = false
                                                        return@withPermit
                                                    }
                                                    if (!successful && operation.kind in listOf("DELETE", "MOVE"))
                                                        throw IOException("Waiting for pending file transfers before removing the old location")
                                                    execute(client, operation)
                                                } catch (e: Exception) {
                                                    if (e is kotlinx.coroutines.CancellationException || TransferPolicy.isDiskFull(e)) throw e
                                                    successful = false
                                                    gate.withLock {
                                                        dao.operation(operation.id)?.let { current ->
                                                            val document = dao.document(current.documentId)
                                                            val revision = "${current.kind}\n${current.baseEtag}\n${current.baseHash}\n" +
                                                                "${document?.contentHash}\n${document?.modified}\n${document?.etag}\n${current.destination}"
                                                            val temporary = e !is SecurityException &&
                                                                (e !is DavException || e.status in listOf(404, 408, 412, 423, 429) || e.status >= 500)
                                                            val next = if (temporary) System.currentTimeMillis() +
                                                                minOf(300_000L, 1000L shl minOf(current.attempts + 1, 8)) +
                                                                kotlin.random.Random.nextLong(500) else null
                                                            dao.put(current.copy(error = e.message ?: "Transfer failed", attempts = current.attempts + 1,
                                                                nextAttempt = next, failedRevision = revision))
                                                        }
                                                        dao.document(operation.documentId)?.let { dao.put(it.copy(error = e.message)) }
                                                        dao.put(Event(connectionId = connection.id, message = "${operation.path}: ${e.message}", error = true))
                                                    }
                                                } finally { gate.withLock { transferring.remove(operation.documentId) } }
                                            }
                                        }
                                    } }.awaitAll()
                                }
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
                                } ?: return@connection successful
                                for (document in pinned) {
                                    currentCoroutineContext().ensureActive()
                                    if (document.directory) folders.add(document.path)
                                    else {
                                        val active = transfers.slots.withPermit { gate.withLock {
                                            if (dao.connection(connection.id)?.paused != false) return@withLock false
                                            val current = dao.document(document.id)
                                            if (current?.pinned == true && current.remote) {
                                                try {
                                                    ensureCached(current.id, allowStale = false, verifyContents = verifyContents,
                                                        requestOwner = requestOwner)
                                                } catch (e: Exception) {
                                                    if (e is kotlinx.coroutines.CancellationException || TransferPolicy.isDiskFull(e)) throw e
                                                    successful = false
                                                    val message = e.message ?: "Offline download failed"
                                                    dao.put(current.copy(error = message))
                                                    val detail = "${current.path}: $message"
                                                    pinFailure = detail
                                                    dao.put(Event(connectionId = connection.id, message = detail, error = true))
                                                }
                                            }
                                            true
                                        } }
                                        if (!active) return@connection successful
                                    }
                                }
                            }
                            val failed = dao.operations(connection.id).firstOrNull { it.error != null }
                            if (dao.operations(connection.id).any { operation -> operation.error == null &&
                                operation.id !in queuedIds }) requestSync(context)
                            for (document in dao.documents(connection.id).filter {
                                it.cached && !it.directory && !it.dirty && it.remote && !it.stale && it.contentHash != null &&
                                    it.etag != null && !it.etag.startsWith("W/") && it.contentEtag == it.etag
                            }) gate.withLock {
                                val current = dao.document(document.id)
                                if (current != null && !current.dirty && current.remote && !current.stale &&
                                    current.contentEtag == current.etag && current.contentHash == document.contentHash) {
                                    val cached = offline.content(current.id)
                                    if (cached.exists()) {
                                        // Compare observed dates before normalizing them; identical bytes can carry a local date edit.
                                        if (offline.sharedUri(current.id) != null && offline.changed(current.id, current.localModified, verifyContents) ||
                                            current.localModified != null && cached.modified() / 1000 != current.localModified / 1000 &&
                                                sha256(cached) == current.contentHash) {
                                            if (offline.sharedUri(current.id) != null)
                                                queueShared(current, cached.uri, current.contentEtag, current.contentHash)
                                            else stage(current, File(cached.uri.path!!), current.contentEtag, current.contentHash, publish = false)
                                            requestSync(context)
                                        } else {
                                            if (cached.canSetModified) check(cached.repairModified(current.modified, current.contentHash!!,
                                                current.localModified)) { "Cached file changed while repairing its date: ${current.path}" }
                                            if (offline.sharedUri(current.id) != null) offline.accept(current.id, current.contentHash!!)
                                            dao.put(current.copy(localModified = cached.modified()))
                                        }
                                    }
                                }
                            }
                            val error = failed?.let { "${it.path}: ${it.error}" } ?: pinFailure
                            if (error == null) dao.synced(connection.id, System.currentTimeMillis())
                            else dao.syncFailed(connection.id, error)
                        } catch (e: Exception) {
                            if (e is kotlinx.coroutines.CancellationException) throw e
                            if (TransferPolicy.isDiskFull(e)) throw e
                            successful = false
                            dao.syncFailed(connection.id, e.message)
                            dao.put(Event(connectionId = connection.id, message = e.message ?: "Synchronization failed", error = true))
                        }
                        successful
                    } }.awaitAll().all { it }
                }
                gate.withLock {
                    // A fixed 512 MiB budget applies only to clean, unpinned cache files.
                    val candidates = dao.evictionCandidates()
                    var total = candidates.sumOf { offline.content(it.id).let { file -> if (file.exists()) file.length() else 0 } }
                    candidates.forEach {
                        if (total > 512L * 1024 * 1024) {
                            val file = offline.content(it.id)
                            val size = file.length()
                            offline.delete(it.id)
                            total -= size; dao.put(it.copy(cached = false, contentEtag = null, contentHash = null))
                        }
                    }
                    dao.trimEvents(); notifyDocuments()
                }
                successful
            } catch (e: Exception) {
                if (e is kotlinx.coroutines.CancellationException) throw e
                if (TransferPolicy.isDiskFull(e)) {
                    storageError.value = e.message ?: "Storage is full. Free space, then select Sync now to resume."
                    return@withLock false
                }
                dao.connections().filter { offlineConnectionId == null || it.id == offlineConnectionId }
                    .forEach { dao.syncFailed(it.id, e.message ?: "Offline storage is unavailable") }
                dao.put(Event(connectionId = offlineConnectionId.orEmpty(), message = e.message ?: "Offline storage is unavailable", error = true))
                false
            } finally {
                withContext(NonCancellable) {
                    gate.withLock { busy.value = null }
                    // Retry queued work durably, including conflict copies created during this foreground pass.
                    if (offlineConnectionId != null) requestSync(context)
                }
            }
        }
    }

    private suspend fun execute(client: DavClient, queued: Operation) {
        val document = gate.withLock { dao.document(queued.documentId) } ?: throw IOException("Transfer metadata is missing")
        var operation = queued
        when (operation.kind) {
            "UPLOAD", "UPLOAD_VERIFY" -> {
                val hash = requireNotNull(document.contentHash) { "Missing upload checksum" }
                // Stage under the state mutex, release it for HTTP, then commit the confirmed revision under the mutex.
                val payload = gate.withLock {
                    val file = File(payloads, operation.payload ?: UUID.randomUUID().toString())
                    if (!file.exists() || sha256(file) != hash) {
                        val cached = localContent(document)
                        check(cached.exists() && sha256(cached) == hash) { "No intact local copy of the pending upload" }
                        if (file.exists()) retireOperation(operation.copy(source = null), document, null)
                        transfers.reserveDisk(file, Math.multiplyExact(cached.length(),
                            if (verifyUploads(document.connectionId)) 2 else 1)).use {
                            transfers.reserveSnapshot(file, cached.length())
                            try {
                                cached.copyTo(file, overwrite = true)
                                check(sha256(file) == hash) { "Local file changed while preparing upload; retry synchronization" }
                                operation = operation.copy(payload = file.name)
                                dao.put(operation)
                            } catch (e: Exception) { transfers.deleteSnapshot(file); throw e }
                        }
                    }
                    file
                }
                var modified = payload.lastModified()
                var serverChecksum: String? = null
                var tag: String?
                try { tag = client.upload(operation.path, payload, operation.baseEtag).also {
                    serverChecksum = it.checksum; if (it.modified > 0) modified = it.modified
                }.etag } catch (e: DavException) {
                    if (e.status != 412) throw e
                    val actual = client.stat(operation.path)
                    val remote = File(payloads, "${operation.id}.remote")
                    try {
                        val downloaded = if (actual == null) null else client.download(operation.path, remote, actual.etag, actual.size)
                        tag = downloaded?.etag ?: actual?.etag
                        val remoteHash = if (actual == null) null else sha256(remote)
                        when {
                            remoteHash == hash -> {
                                if (tag != null && downloaded!!.modified > 0 && downloaded.modified / 1000 != payload.lastModified() / 1000) {
                                    // Equal content does not acknowledge the desired date after a conditional-write rejection.
                                    tag = client.upload(operation.path, payload, tag).also {
                                        serverChecksum = it.checksum; if (it.modified > 0) modified = it.modified
                                    }.etag
                                } else {
                                    modified = downloaded!!.modified.takeIf { it > 0 } ?: modified
                                    serverChecksum = hash
                                }
                            }
                            actual == null -> tag = client.upload(operation.path, payload, null).also {
                                serverChecksum = it.checksum; if (it.modified > 0) modified = it.modified
                            }.etag
                            remoteHash == operation.baseHash && tag != null -> tag = client.upload(operation.path, payload, tag).also {
                                serverChecksum = it.checksum; if (it.modified > 0) modified = it.modified
                            }.etag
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
                                gate.withLock {
                                    val current = localContent(document)
                                    check(!current.exists() || sha256(current) == hash) {
                                        "Local file changed during conflict handling; both revisions are retained for retry"
                                    }
                                    val conflict = Document(UUID.randomUUID().toString(), document.connectionId, path, false,
                                        remote = false, pinned = true)
                                    stage(conflict, payload, null, null)
                                    db.runInTransaction {
                                        dao.put(document.copy(dirty = false, cached = false, contentEtag = null, contentHash = null,
                                            etag = tag, size = remote.length(), modified = downloaded?.modified ?: actual.modified,
                                            remote = true, error = "Local edit preserved as $name"))
                                        dao.removeOperation(operation.id)
                                        dao.put(Event(connectionId = document.connectionId, message = "Conflict preserved: $name"))
                                    }
                                    offline.delete(document.id)
                                    retireOperation(operation, document, hash)
                                }
                                return
                            }
                        }
                    } finally { remote.delete() }
                }
                if (serverChecksum != null && serverChecksum != hash) {
                    gate.withLock { dao.put(operation.copy(kind = "UPLOAD_VERIFY")) }
                    throw IOException("Upload verification failed: server checksum differs. Pending bytes are retained; Sync now retries.")
                }
                if (verifyUploads(document.connectionId) && serverChecksum == null || tag == null || tag.startsWith("W/")) {
                    val verification = File(payloads, "${operation.id}.verify")
                    try {
                        val downloaded = client.download(operation.path, verification, tag)
                        if (sha256(verification) != hash) {
                            gate.withLock { dao.put(operation.copy(kind = "UPLOAD_VERIFY")) }
                            throw IOException("Upload verification failed: server bytes differ. Pending bytes are retained; Sync now retries.")
                        }
                        tag = downloaded.etag ?: tag
                        if (downloaded.modified > 0) modified = downloaded.modified
                    } finally { verification.delete() }
                }
                currentCoroutineContext().ensureActive()
                gate.withLock {
                    val current = localContent(document)
                    if (offline.sharedUri(document.id) != null && current.exists() &&
                        (sha256(current) != hash || current.modified() / 1000 != payload.lastModified() / 1000)) {
                        // A file manager saved another revision while the immutable upload was in flight.
                        val base = dao.document(document.id)!!.copy(remote = true, dirty = false, etag = tag,
                            contentEtag = tag, contentHash = hash, modified = modified, localModified = payload.lastModified(),
                            stale = false, error = null)
                        db.runInTransaction { dao.put(base); dao.removeOperation(operation.id) }
                        queueShared(base, current.uri, tag, hash)
                    } else {
                        if (offline.sharedUri(document.id) != null && current.exists() && sha256(current) == hash) {
                            if (current.canSetModified) check(current.repairModified(modified, hash, payload.lastModified())) {
                                "Offline file changed while preserving its date"
                            }
                            offline.accept(document.id, hash)
                        } else {
                            val temporary = File(content, "${document.id}.staged")
                            val source = operation.source?.let(Uri::parse)?.takeIf { it.scheme == "file" }?.path?.let(::File)
                            if (source?.exists() == true && sha256(source) == hash)
                                check(source.renameTo(temporary)) { "Cannot publish uploaded cache" }
                            else transfers.reserveDisk(temporary, payload.length()).use { payload.copyTo(temporary, overwrite = true) }
                            check(temporary.setLastModified(modified)) { "Cannot preserve uploaded file date" }
                            offline.replace(document, dao.connection(document.connectionId)!!, temporary)
                        }
                        db.runInTransaction {
                            dao.put(dao.document(document.id)!!.copy(remote = true, dirty = false, etag = tag, contentEtag = tag,
                                contentHash = hash, size = payload.length(), modified = modified, stale = false, error = null,
                                localModified = offline.content(document.id).modified()))
                            dao.removeOperation(operation.id)
                        }
                    }
                    retireOperation(operation, document, hash)
                }
            }
            "MKCOL" -> {
                try { client.mkdir(operation.path) } catch (e: DavException) {
                    if (e.status != 405 || client.stat(operation.path, true)?.directory != true) throw e
                }
                gate.withLock { db.runInTransaction { dao.put(document.copy(remote = true, error = null)); dao.removeOperation(operation.id) } }
            }
            "DELETE" -> {
                client.delete(operation.path, operation.baseEtag!!)
                gate.withLock {
                    db.runInTransaction { dao.removeOperation(operation.id); dao.removeDocument(document.id) }
                    offline.delete(document.id)
                }
            }
            "MOVE" -> {
                val destination = operation.destination!!
                gate.withLock {
                    val occupied = dao.documentAt(document.connectionId, destination)
                    require(occupied == null || occupied.id == document.id || !occupied.cached && occupied.remote &&
                        !occupied.directory && occupied.etag == operation.baseEtag && occupied.id !in openEditors &&
                        dao.documentOperations(occupied.id).isEmpty()) { "Another file already uses the rename destination" }
                }
                val source = client.stat(operation.path)
                if (source != null) client.move(operation.path, destination, operation.baseEtag!!)
                else require(client.stat(destination)?.etag == operation.baseEtag) { "Cannot verify interrupted rename" }
                gate.withLock {
                    offline.rename(document.copy(path = destination))
                    db.runInTransaction {
                        dao.put(dao.document(document.id)!!.copy(path = destination, error = null))
                        dao.removeOperation(operation.id)
                    }
                }
            }
        }
        dao.put(Event(connectionId = document.connectionId,
            message = "${operation.kind.substringBefore('_').lowercase().replaceFirstChar(Char::uppercase)}: ${document.name}"))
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
