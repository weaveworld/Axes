package org.weaveworld.axes

import android.content.Context
import android.content.ContextWrapper
import android.net.Uri
import android.provider.DocumentsContract
import androidx.room.Room
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import okhttp3.mockwebserver.Dispatcher
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.mockwebserver.RecordedRequest
import org.json.JSONObject
import org.junit.After
import org.junit.Assert.*
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith
import java.io.File
import java.time.Instant
import java.time.ZoneOffset
import java.time.format.DateTimeFormatter
import java.util.Locale
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap

/** Requires a real local folder grant; pass sharedOfflineTree after selecting that folder on a disposable device. */
@RunWith(AndroidJUnit4::class)
class OfflineChangesTest {
    @Test fun backgroundMetadataHintsKeepManualAndExpiredContentAudits() = runBlocking(Dispatchers.IO) {
        val uri = create(folder, "audit.txt", "first")
        assertTrue(repository.sync(connectionId))
        assertTrue(repository.sync())
        val document = database.dao().documentAt(connectionId, "audit.txt")!!
        val cached = repository.cachedFile(document.id)
        org.junit.Assume.assumeTrue(cached.canSetModified)
        val modified = cached.modified()
        val stateFile = File(context.filesDir, "offline.json")
        val checked = JSONObject(stateFile.readText()).getJSONObject("files").getJSONObject(document.id).getLong("checkedAt")
        assertTrue(repository.sync(background = true))
        assertEquals(checked, JSONObject(stateFile.readText()).getJSONObject("files").getJSONObject(document.id).getLong("checkedAt"))
        context.contentResolver.openOutputStream(uri, "wt")!!.use { it.write("other".toByteArray()) }
        assertTrue(cached.repairModified(modified, sha256(cached)))
        assertTrue(repository.sync(background = true))
        assertEquals("first", files["audit.txt"]!!.first)
        val expired = JSONObject(stateFile.readText())
        expired.getJSONObject("files").getJSONObject(document.id).put("checkedAt", System.currentTimeMillis() + 86_400_000)
        stateFile.writeText(expired.toString())
        assertTrue(OfflineCache(context).changed(document.id, modified, verifyContents = false))
        expired.getJSONObject("files").getJSONObject(document.id).put("checkedAt", 0)
        stateFile.writeText(expired.toString())
        assertTrue(OfflineCache(context).changed(document.id, modified, verifyContents = false))
        assertTrue(repository.sync(retryPending = true))
        assertEquals("other", files["audit.txt"]!!.first)
    }

    private lateinit var context: Context
    private lateinit var database: AxesDatabase
    private lateinit var repository: Repository
    private lateinit var server: MockWebServer
    private lateinit var connectionId: String
    private lateinit var folder: Uri
    private val files = ConcurrentHashMap<String, Pair<String, String>>()
    private val modified = ConcurrentHashMap<String, Long>()
    private val httpDate = DateTimeFormatter.ofPattern("EEE, dd MMM yyyy HH:mm:ss 'GMT'", Locale.US).withZone(ZoneOffset.UTC)
    private val directories = ConcurrentHashMap.newKeySet<String>().apply { add("") }
    private val requests = java.util.Collections.synchronizedList(mutableListOf<String>())
    private val extraFiles = mutableListOf<Uri>()
    @Volatile private var rejectWrites = false

    @Before fun start() = runBlocking(Dispatchers.IO) {
        val tree = InstrumentationRegistry.getArguments().getString("sharedOfflineTree")
        org.junit.Assume.assumeTrue("Select a local offline folder first and pass sharedOfflineTree", tree != null)
        val app = InstrumentationRegistry.getInstrumentation().targetContext
        val sandbox = File(app.cacheDir, "offline-changes-${UUID.randomUUID()}").apply { mkdirs() }
        context = object : ContextWrapper(app) { override fun getFilesDir(): File = sandbox }
        database = Room.databaseBuilder(context, AxesDatabase::class.java, File(sandbox, "test.db").absolutePath).build()
        repository = Repository(context, database, CredentialVault(context))
        server = MockWebServer()
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse {
                val path = request.requestUrl!!.pathSegments.filter(String::isNotEmpty).joinToString("/")
                requests.add("${request.method} $path")
                if (rejectWrites && request.method in listOf("PUT", "MKCOL")) return MockResponse().setResponseCode(503)
                val current = files[path]
                return when (request.method) {
                    "PROPFIND" -> {
                        if (current == null && path !in directories) return MockResponse().setResponseCode(404)
                        val paths = listOf(path) + if (request.getHeader("Depth") == "0") emptyList() else
                            (directories + files.keys).filter { it.isNotEmpty() && it.substringBeforeLast('/', "") == path }.sorted()
                        MockResponse().setResponseCode(207).setBody("<d:multistatus xmlns:d='DAV:'>" + paths.joinToString("") {
                            val href = server.url("/").newBuilder().addPathSegments(it).build().encodedPath.replace("&", "&amp;")
                            "<d:response><d:href>$href</d:href><d:propstat><d:prop><d:resourcetype>" +
                                (if (it in directories) "<d:collection/>" else "") + "</d:resourcetype>" +
                                "<d:getetag>${files[it]?.second?.replace("\"", "&quot;").orEmpty()}</d:getetag>" +
                                "<d:getcontentlength>${files[it]?.first?.toByteArray()?.size ?: 0}</d:getcontentlength>" +
                                (modified[it]?.let { date -> "<d:getlastmodified>${httpDate.format(Instant.ofEpochMilli(date))}</d:getlastmodified>" } ?: "") +
                                "</d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>"
                        } + "</d:multistatus>")
                    }
                    "MKCOL" -> when {
                        path in directories -> MockResponse().setResponseCode(405)
                        path.substringBeforeLast('/', "") !in directories -> MockResponse().setResponseCode(409)
                        else -> { directories.add(path); MockResponse().setResponseCode(201) }
                    }
                    "PUT" -> when {
                        path.substringBeforeLast('/', "") !in directories -> MockResponse().setResponseCode(409)
                        request.getHeader("If-None-Match") == "*" && current != null ||
                            request.getHeader("If-Match")?.let { it != current?.second } == true -> MockResponse().setResponseCode(412)
                        else -> {
                            val tag = "\"${UUID.randomUUID()}\""
                            files[path] = request.body.readUtf8() to tag
                            request.getHeader("Last-Modified")?.let {
                                modified[path] = Instant.from(httpDate.parse(it)).toEpochMilli()
                            }
                            MockResponse().setResponseCode(201).setHeader("ETag", tag)
                        }
                    }
                    "GET" -> if (current == null) MockResponse().setResponseCode(404) else
                        MockResponse().setBody(current.first).setHeader("ETag", current.second).apply {
                            modified[path]?.let { setHeader("Last-Modified", httpDate.format(Instant.ofEpochMilli(it))) }
                        }
                    else -> MockResponse().setResponseCode(405)
                }
            }
        }
        server.start()
        connectionId = repository.addConnection("Offline import test", server.url("/").toString(), "", "")
        repository.configureOfflineFolder(Uri.parse(tree))
        folder = repository.offline.folder(database.dao().connection(connectionId)!!, "")
    }

    @After fun stop() {
        if (::server.isInitialized) server.shutdown()
        if (::database.isInitialized) database.close()
        if (::folder.isInitialized) DocumentsContract.deleteDocument(context.contentResolver, folder)
        extraFiles.forEach { DocumentsContract.deleteDocument(context.contentResolver, it) }
        if (::context.isInitialized) context.filesDir.deleteRecursively()
    }

    private fun create(parent: Uri, name: String, text: String? = null): Uri {
        val uri = DocumentsContract.createDocument(context.contentResolver, parent,
            if (text == null) DocumentsContract.Document.MIME_TYPE_DIR else
                if (name.endsWith(".ffs_db")) "application/octet-stream" else "text/plain", name)!!
        if (text != null) context.contentResolver.openOutputStream(uri, "wt")!!.use { it.write(text.toByteArray()) }
        return uri
    }

    @Test fun sharedImportsOnlyDuplicateFilesWithinTheSnapshotBudget() = runBlocking(Dispatchers.IO) {
        val defaults = repository.transfers
        try {
            repository.configureTransfers(3, defaults.minimumFreeBytes, 3 * 32768)
            repeat(20) { create(folder, "batch-$it.txt", "x".repeat(32768)) }
            create(folder, "sync.ffs_db", "ignore control file")
            val temporary = create(folder, "RecycleBin~1.ffs_tmp")
            create(temporary, "ignore.txt", "ignore temporary tree")
            rejectWrites = true
            assertFalse(repository.sync(connectionId))
            val operations = database.dao().operations(connectionId)
            assertEquals(20, operations.size)
            assertTrue(operations.all { it.source?.startsWith("content:") == true })
            assertEquals(3, operations.count { it.payload != null })
            assertTrue(File(context.filesDir, "content").listFiles()!!.isEmpty())
            assertEquals(3 * 32768L, File(context.filesDir, "pending").listFiles()!!.sumOf(File::length))
            operations.forEach { assertEquals(32768, repository.cachedFile(it.documentId).length()) }
            repository = Repository(context, database, CredentialVault(context))
            rejectWrites = false
            repeat(20) { if (database.dao().operations(connectionId).isNotEmpty()) repository.sync() }
            assertTrue(database.dao().operations(connectionId).isEmpty())
            assertEquals(20, files.size)
            assertFalse(files.containsKey("sync.ffs_db"))
        } finally { repository.configureTransfers(defaults.maximumTransfers, defaults.minimumFreeBytes, defaults.maximumSnapshotBytes) }
    }

    @Test fun anotherSharedEditDuringUploadIsKeptAndQueuedForTheNextVersion() = runBlocking(Dispatchers.IO) {
        val uri = create(folder, "changing.txt", "first bytes")
        val started = java.util.concurrent.CountDownLatch(1)
        val release = java.util.concurrent.CountDownLatch(1)
        val dispatcher = server.dispatcher
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse {
                if (request.method == "PUT") {
                    started.countDown(); check(release.await(15, java.util.concurrent.TimeUnit.SECONDS))
                }
                return dispatcher.dispatch(request)
            }
        }
        val syncing = async { repository.sync(connectionId) }
        try {
            assertTrue(started.await(10, java.util.concurrent.TimeUnit.SECONDS))
            context.contentResolver.openOutputStream(uri, "wt")!!.use { it.write("new local bytes".toByteArray()) }
        } finally { release.countDown() }
        assertTrue(withTimeout(20_000) { syncing.await() })
        val document = database.dao().documentAt(connectionId, "changing.txt")!!
        assertTrue(document.dirty)
        assertEquals("new local bytes", repository.cachedFile(document.id).readText())
        assertEquals("first bytes", files["changing.txt"]!!.first)
        assertTrue(repository.sync())
        assertEquals("new local bytes", files["changing.txt"]!!.first)
        assertEquals(uri, repository.offline.sharedUri(document.id))
        assertTrue(database.dao().operations(connectionId).isEmpty())
    }

    @Test fun sharedFileDatesAreRepairedOnlyForMatchingContents() = runBlocking(Dispatchers.IO) {
        val uri = create(folder, "dated.txt", "same bytes")
        val file = CachedContent(context, uri)
        val hash = sha256(file)
        val date = java.time.Instant.parse("2001-02-03T04:05:06Z").toEpochMilli()
        if (!file.canSetModified) {
            val before = file.modified()
            assertFalse(file.repairModified(date, hash))
            assertEquals(before, file.modified())
            assertEquals("same bytes", file.readText())
            return@runBlocking
        }
        assertTrue(file.repairModified(date, hash))
        assertEquals(date, file.modified())
        context.contentResolver.openOutputStream(uri, "wt")!!.use { it.write("new local bytes".toByteArray()) }
        val localDate = file.modified()
        assertFalse(file.repairModified(date, hash))
        assertEquals(localDate, file.modified())
        assertEquals("new local bytes", file.readText())
    }

    @Test fun importsNestedFoldersAndFilesWithoutPropagatingMissingCache() = runBlocking(Dispatchers.IO) {
        files["original.txt"] = "keep on server" to "\"base\""
        repository.refresh(connectionId, "")
        val original = database.dao().documentAt(connectionId, "original.txt")!!
        repository.pin(original.id, true)
        assertTrue(repository.sync())
        val project = create(folder, "Projects")
        create(project, "Empty")
        val more = create(project, "More")
        val unicode = create(more, "Résumé & notes.txt", "nested bytes")
        val local = create(folder, "new.txt", "local bytes")
        val root = repository.offline.root!!
        val outsideName = "outside-${UUID.randomUUID()}.txt"
        extraFiles.add(create(DocumentsContract.buildDocumentUriUsingTree(root,
            DocumentsContract.getTreeDocumentId(root)), outsideName, "outside connection"))
        if (!repository.sync(connectionId)) fail(database.dao().connection(connectionId)!!.error)
        assertEquals("nested bytes", files["Projects/More/Résumé & notes.txt"]!!.first)
        assertEquals("local bytes", files["new.txt"]!!.first)
        assertTrue(directories.containsAll(listOf("Projects", "Projects/More", "Projects/Empty")))
        assertEquals(unicode, repository.offline.sharedUri(database.dao().documentAt(connectionId, "Projects/More/Résumé & notes.txt")!!.id))
        assertEquals(local, repository.offline.sharedUri(database.dao().documentAt(connectionId, "new.txt")!!.id))
        val writes = requests.count { it.startsWith("PUT ") || it.startsWith("MKCOL ") }
        assertTrue(repository.sync(connectionId))
        assertEquals(writes, requests.count { it.startsWith("PUT ") || it.startsWith("MKCOL ") })
        context.contentResolver.openOutputStream(local, "wt")!!.use { it.write("shared edit".toByteArray()) }
        files["Projects/More/remote.txt"] = "remote bytes" to "\"remote\""
        assertTrue(repository.sync(connectionId))
        assertEquals("shared edit", files["new.txt"]!!.first)
        assertEquals("remote bytes", repository.cachedFile(database.dao().documentAt(connectionId, "Projects/More/remote.txt")!!.id).readText())
        DocumentsContract.deleteDocument(context.contentResolver, repository.offline.sharedUri(original.id)!!)
        if (!repository.sync(connectionId)) fail(database.dao().connection(connectionId)!!.error)
        assertEquals("keep on server", files["original.txt"]!!.first)
        assertEquals("keep on server", repository.cachedFile(original.id).readText())
        DocumentsContract.deleteDocument(context.contentResolver, more)
        if (!repository.sync(connectionId)) fail(database.dao().connection(connectionId)!!.error)
        assertEquals("nested bytes", files["Projects/More/Résumé & notes.txt"]!!.first)
        assertEquals("remote bytes", repository.cachedFile(database.dao().documentAt(connectionId, "Projects/More/remote.txt")!!.id).readText())
        assertFalse(files.containsKey(outsideName))
        assertTrue(requests.none { it.startsWith("DELETE ") })
    }

    @Test fun queuedImportsRecoverWithoutScanningAgain() = runBlocking(Dispatchers.IO) {
        val project = create(folder, "Batch")
        val nested = create(project, "Nested")
        val uri = create(nested, "queued.txt", "durable local bytes")
        val source = CachedContent(context, uri)
        val date = Instant.parse("2001-02-03T04:05:06Z").toEpochMilli()
        if (source.canSetModified) assertTrue(source.repairModified(date, sha256(source)))
        val originalDate = source.modified() / 1000 * 1000
        rejectWrites = true
        assertFalse(repository.sync(connectionId))
        val document = database.dao().documentAt(connectionId, "Batch/Nested/queued.txt")!!
        val operations = database.dao().operations(connectionId)
        assertEquals(3, operations.size)
        assertTrue(document.pinned && document.cached && document.dirty)
        assertEquals(uri, repository.offline.sharedUri(document.id))
        assertEquals("durable local bytes", repository.cachedFile(document.id).readText())
        assertEquals(originalDate, repository.cachedFile(document.id).modified() / 1000 * 1000)
        // Simulate process death after committing the upload payload, before storing its shared binding/cache copy.
        val metadata = File(context.filesDir, "offline.json")
        val state = JSONObject(metadata.readText())
        state.getJSONObject("files").remove(document.id)
        metadata.writeText(state.toString())
        File(context.filesDir, "content/${document.id}").delete()
        operations.forEach { database.dao().put(it.copy(created = 1234)) } // Same-millisecond parents must precede children.
        create(folder, "not-scanned.txt", "not authorized for import")
        repository = Repository(context, database, CredentialVault(context))
        assertEquals("durable local bytes", repository.cachedFile(document.id).readText())
        assertEquals(operations.map { it.id }.toSet(), database.dao().operations(connectionId).map { it.id }.toSet())
        assertEquals(uri, repository.offline.sharedUri(document.id))
        rejectWrites = false
        assertTrue(repository.sync())
        assertEquals("durable local bytes", files["Batch/Nested/queued.txt"]!!.first)
        assertEquals(originalDate, modified["Batch/Nested/queued.txt"])
        assertTrue(database.dao().operations(connectionId).isEmpty())
        assertFalse(files.containsKey("not-scanned.txt"))
        assertFalse(File(context.filesDir, "content/${document.id}").exists())
        repository.pause(connectionId)
        assertFalse(repository.sync(connectionId))
        assertNull(database.dao().documentAt(connectionId, "not-scanned.txt"))
    }

    @Test fun sharedDateOnlyChangesUploadAndRemoteDateChangesApply() = runBlocking(Dispatchers.IO) {
        val date = Instant.parse("2001-02-03T04:05:06Z").toEpochMilli()
        files["remote.txt"] = "remote bytes" to "\"version\""
        modified["remote.txt"] = date
        repository.refresh(connectionId, "")
        val document = database.dao().documentAt(connectionId, "remote.txt")!!
        repository.pin(document.id, true)
        assertTrue(repository.sync())
        val cached = repository.cachedFile(document.id)
        assertEquals(date, database.dao().document(document.id)!!.modified)
        if (cached.canSetModified) {
            assertEquals(date, cached.modified())
            assertTrue(cached.repairModified(date - 86_400_000, sha256(cached)))
        }
        assertTrue(repository.sync(connectionId))
        if (cached.canSetModified) {
            assertEquals(date - 86_400_000, cached.modified())
            assertEquals(date - 86_400_000, modified["remote.txt"])
        }
        requests.clear()
        modified["remote.txt"] = date + 2_000 // A server-side touch can retain the same ETag and bytes.
        assertTrue(repository.sync(connectionId))
        assertEquals(date + 2_000, database.dao().document(document.id)!!.modified)
        if (cached.canSetModified) assertEquals(date + 2_000, cached.modified())
        assertEquals("remote bytes", cached.readText())
        assertTrue(requests.none { it.startsWith("PUT ") })
    }

    @Test fun sharedEarlierDateOnlyUploadSurvivesRestart() = runBlocking(Dispatchers.IO) {
        val original = Instant.parse("2024-01-02T03:04:05Z").toEpochMilli()
        val earlier = Instant.parse("2001-02-03T04:05:06Z").toEpochMilli()
        files["dated.txt"] = "same bytes" to "\"base\""
        modified["dated.txt"] = original
        repository.refresh(connectionId, "")
        val document = database.dao().documentAt(connectionId, "dated.txt")!!
        repository.pin(document.id, true)
        assertTrue(repository.sync())
        val cached = repository.cachedFile(document.id)
        org.junit.Assume.assumeTrue(cached.canSetModified)
        database.dao().put(database.dao().document(document.id)!!.copy(localModified = null))
        val stateFile = File(context.filesDir, "offline.json")
        val legacyState = JSONObject(stateFile.readText())
        legacyState.getJSONObject("files").getJSONObject(document.id).remove("modified")
        stateFile.writeText(legacyState.toString())
        repository = Repository(context, database, CredentialVault(context))
        assertTrue(cached.repairModified(earlier, sha256(cached)))
        rejectWrites = true
        assertFalse(repository.sync(connectionId))
        val operation = database.dao().documentOperations(document.id).single()
        assertEquals(earlier, File(context.filesDir, "pending/${operation.payload}").lastModified())
        repository = Repository(context, database, CredentialVault(context))
        assertEquals(operation, database.dao().documentOperations(document.id).single())
        rejectWrites = false
        assertTrue(repository.sync(connectionId))
        assertEquals(earlier, modified["dated.txt"])
        assertEquals("same bytes", cached.readText())
        assertTrue(database.dao().documentOperations(document.id).isEmpty())
        requests.clear()
        assertTrue(repository.sync(connectionId))
        assertTrue(requests.none { it.startsWith("PUT ") })
    }

    @Test fun preservesServerCollisionsAndSharedEditsAsConflictCopies() = runBlocking(Dispatchers.IO) {
        files["collision.txt"] = "remote original" to "\"base\""
        repository.refresh(connectionId, "") // Knowing an online filename alone does not authorize replacing its bytes.
        create(folder, "collision.txt", "local addition")
        assertTrue(repository.sync(connectionId))
        assertTrue(repository.sync()) // The durable follow-up pass uploads the newly created conflict operation.
        assertEquals("remote original", files["collision.txt"]!!.first)
        assertEquals("local addition", files["collision.conflict.txt"]!!.first)
        val document = database.dao().documentAt(connectionId, "collision.txt")!!
        assertEquals("remote original", repository.cachedFile(document.id).readText())
        context.contentResolver.openOutputStream(repository.offline.sharedUri(document.id)!!, "wt")!!.use {
            it.write("local edit".toByteArray())
        }
        files["collision.txt"] = "remote edit" to "\"changed\""
        assertTrue(repository.sync(connectionId)); assertTrue(repository.sync())
        assertEquals("remote edit", files["collision.txt"]!!.first)
        assertEquals("local edit", files["collision.conflict.2.txt"]!!.first)
        assertTrue(database.dao().operations(connectionId).isEmpty())
    }

    @Test fun rescanningPendingCreationPreservesItsCreatePrecondition() = runBlocking(Dispatchers.IO) {
        create(folder, "unseen.txt", "local addition")
        rejectWrites = true
        assertFalse(repository.sync(connectionId))
        val document = database.dao().documentAt(connectionId, "unseen.txt")!!
        files["unseen.txt"] = "remote survivor" to "\"arrived\""
        repository.refresh(connectionId, "")
        val metadata = File(context.filesDir, "offline.json")
        val state = JSONObject(metadata.readText())
        state.getJSONObject("files").remove(document.id)
        metadata.writeText(state.toString())
        repository = Repository(context, database, CredentialVault(context))
        rejectWrites = false
        assertTrue(repository.sync(connectionId)); assertTrue(repository.sync())
        assertEquals("remote survivor", files["unseen.txt"]!!.first)
        assertEquals("local addition", files["unseen.conflict.txt"]!!.first)
    }

    @Test fun offlineButtonScansAndUploadsSelectedConnection() = runBlocking(Dispatchers.IO) {
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val app = context.applicationContext as AxesApplication
        val repo = app.repository
        repo.configureOfflineFolder(repository.offline.root!!)
        val cid = repo.addConnection("A offline import UI", server.url("/").toString(), "", "")
        var browser: android.app.Activity? = null
        try {
            val uri = create(repo.offline.folder(repo.dao.connection(cid)!!, ""), "from-file-manager.txt", "from the Offline tab")
            browser = instrumentation.startActivitySync(android.content.Intent(app, MainActivity::class.java).addFlags(
                android.content.Intent.FLAG_ACTIVITY_NEW_TASK or android.content.Intent.FLAG_ACTIVITY_CLEAR_TASK))
            for (label in listOf("Offline", "Sync offline changes")) {
                var clicked = false
                withTimeout(10_000) {
                    while (!clicked) {
                        var target: android.view.accessibility.AccessibilityNodeInfo? = null
                        val nodes = ArrayDeque<android.view.accessibility.AccessibilityNodeInfo>()
                        instrumentation.uiAutomation.rootInActiveWindow?.let(nodes::add)
                        while (nodes.isNotEmpty() && target == null) {
                            val node = nodes.removeFirst()
                            if (node.text?.toString() == label || node.contentDescription?.toString() == label) target = node
                            else for (index in 0 until node.childCount) node.getChild(index)?.let(nodes::add)
                        }
                        while (target?.isClickable == false) target = target?.parent
                        clicked = target?.isEnabled == true &&
                            target.performAction(android.view.accessibility.AccessibilityNodeInfo.ACTION_CLICK)
                        if (!clicked) delay(100)
                    }
                }
            }
            withTimeout(10_000) { while (files["from-file-manager.txt"]?.first != "from the Offline tab") delay(50) }
            assertEquals(uri, repo.offline.sharedUri(repo.dao.documentAt(cid, "from-file-manager.txt")!!.id))
        } finally {
            instrumentation.runOnMainSync { browser?.finish() }
            repo.removeConnection(cid)
        }
    }
}
