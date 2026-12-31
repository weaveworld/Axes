package org.weaveworld.axes

import android.content.Context
import android.content.ContextWrapper
import androidx.room.Room
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.async
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import okhttp3.mockwebserver.Dispatcher
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.mockwebserver.RecordedRequest
import org.junit.After
import org.junit.Assert.*
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith
import java.io.File
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

@RunWith(AndroidJUnit4::class)
class RepositoryTest {
    @Test fun freeUploadSlotIsRefilledBeforeSlowPeersFinish() = runBlocking(Dispatchers.IO) {
        val source = File(context.filesDir, "pool-source").apply { writeText("bytes") }
        repeat(5) { repository.importFile(connectionId, "", "pool-$it.txt", source) }
        val firstTwo = java.util.concurrent.atomic.AtomicInteger()
        val fourth = CountDownLatch(1)
        val release = CountDownLatch(1)
        val dispatcher = server.dispatcher
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse {
                if (request.method == "PUT") {
                    val count = firstTwo.incrementAndGet()
                    if (count <= 2) check(release.await(15, TimeUnit.SECONDS))
                    if (count >= 4) fourth.countDown()
                }
                return dispatcher.dispatch(request)
            }
        }
        val syncing = async { repository.sync() }
        try { assertTrue(fourth.await(10, TimeUnit.SECONDS)) } finally { release.countDown() }
        assertTrue(withTimeout(20_000) { syncing.await() })
        assertEquals(5, files.size)
    }

    @Test fun anotherConnectionUsesAFreeSlotWhileItsPeerStillHasBlockedUploads() = runBlocking(Dispatchers.IO) {
        val second = repository.addConnection("Z second connection", server.url("/").toString(), "", "")
        val source = File(context.filesDir, "fair-source").apply { writeText("bytes") }
        repeat(8) { repository.importFile(connectionId, "", "main-$it.txt", source) }
        repository.importFile(second, "", "other.txt", source)
        val main = java.util.concurrent.atomic.AtomicInteger()
        val other = CountDownLatch(1)
        val release = CountDownLatch(1)
        val dispatcher = server.dispatcher
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse {
                if (request.method == "PUT" && request.path == "/other.txt") other.countDown()
                if (request.method == "PUT" && request.path!!.startsWith("/main-") && main.incrementAndGet() <= 2)
                    check(release.await(15, TimeUnit.SECONDS))
                return dispatcher.dispatch(request)
            }
        }
        val syncing = async { repository.sync() }
        try { assertTrue(other.await(10, TimeUnit.SECONDS)) } finally { release.countDown() }
        assertTrue(withTimeout(20_000) { syncing.await() })
        assertEquals(9, files.size)
        assertTrue(database.dao().operations(second).isEmpty())
    }

    @Test fun retryStateAndSnapshotSurviveRestartAndManualRetry() = runBlocking(Dispatchers.IO) {
        val source = File(context.filesDir, "retry-source").apply { writeText("pending bytes") }
        repository.importFile(connectionId, "", "retry.txt", source)
        rejectUploads = true
        assertFalse(repository.sync())
        val operation = database.dao().operations(connectionId).single()
        assertTrue(operation.nextAttempt!! > System.currentTimeMillis())
        val payload = File(context.filesDir, "pending/${operation.payload}")
        assertEquals("pending bytes", payload.readText())
        database.close()
        database = Room.databaseBuilder(context, AxesDatabase::class.java, File(context.filesDir, "test.db").absolutePath).build()
        repository = Repository(context, database, CredentialVault(context))
        assertEquals(operation, database.dao().operations(connectionId).single())
        rejectUploads = false
        synchronized(requests) { requests.clear() }
        repository.sync(background = true)
        assertFalse(requests.contains("PUT retry.txt"))
        assertTrue(payload.exists())
        assertTrue(repository.sync(retryPending = true, background = true))
        assertEquals("pending bytes", files["retry.txt"]!!.first)
        assertTrue(database.dao().operations(connectionId).isEmpty())
    }

    @Test fun largeExplicitDeletionBatchNeedsReviewAcrossRestart() = runBlocking(Dispatchers.IO) {
        repeat(20) { files["delete-$it.txt"] = "keep" to "\"version-$it\"" }
        repository.refresh(connectionId, "")
        database.dao().documents(connectionId).forEach { document ->
            database.dao().put(Operation(UUID.randomUUID().toString(), document.id, connectionId, "DELETE", document.path,
                baseEtag = document.etag))
        }
        assertFalse(repository.sync())
        assertEquals(20, files.size)
        val review = database.dao().operations(connectionId)
        assertTrue(review.all { it.reviewRequired && !it.deletionApproved })
        database.close()
        database = Room.databaseBuilder(context, AxesDatabase::class.java, File(context.filesDir, "test.db").absolutePath).build()
        repository = Repository(context, database, CredentialVault(context))
        assertEquals(review, database.dao().operations(connectionId))
        assertFalse(repository.sync())
        repository.approveDeletions(review)
        assertTrue(repository.sync())
        assertTrue(files.isEmpty())
        assertTrue(database.dao().operations(connectionId).isEmpty())
    }

    private lateinit var context: Context
    private lateinit var database: AxesDatabase
    private lateinit var repository: Repository
    private lateinit var server: MockWebServer
    private lateinit var connectionId: String
    private val files = ConcurrentHashMap<String, Pair<String, String>>()
    private val modified = ConcurrentHashMap<String, Long>()
    private val dateFormat = java.time.format.DateTimeFormatter.ofPattern("EEE, dd MMM yyyy HH:mm:ss 'GMT'", java.util.Locale.US)
        .withZone(java.time.ZoneOffset.UTC)
    private val requests = mutableListOf<String>()
    @Volatile private var rejectUploads = false
    @Volatile private var failDownloads = false
    @Volatile private var failedPath: String? = null
    @Volatile private var shortBody = false
    @Volatile private var deferred = false
    @Volatile private var dropPutResponse = false

    @Before fun start() = runBlocking(Dispatchers.IO) {
        val app = InstrumentationRegistry.getInstrumentation().targetContext
        val folder = File(app.cacheDir, "repository-test-${UUID.randomUUID()}").apply { mkdirs() }
        context = object : ContextWrapper(app) { override fun getFilesDir(): File = folder }
        database = Room.databaseBuilder(context, AxesDatabase::class.java, File(folder, "test.db").absolutePath).build()
        repository = Repository(context, database, CredentialVault(context))
        server = MockWebServer()
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse {
                val path = request.requestUrl!!.pathSegments.filter(String::isNotEmpty).joinToString("/")
                synchronized(requests) { requests.add("${request.method} $path") }
                if (request.method == "PUT" && rejectUploads) return MockResponse().setResponseCode(503)
                val current = files[path]
                return when (request.method) {
                    "PROPFIND" -> {
                        if (request.getHeader("Depth") == "0") {
                            if (path.isEmpty()) MockResponse().setResponseCode(207).setBody("<d:multistatus xmlns:d='DAV:'/>")
                            else if (current == null) MockResponse().setResponseCode(404)
                            else listing(listOf(path))
                        } else listing(files.keys.toList())
                    }
                    "GET" -> if (failDownloads || path == failedPath) MockResponse().setResponseCode(503)
                        else if (current == null) MockResponse().setResponseCode(404)
                        else MockResponse().setHeader("ETag", current.second).setBody(if (shortBody) current.first.take(3) else current.first).apply {
                            modified[path]?.let { setHeader("Last-Modified", dateFormat.format(java.time.Instant.ofEpochMilli(it))) }
                        }
                    "PUT" -> {
                        if (deferred) return MockResponse().setResponseCode(202)
                        val precondition = request.getHeader("If-Match")
                        if (precondition != null && precondition != current?.second || request.getHeader("If-None-Match") == "*" && current != null)
                            MockResponse().setResponseCode(412)
                        else {
                            val body = request.body.readUtf8()
                            val etag = "\"${UUID.randomUUID()}\""
                            files[path] = body to etag
                            request.getHeader("Last-Modified")?.let {
                                modified[path] = java.time.ZonedDateTime.parse(it, java.time.format.DateTimeFormatter.RFC_1123_DATE_TIME)
                                    .toInstant().toEpochMilli()
                            }
                            if (dropPutResponse) {
                                dropPutResponse = false
                                MockResponse().setSocketPolicy(okhttp3.mockwebserver.SocketPolicy.DISCONNECT_AFTER_REQUEST)
                            } else MockResponse().setResponseCode(201).setHeader("ETag", etag)
                        }
                    }
                    "DELETE" -> if (current == null) MockResponse().setResponseCode(404)
                        else if (current.second != request.getHeader("If-Match")) MockResponse().setResponseCode(412)
                        else { files.remove(path); MockResponse().setResponseCode(204) }
                    "MOVE" -> {
                        if (current?.second != request.getHeader("If-Match")) MockResponse().setResponseCode(412)
                        else {
                            files.remove(path)
                            val destination = okhttp3.HttpUrl.Companion.run { request.getHeader("Destination")!!.toHttpUrl() }.pathSegments.joinToString("/")
                            files[destination] = current!!; MockResponse().setResponseCode(201)
                        }
                    }
                    else -> MockResponse().setResponseCode(405)
                }
            }
        }
        server.start()
        connectionId = repository.addConnection("Test", server.url("/").toString(), "", "")
    }

    @After fun stop() {
        server.shutdown(); database.close()
        // This is the dedicated test directory created above, never the application's real content directory.
        context.filesDir.deleteRecursively()
    }

    private fun listing(paths: List<String>): MockResponse = MockResponse().setResponseCode(207).setBody(
        """<d:multistatus xmlns:d='DAV:'><d:response><d:href>/</d:href><d:propstat><d:prop>
            <d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status>
            </d:propstat></d:response>""" + paths.joinToString("") { path ->
            val file = files[path]!!
            val href = server.url("/").newBuilder().addPathSegment(path).build().encodedPath
            """<d:response><d:href>$href</d:href><d:propstat><d:prop><d:resourcetype/>
                <d:getetag>${file.second.replace("\"", "&quot;")}</d:getetag><d:getcontentlength>${file.first.toByteArray().size}</d:getcontentlength>
                ${modified[path]?.let { "<d:getlastmodified>${dateFormat.format(java.time.Instant.ofEpochMilli(it))}</d:getlastmodified>" }.orEmpty()}
                </d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>"""
        } + "</d:multistatus>")

    @Test fun onlyActiveUploadsCreateSnapshotsAndUseThreeSlots() = runBlocking(Dispatchers.IO) {
        files["online.txt"] = "online bytes" to "\"online\""
        repository.refresh(connectionId, "")
        val online = database.dao().documentAt(connectionId, "online.txt")!!
        val source = File(context.filesDir, "source").apply { writeText("x".repeat(32 * 1024)) }
        repeat(12) { repository.importFile(connectionId, "", "queued-$it.txt", source) }
        assertTrue(database.dao().operations(connectionId).all { it.payload == null && it.source != null })
        assertTrue(File(context.filesDir, "pending").listFiles()!!.isEmpty())
        val started = CountDownLatch(3)
        val release = CountDownLatch(1)
        val dispatcher = server.dispatcher
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse {
                if (request.method == "PUT") { started.countDown(); check(release.await(15, TimeUnit.SECONDS)) }
                return dispatcher.dispatch(request)
            }
        }
        val syncing = async { repository.sync() }
        val opening = async {
            check(started.await(10, TimeUnit.SECONDS))
            repository.cachedFile(online.id)
        }
        try {
            assertTrue(started.await(10, TimeUnit.SECONDS))
            assertEquals(3, database.dao().operations(connectionId).count { it.payload != null })
            assertEquals(3, File(context.filesDir, "pending").listFiles()!!.size)
            delay(100)
            assertFalse(requests.contains("GET online.txt"))
        } finally { release.countDown() }
        assertTrue(withTimeout(20_000) { syncing.await() })
        assertEquals("online bytes", withTimeout(20_000) { opening.await() }.readText())
        assertTrue(database.dao().operations(connectionId).isEmpty())
    }

    @Test fun snapshotBudgetLeavesSourcesIntactAndResumesExistingPayloads() = runBlocking(Dispatchers.IO) {
        val defaults = repository.transfers
        try {
            repository.configureTransfers(1, defaults.minimumFreeBytes, 4)
            val source = File(context.filesDir, "source").apply { writeText("data") }
            repeat(3) { repository.importFile(connectionId, "", "queued-$it.txt", source) }
            rejectUploads = true
            assertFalse(repository.sync())
            val operations = database.dao().operations(connectionId)
            assertEquals(3, operations.size)
            assertEquals(1, operations.count { it.payload != null })
            operations.forEach { assertEquals("data", repository.cachedFile(it.documentId).readText()) }
            repository = Repository(context, database, CredentialVault(context))
            rejectUploads = false
            assertTrue(repository.sync())
            assertTrue(database.dao().operations(connectionId).isEmpty())
        } finally { repository.configureTransfers(defaults.maximumTransfers, defaults.minimumFreeBytes, defaults.maximumSnapshotBytes) }
    }

    @Test fun criticalStorageRetainsQueueAndAllowsCachedReadsWithoutMetadataWrites() = runBlocking(Dispatchers.IO) {
        val source = File(context.filesDir, "source").apply { writeText("unsent bytes") }
        val id = repository.importFile(connectionId, "", "queued.txt", source)
        val defaults = repository.transfers
        val operation = database.dao().documentOperations(id).single()
        val document = database.dao().document(id)!!
        try {
            repository.configureTransfers(3, Long.MAX_VALUE, defaults.maximumSnapshotBytes)
            assertFalse(repository.sync())
            assertNotNull(repository.storageError.value)
            assertEquals(operation, database.dao().documentOperations(id).single())
            assertEquals("unsent bytes", repository.cachedFile(id).readText())
            assertEquals(document, database.dao().document(id))
            assertTrue(File(context.filesDir, "pending").listFiles()!!.isEmpty())
        } finally { repository.configureTransfers(defaults.maximumTransfers, defaults.minimumFreeBytes, defaults.maximumSnapshotBytes) }
        assertTrue(repository.sync(retryPending = true))
        assertEquals("unsent bytes", files["queued.txt"]!!.first)
    }

    @Test fun legacyPayloadsAboveTheNewBudgetArePreservedAndUploaded() = runBlocking(Dispatchers.IO) {
        val source = File(context.filesDir, "source").apply { writeText("legacy bytes") }
        repeat(3) {
            val id = repository.importFile(connectionId, "", "legacy-$it.txt", source)
            val operation = database.dao().documentOperations(id).single()
            val revision = File(android.net.Uri.parse(operation.source).path!!)
            val payload = File(context.filesDir, "pending/${UUID.randomUUID()}")
            revision.copyTo(payload); revision.copyTo(File(context.filesDir, "content/$id"))
            database.dao().put(operation.copy(source = null, payload = payload.name)); revision.delete()
        }
        val defaults = repository.transfers
        try {
            repository.configureTransfers(3, defaults.minimumFreeBytes, 1)
            assertEquals(3, File(context.filesDir, "pending").listFiles()!!.size)
            assertTrue(repository.sync())
            assertTrue(database.dao().operations(connectionId).isEmpty())
            repeat(3) { assertEquals("legacy bytes", files["legacy-$it.txt"]!!.first) }
        } finally { repository.configureTransfers(defaults.maximumTransfers, defaults.minimumFreeBytes, defaults.maximumSnapshotBytes) }
    }

    @Test fun supersededPendingSourceIsRetainedBeforeUploadingTheNewRevision() = runBlocking(Dispatchers.IO) {
        val source = File(context.filesDir, "source").apply { writeText("older unsent bytes") }
        val id = repository.importFile(connectionId, "", "note.txt", source)
        val edit = repository.beginEdit(id, false)
        edit.file.writeText("newer bytes"); repository.finishEdit(edit)
        assertTrue(File(context.filesDir, "recovery").walkTopDown().any { it.isFile && it.readText() == "older unsent bytes" })
        assertTrue(repository.sync())
        assertEquals("newer bytes", files["note.txt"]!!.first)
    }

    @Test fun fullUploadVerificationCanBeDisabledForAConnection() = runBlocking(Dispatchers.IO) {
        val source = File(context.filesDir, "source").apply { writeText("normal bytes") }
        repository.setUploadVerification(connectionId, false)
        repository.importFile(connectionId, "", "normal.txt", source)
        assertTrue(repository.sync())
        assertFalse(requests.contains("GET normal.txt"))
        assertEquals("normal bytes", files["normal.txt"]!!.first)
    }

    @Test fun alteredServerBytesStopAutomaticRetriesAndRetainTheOriginalSource() = runBlocking(Dispatchers.IO) {
        val original = "{ \"a\": 1 }"
        val source = File(context.filesDir, "source").apply { writeText(original) }
        val id = repository.importFile(connectionId, "", "document.json", source)
        val dispatcher = server.dispatcher
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse {
                if (request.method == "PUT") {
                    val body = request.body.readUtf8(); request.body.writeUtf8(body.replace(" ", ""))
                }
                return dispatcher.dispatch(request)
            }
        }
        assertFalse(repository.sync())
        val operation = database.dao().documentOperations(id).single()
        assertEquals("UPLOAD_VERIFY", operation.kind)
        assertNull(operation.automaticRetryAt)
        assertEquals(original, File(context.filesDir, "pending/${operation.payload}").readText())
        assertEquals(original, repository.cachedFile(id).readText())
        val before = requests.count { it.startsWith("PUT ") }
        assertFalse(repository.sync())
        assertEquals(before, requests.count { it.startsWith("PUT ") })
        assertTrue(database.dao().documents(connectionId).none { it.path.contains("conflict") })
        server.dispatcher = dispatcher
        files["document.json"] = original to "\"restored\""
        assertTrue(repository.sync(retryPending = true))
        assertTrue(database.dao().operations(connectionId).isEmpty())
    }

    @Test fun serverDigestAvoidsReadbackOnlyWhenItDescribesTheUploadedResource() = runBlocking(Dispatchers.IO) {
        val dispatcher = server.dispatcher
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse {
                val response = dispatcher.dispatch(request)
                if (request.method == "PUT") {
                    val path = request.requestUrl!!.pathSegments.joinToString("/")
                    val hash = java.security.MessageDigest.getInstance("SHA-256").digest(files[path]!!.first.toByteArray())
                    response.setHeader("Content-Location", server.url(if (path == "digest-0.txt") path else "receipt"))
                        .setHeader("Repr-Digest", "sha-256=:${java.util.Base64.getEncoder().encodeToString(hash)}:")
                }
                return response
            }
        }
        val source = File(context.filesDir, "source").apply { writeText("stored bytes") }
        repeat(2) { index ->
            repository.importFile(connectionId, "", "digest-$index.txt", source)
            assertTrue(repository.sync())
            assertEquals(index != 0, requests.contains("GET digest-$index.txt"))
        }
    }

    @Test fun freeFileSyncControlFilesInListingsAreIgnored() = runBlocking(Dispatchers.IO) {
        files["sync.ffs_db"] = "leave alone" to "\"control\""
        files["real.txt"] = "real file" to "\"real\""
        repository.refresh(connectionId, "")
        assertNull(database.dao().documentAt(connectionId, "sync.ffs_db"))
        assertNotNull(database.dao().documentAt(connectionId, "real.txt"))
        assertTrue(repository.sync())
        assertEquals("leave alone", files["sync.ffs_db"]!!.first)
        assertFalse(requests.contains("DELETE sync.ffs_db"))
    }

    @Test fun uploadDateSurvivesPendingQueueAndRestart() = runBlocking(Dispatchers.IO) {
        val date = java.time.Instant.parse("2001-02-03T04:05:06.789Z").toEpochMilli()
        val source = File(context.filesDir, "date-source").apply { writeText("queued bytes"); setLastModified(date) }
        val id = repository.importFile(connectionId, "", "dated.txt", source)
        rejectUploads = true
        assertFalse(repository.sync())
        val pending = database.dao().documentOperations(id).single()
        assertEquals(date, File(context.filesDir, "pending/${pending.payload}").lastModified())
        repository = Repository(context, database, CredentialVault(context))
        rejectUploads = false
        assertTrue(repository.sync())
        assertEquals(date / 1000 * 1000, modified["dated.txt"])
        assertEquals(date / 1000 * 1000, repository.cachedFile(id).modified())
        assertTrue(database.dao().documentOperations(id).isEmpty())
    }

    @Test fun localDateEditsUploadWhileServerTouchesApplyAndDifferentContentsAreUntouched() = runBlocking(Dispatchers.IO) {
        val date = java.time.Instant.parse("2001-02-03T04:05:06Z").toEpochMilli()
        files["dated.txt"] = "server bytes" to "\"base\""
        modified["dated.txt"] = date
        repository.refresh(connectionId, "")
        val id = database.dao().documentAt(connectionId, "dated.txt")!!.id
        assertEquals(date, repository.cachedFile(id).modified())
        val file = File(context.filesDir, "content/$id")
        val earlier = date - 86400000
        file.setLastModified(earlier)
        assertTrue(repository.sync())
        assertEquals(earlier, file.lastModified())
        assertEquals(earlier, modified["dated.txt"])
        modified["dated.txt"] = date + 86400000
        assertTrue(repository.sync())
        assertEquals(date + 86400000, file.lastModified())
        requests.clear()
        file.writeText("different local bytes")
        val edited = date + 172800000
        file.setLastModified(edited)
        assertFalse(repository.sync())
        assertEquals(edited, file.lastModified())
        assertEquals("different local bytes", file.readText())
        assertEquals("server bytes", files["dated.txt"]!!.first)
        assertFalse(requests.any { it.startsWith("PUT ") })
    }

    @Test fun earlierDateOnlyUploadSurvivesDatabaseAndRepositoryRestart() = runBlocking(Dispatchers.IO) {
        val original = java.time.Instant.parse("2024-01-02T03:04:05Z").toEpochMilli()
        val earlier = java.time.Instant.parse("2001-02-03T04:05:06Z").toEpochMilli()
        files["dated.txt"] = "identical bytes" to "\"base\""
        modified["dated.txt"] = original
        repository.refresh(connectionId, "")
        val id = database.dao().documentAt(connectionId, "dated.txt")!!.id
        repository.cachedFile(id)
        database.dao().put(database.dao().document(id)!!.copy(localModified = null))
        File(context.filesDir, "content/$id").setLastModified(earlier)
        rejectUploads = true
        assertFalse(repository.sync())
        val pending = database.dao().documentOperations(id).single()
        val snapshot = File(context.filesDir, "pending/${pending.payload}")
        assertEquals(earlier, snapshot.lastModified())
        database.close()
        database = Room.databaseBuilder(context, AxesDatabase::class.java, File(context.filesDir, "test.db").absolutePath).build()
        repository = Repository(context, database, CredentialVault(context))
        assertEquals(pending, database.dao().documentOperations(id).single())
        rejectUploads = false
        assertTrue(repository.sync())
        assertEquals(earlier, modified["dated.txt"])
        assertEquals("identical bytes", files["dated.txt"]!!.first)
        assertTrue(database.dao().documentOperations(id).isEmpty())
        requests.clear()
        assertTrue(repository.sync())
        assertFalse(requests.any { it.startsWith("PUT ") })
        val later = java.time.Instant.parse("2035-02-03T04:05:06Z").toEpochMilli()
        File(context.filesDir, "content/$id").setLastModified(later)
        assertTrue(repository.sync())
        assertEquals(later, modified["dated.txt"])
        requests.clear()
        assertTrue(repository.sync())
        assertFalse(requests.any { it.startsWith("PUT ") })
    }

    @Test fun editorDateOnlySaveUploadsAndConditionalRetryKeepsDesiredDate() = runBlocking(Dispatchers.IO) {
        val original = java.time.Instant.parse("2024-01-02T03:04:05Z").toEpochMilli()
        val earlier = java.time.Instant.parse("2001-02-03T04:05:06Z").toEpochMilli()
        files["dated.txt"] = "identical bytes" to "\"base\""
        modified["dated.txt"] = original
        repository.refresh(connectionId, "")
        val id = database.dao().documentAt(connectionId, "dated.txt")!!.id
        val lease = repository.beginEdit(id, false)
        lease.file.setLastModified(earlier)
        repository.finishEdit(lease)
        assertEquals(1, database.dao().documentOperations(id).size)
        files["dated.txt"] = "identical bytes" to "\"server-touch\""
        modified["dated.txt"] = original + 86400000
        assertTrue(repository.sync())
        assertEquals(earlier, modified["dated.txt"])
        assertEquals(earlier, repository.cachedFile(id).modified())
        assertTrue(database.dao().documentOperations(id).isEmpty())
        assertEquals(1, database.dao().documents(connectionId).size)
    }

    @Test fun dateOnlyLostResponseIsReconciledAfterRestart() = runBlocking(Dispatchers.IO) {
        val original = java.time.Instant.parse("2024-01-02T03:04:05Z").toEpochMilli()
        val earlier = java.time.Instant.parse("2001-02-03T04:05:06Z").toEpochMilli()
        files["dated.txt"] = "identical bytes" to "\"base\""
        modified["dated.txt"] = original
        repository.refresh(connectionId, "")
        val id = database.dao().documentAt(connectionId, "dated.txt")!!.id
        repository.cachedFile(id)
        File(context.filesDir, "content/$id").setLastModified(earlier)
        dropPutResponse = true
        failDownloads = true
        assertFalse(repository.sync())
        assertEquals(earlier, modified["dated.txt"])
        repository = Repository(context, database, CredentialVault(context))
        failDownloads = false
        assertTrue(repository.sync())
        assertEquals(earlier, modified["dated.txt"])
        assertTrue(database.dao().documentOperations(id).isEmpty())
        assertEquals(1, database.dao().documents(connectionId).size)
    }

    @Test fun readAfterDiscard() = runBlocking(Dispatchers.IO) {
        files["note"] = "long original data" to "\"base\""
        val app = InstrumentationRegistry.getInstrumentation().targetContext.applicationContext as AxesApplication
        val repo = app.repository
        val cid = repo.addConnection("Discard", server.url("/").toString(), "", "")
        repo.pause(cid)
        val id = repo.dao.documentAt(cid, "note")!!.id
        try {
            val edit = repo.beginEdit(id, true)
            edit.file.writeText("one")
            repo.finishEdit(edit)
            repo.discardPending(id)
            val uri = android.provider.DocumentsContract.buildDocumentUri("${app.packageName}.documents", id)
            val descriptor = app.contentResolver.openFileDescriptor(uri, "r")!!
            val actual = android.os.ParcelFileDescriptor.AutoCloseInputStream(descriptor).use {
                assertEquals(18L, descriptor.statSize)
                it.bufferedReader().readText()
            }
            assertEquals("long original data", actual)
        } finally { repo.removeConnection(cid) }
    }

    @Test fun interruptedReadWriteSave() = runBlocking(Dispatchers.IO) {
        files["note"] = "long original data" to "\"base\""
        repository.refresh(connectionId, "")
        val id = database.dao().documentAt(connectionId, "note")!!.id
        val lease = repository.beginEdit(id, false)
        java.io.RandomAccessFile(lease.file, "rw").use { it.setLength(0); it.writeBytes("partial") }
        repository = Repository(context, database, CredentialVault(context))
        repository.sync()
        assertEquals("long original data", files["note"]!!.first)
        val retained = database.dao().documents(connectionId).single { !it.remote }
        assertEquals("partial", repository.cachedFile(retained.id).readText())
        assertTrue(database.dao().operations(connectionId).isEmpty())
    }

    @Test fun offlineFolderSupportsBrowsingAndSeekableReads() = runBlocking(Dispatchers.IO) {
        val text = "0123456789".repeat(10_000)
        files["movie.mp4"] = text to "\"base\""
        val app = InstrumentationRegistry.getInstrumentation().targetContext.applicationContext as AxesApplication
        val repo = app.repository
        val cid = repo.addConnection("Offline movies", server.url("/").toString(), "", "")
        repo.pause(cid)
        val document = repo.dao.documentAt(cid, "movie.mp4")!!
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        var browser: android.app.Activity? = null
        try {
            repo.cachedFile(document.id)
            val folder = Document(UUID.randomUUID().toString(), cid, "Movies", true)
            repo.dao.put(folder)
            repo.dao.put(repo.dao.document(document.id)!!.copy(path = "Movies/movie.mp4"))
            repo.pin(folder.id, true)
            failDownloads = true
            val requestsBefore = server.requestCount
            val authority = "${app.packageName}.documents"
            val tree = android.provider.DocumentsContract.buildTreeDocumentUri(authority, folder.id)
            val children = android.provider.DocumentsContract.buildChildDocumentsUriUsingTree(tree, folder.id)
            app.contentResolver.query(children, arrayOf(android.provider.DocumentsContract.Document.COLUMN_DOCUMENT_ID,
                android.provider.DocumentsContract.Document.COLUMN_DISPLAY_NAME), null, null, null)!!.use {
                assertTrue(it.moveToFirst())
                assertEquals(document.id, it.getString(0))
                assertEquals("movie.mp4", it.getString(1))
                assertFalse(it.moveToNext())
            }
            val uri = android.provider.DocumentsContract.buildDocumentUriUsingTree(tree, document.id)
            val descriptor = app.contentResolver.openFileDescriptor(uri, "r")!!
            android.os.ParcelFileDescriptor.AutoCloseInputStream(descriptor).use { stream ->
                assertEquals(text.length.toLong(), descriptor.statSize)
                stream.channel.position(45_678)
                val buffer = java.nio.ByteBuffer.allocate(100)
                assertEquals(100, stream.channel.read(buffer))
                assertEquals(text.substring(45_678, 45_778), String(buffer.array(), Charsets.UTF_8))
            }
            assertTrue(repo.dao.document(document.id)!!.pinned)
            assertEquals(requestsBefore, server.requestCount)
            assertTrue(repo.dao.operations(cid).isEmpty())
            val resolved = android.provider.DocumentsContract.findDocumentPath(app.contentResolver, uri)!!
            assertNull(resolved.rootId)
            assertEquals(listOf(folder.id, document.id), resolved.path)
            val ui = instrumentation.uiAutomation
            suspend fun find(label: String): android.view.accessibility.AccessibilityNodeInfo {
                var target: android.view.accessibility.AccessibilityNodeInfo? = null
                try { withTimeout(10_000) {
                    while (target == null) {
                        val nodes = ArrayDeque<android.view.accessibility.AccessibilityNodeInfo>()
                        ui.rootInActiveWindow?.let(nodes::addLast)
                        while (nodes.isNotEmpty() && target == null) {
                            val node = nodes.removeFirst()
                            if (node.text?.contains(label) == true || node.contentDescription?.contains(label) == true)
                                target = node
                            else for (index in 0 until node.childCount) node.getChild(index)?.let(nodes::addLast)
                        }
                        if (target == null) kotlinx.coroutines.delay(100)
                    }
                } } catch (e: kotlinx.coroutines.TimeoutCancellationException) {
                    throw AssertionError("Cannot find $label in ${ui.rootInActiveWindow?.packageName}", e)
                }
                return target!!
            }
            browser = instrumentation.startActivitySync(android.content.Intent(app, MainActivity::class.java).addFlags(
                android.content.Intent.FLAG_ACTIVITY_NEW_TASK or android.content.Intent.FLAG_ACTIVITY_CLEAR_TASK))
            for (label in listOf("File actions", "Open in Files")) {
                var target: android.view.accessibility.AccessibilityNodeInfo? = find(label)
                while (target?.isClickable == false) target = target?.parent
                assertTrue("Cannot click $label", target?.performAction(android.view.accessibility.AccessibilityNodeInfo.ACTION_CLICK) == true)
            }
            find("This folder is still downloading")
            repo.dao.put(CollectionState(cid, folder.path, null))
            for (label in listOf("File actions", "Open in Files")) {
                var target: android.view.accessibility.AccessibilityNodeInfo? = find(label)
                while (target?.isClickable == false) target = target?.parent
                assertTrue("Cannot click $label", target?.performAction(android.view.accessibility.AccessibilityNodeInfo.ACTION_CLICK) == true)
            }
            withTimeout(10_000) {
                while (ui.rootInActiveWindow?.let {
                    it.packageName != app.packageName && it.findAccessibilityNodeInfosByText("movie.mp4").isNotEmpty()
                } != true) kotlinx.coroutines.delay(100)
            }
            assertEquals(requestsBefore, server.requestCount)
        } finally {
            instrumentation.runOnMainSync { browser?.finish() }
            repo.removeConnection(cid)
        }
    }

    @Test fun staleReadOffline() = runBlocking(Dispatchers.IO) {
        files["note"] = "long original data" to "\"base\""
        val app = InstrumentationRegistry.getInstrumentation().targetContext.applicationContext as AxesApplication
        val repo = app.repository
        val cid = repo.addConnection("Stale", server.url("/").toString(), "", "")
        val id = repo.dao.documentAt(cid, "note")!!.id
        try {
            repo.cachedFile(id)
            files["note"] = "new" to "\"second\""
            repo.refresh(cid, "")
            repo.pause(cid)
            failDownloads = true
            val uri = android.provider.DocumentsContract.buildDocumentUri("${app.packageName}.documents", id)
            val descriptor = app.contentResolver.openFileDescriptor(uri, "r")!!
            val actual = android.os.ParcelFileDescriptor.AutoCloseInputStream(descriptor).use {
                assertEquals(18L, descriptor.statSize)
                it.bufferedReader().readText()
            }
            assertEquals("long original data", actual)
        } finally { repo.removeConnection(cid) }
    }

    @Test fun uncommittedTruncationMustNotEraseServerFile() = runBlocking(Dispatchers.IO) {
        files["note.txt"] = "original content" to "\"base\""
        repository.refresh(connectionId, "")
        val id = database.dao().documentAt(connectionId, "note.txt")!!.id
        repository.beginEdit(id, true)
        // The editor never writes or successfully closes; reconstruct the repository as after process death.
        repository = Repository(context, database, CredentialVault(context))
        repository.sync()
        assertEquals("An unclosed writer must not erase the server version", "original content", files["note.txt"]!!.first)
    }

    @Test fun interruptedReplacementIsLocalOnlyAndSuccessfulEmptySaveIsAllowed() = runBlocking(Dispatchers.IO) {
        files["note.txt"] = "original" to "\"base\""
        repository.refresh(connectionId, "")
        val id = database.dao().documentAt(connectionId, "note.txt")!!.id
        repository.beginEdit(id, true).file.writeText("unfinished")
        repository = Repository(context, database, CredentialVault(context))
        assertTrue(repository.sync())
        assertEquals("original", files["note.txt"]!!.first)
        val recovered = database.dao().documents(connectionId).single { !it.remote }
        assertEquals("unfinished", repository.cachedFile(recovered.id).readText())
        assertTrue(database.dao().operations(connectionId).isEmpty())
        repository.finishEdit(repository.beginEdit(id, true))
        assertTrue(repository.sync())
        assertEquals("", files["note.txt"]!!.first)
    }

    @Test fun recreatedRemotePathPreservesRetainedBytes() = runBlocking(Dispatchers.IO) {
        files["note.txt"] = "first" to "\"one\""
        repository.refresh(connectionId, "")
        val old = database.dao().documentAt(connectionId, "note.txt")!!
        repository.cachedFile(old.id)
        files.clear()
        assertTrue(repository.sync())
        files["note.txt"] = "second" to "\"two\""
        assertTrue(repository.sync())
        val replacement = database.dao().documentAt(connectionId, "note.txt")!!
        assertNotEquals(old.id, replacement.id)
        assertEquals("second", repository.cachedFile(replacement.id).readText())
        assertEquals("first", repository.cachedFile(old.id).readText())
        assertFalse(database.dao().document(old.id)!!.remote)
    }

    @Test fun pendingRenameCannotReplaceANewLocalUpload() = runBlocking(Dispatchers.IO) {
        files["old"] = "original" to "\"one\""
        repository.refresh(connectionId, "")
        val old = database.dao().documentAt(connectionId, "old")!!
        repository.rename(old.id, "new")
        val source = File(context.filesDir, "new").apply { writeText("local") }
        val id = repository.importFile(connectionId, "", "new", source)
        rejectUploads = true
        assertFalse(repository.sync())
        assertEquals("local", repository.cachedFile(id).readText())
        assertEquals("original", files["old"]!!.first)
        assertEquals(2, database.dao().operations(connectionId).size)
        assertNotNull(database.dao().connection(connectionId)!!.error)
        assertEquals(0L, database.dao().connection(connectionId)!!.lastSync)
    }

    @Test fun deletedUncachedNameCanBeReused() = runBlocking(Dispatchers.IO) {
        files["note.txt"] = "old" to "\"base\""
        repository.refresh(connectionId, "")
        files.remove("note.txt")
        repository.refresh(connectionId, "")
        val source = File(context.filesDir, "new").apply { writeText("replacement") }
        repository.importFile(connectionId, "", "note.txt", source)
        assertTrue(repository.sync())
        assertEquals("replacement", files["note.txt"]!!.first)
    }

    @Test fun metadataRefreshMustKeepDirtyFileLength() = runBlocking(Dispatchers.IO) {
        files["note.txt"] = "base" to "\"base\""
        repository.refresh(connectionId, "")
        val id = database.dao().documentAt(connectionId, "note.txt")!!.id
        val edit = repository.beginEdit(id, false)
        edit.file.writeText("local content longer than remote")
        repository.finishEdit(edit)
        repository.refresh(connectionId, "")
        assertEquals("Dirty metadata must describe the local bytes", 32L, database.dao().document(id)!!.size)
    }

    @Test fun providerMustReadWholeUnsynchronizedFile() = runBlocking(Dispatchers.IO) {
        files["note.txt"] = "base" to "\"base\""
        rejectUploads = true
        val app = InstrumentationRegistry.getInstrumentation().targetContext.applicationContext as AxesApplication
        val repo = app.repository
        val cid = repo.addConnection("Provider length", server.url("/").toString(), "", "")
        val id = repo.dao.documentAt(cid, "note.txt")!!.id
        try {
            val edit = repo.beginEdit(id, false)
            val text = "local content longer than remote"
            edit.file.writeText(text)
            repo.finishEdit(edit)
            repo.sync()
            val uri = android.provider.DocumentsContract.buildDocumentUri("${app.packageName}.documents", id)
            val size = app.contentResolver.openFileDescriptor(uri, "r")!!.use { it.statSize }
            val actual = app.contentResolver.openInputStream(uri)!!.use { it.bufferedReader().readText() }
            assertEquals("Read descriptor truncated unsynchronized content", text, actual)
            assertEquals(text.length.toLong(), size)
        } finally {
            repo.discardPending(id); repo.removeConnection(cid)
        }
    }

    @Test fun failedProviderCloseMustNotQueueUpload() = runBlocking(Dispatchers.IO) {
        files["note.txt"] = "original" to "\"base\""
        val app = InstrumentationRegistry.getInstrumentation().targetContext.applicationContext as AxesApplication
        val repo = app.repository
        val cid = repo.addConnection("Failed close", server.url("/").toString(), "", "")
        repo.pause(cid)
        val id = repo.dao.documentAt(cid, "note.txt")!!.id
        try {
            val uri = android.provider.DocumentsContract.buildDocumentUri("${app.packageName}.documents", id)
            val descriptor = app.contentResolver.openFileDescriptor(uri, "wt")!!
            java.io.FileOutputStream(descriptor.fileDescriptor).apply { write("partial".toByteArray()); flush() }
            descriptor.closeWithError("Editor could not finish saving")
            withTimeout(5_000) {
                while (repo.dao.documents(cid).none { it.id != id && !it.remote && it.cached }) kotlinx.coroutines.delay(20)
            }
            val retained = repo.dao.documents(cid).single { it.id != id }
            assertEquals("partial", repo.cachedFile(retained.id).readText())
            assertEquals("original", repo.cachedFile(id).readText())
            assertTrue("Failed descriptor close queued a partial upload", repo.dao.operations(cid).isEmpty())
        } finally {
            repo.discardPending(id); repo.removeConnection(cid)
        }
    }

    @Test fun tornEditJournalMustNotBlockUnrelatedCachedFiles() = runBlocking(Dispatchers.IO) {
        files["note.txt"] = "original" to "\"base\""
        repository.refresh(connectionId, "")
        val id = database.dao().documentAt(connectionId, "note.txt")!!.id
        repository.cachedFile(id)
        File(context.filesDir, "edits/torn.json").writeText("{\"documentId\":")
        repository = Repository(context, database, CredentialVault(context))
        assertEquals("original", repository.cachedFile(id).readText())
    }
    @Test fun uploadDownloadPinEvictRenameAndDelete() = runBlocking(Dispatchers.IO) {
        val source = File(context.filesDir, "source").apply { writeText("first") }
        val id = repository.importFile(connectionId, "", "file.txt", source)
        assertTrue(database.dao().document(id)!!.dirty)
        assertTrue(repository.sync()); assertEquals("first", files["file.txt"]!!.first)
        repository.pin(id, true); repository.sync(); assertTrue(database.dao().document(id)!!.pinned)
        repository.free(id); assertFalse(database.dao().document(id)!!.cached); assertTrue(files.containsKey("file.txt"))
        assertEquals("first", repository.cachedFile(id).readText())
        repository.rename(id, "renamed.txt"); repository.sync(); assertTrue(files.containsKey("renamed.txt"))
        repository.delete(id); repository.sync(); assertNull(database.dao().document(id)); assertFalse(files.containsKey("renamed.txt"))
    }

    @Test fun cacheDisappearanceNeverQueuesRemoteDeletion() = runBlocking(Dispatchers.IO) {
        files["remote.txt"] = "remote" to "\"one\""
        repository.refresh(connectionId, "")
        val document = database.dao().documentAt(connectionId, "remote.txt")!!
        repository.cachedFile(document.id)
        File(context.filesDir, "content/${document.id}").delete()
        assertTrue(repository.sync()); assertTrue(files.containsKey("remote.txt"))
        assertTrue(synchronized(requests) { requests.none { it.startsWith("DELETE") } })
        assertEquals("remote", repository.cachedFile(document.id).readText())
    }

    @Test fun durablePayloadRepairsInterruptedCacheReplacement() = runBlocking(Dispatchers.IO) {
        val source = File(context.filesDir, "source").apply { writeText("queued bytes") }
        val id = repository.importFile(connectionId, "", "queued.txt", source)
        File(context.filesDir, "content/$id").writeText("old cache")
        repository = Repository(context, database, CredentialVault(context))
        assertEquals("queued bytes", repository.cachedFile(id).readText())
        File(context.filesDir, "content/$id").writeText("old cache")
        assertTrue(repository.sync())
        assertEquals("queued bytes", files["queued.txt"]!!.first)
        assertEquals("queued bytes", repository.cachedFile(id).readText())
    }

    @Test fun damagedPayloadRecoversOnlyFromVerifiedCache() = runBlocking(Dispatchers.IO) {
        val source = File(context.filesDir, "source").apply { writeText("latest edit") }
        val id = repository.importFile(connectionId, "", "note", source)
        val deferred = database.dao().operations(connectionId).single()
        val revision = File(android.net.Uri.parse(deferred.source).path!!)
        val legacyPayload = File(context.filesDir, "pending/${UUID.randomUUID()}")
        revision.copyTo(legacyPayload)
        revision.copyTo(File(context.filesDir, "content/$id"))
        val operation = deferred.copy(payload = legacyPayload.name, source = null)
        database.dao().put(operation)
        revision.delete()
        repository = Repository(context, database, CredentialVault(context))
        File(context.filesDir, "pending/${operation.payload}").writeText("damaged")
        val cache = File(context.filesDir, "content/$id")
        cache.writeText("also damaged")
        assertFalse(repository.sync())
        assertFalse(requests.contains("PUT note"))
        assertTrue(database.dao().document(id)!!.dirty)
        cache.writeText("latest edit")
        assertTrue(repository.sync())
        assertEquals("latest edit", files["note"]!!.first)
        assertEquals("latest edit", repository.cachedFile(id).readText())
    }

    @Test fun sharedOfflineMigrationAndSynchronization() = runBlocking(Dispatchers.IO) {
        val tree = InstrumentationRegistry.getArguments().getString("sharedOfflineTree")
        org.junit.Assume.assumeTrue("Select a local offline folder on the test device first", tree != null)
        files["movie.mp4"] = "original" to "\"base\""
        repository.refresh(connectionId, "")
        val id = database.dao().documentAt(connectionId, "movie.mp4")!!.id
        repository.cachedFile(id)
        repository.pin(id, true)
        val source = File(context.filesDir, "source").apply { writeText("queued bytes") }
        val pending = repository.importFile(connectionId, "", "queued.txt", source)
        repository.pin(pending, true)
        val operation = database.dao().documentOperations(pending).single()
        val before = server.requestCount
        repository.configureOfflineFolder(android.net.Uri.parse(tree))
        assertEquals(before, server.requestCount) // Migration works without re-downloading or uploading unsent edits.
        assertFalse(File(context.filesDir, "content/$id").exists())
        assertFalse(File(context.filesDir, "content/$pending").exists())
        assertEquals(operation, database.dao().documentOperations(pending).single())
        assertNull(operation.payload)
        assertTrue(File(android.net.Uri.parse(operation.source).path!!).exists())
        var uri = repository.offline.sharedUri(id)!!
        assertTrue(android.provider.DocumentsContract.getDocumentId(uri).endsWith("/movie.mp4"))
        repository = Repository(context, database, CredentialVault(context))
        assertEquals("original", repository.cachedFile(id).readText())
        assertEquals("queued bytes", repository.cachedFile(pending).readText())
        files["movie.mp4"] = "remote update" to "\"next\""
        assertTrue(repository.sync())
        assertEquals(uri, repository.offline.sharedUri(id))
        assertEquals("remote update", repository.cachedFile(id).readText())
        assertEquals("queued bytes", files["queued.txt"]!!.first)
        context.contentResolver.openOutputStream(uri, "wt")!!.use { it.write("shared edit".toByteArray()) }
        assertTrue(repository.sync())
        assertEquals("shared edit", files["movie.mp4"]!!.first)
        assertEquals(uri, repository.offline.sharedUri(id))
        assertFalse(File(context.filesDir, "content/$id").exists())
        repository.rename(id, "renamed.mp4")
        assertTrue(repository.sync())
        uri = repository.offline.sharedUri(id)!!
        assertTrue(android.provider.DocumentsContract.getDocumentId(uri).endsWith("/renamed.mp4"))
        assertEquals("shared edit", files["renamed.mp4"]!!.first)
        // A killed process may leave a partially written shared file and the complete private staging copy.
        val recovery = File(context.filesDir, "content/$id").apply { writeText("recovered shared write") }
        val metadata = File(context.filesDir, "offline.json")
        val state = org.json.JSONObject(metadata.readText())
        state.getJSONObject("files").getJSONObject(id).put("writing", sha256(recovery))
        metadata.writeText(state.toString())
        context.contentResolver.openOutputStream(uri, "wt")!!.use { it.write("partial".toByteArray()) }
        repository = Repository(context, database, CredentialVault(context))
        repository.configureOfflineFolder(android.net.Uri.parse(tree))
        assertEquals("recovered shared write", repository.cachedFile(id).readText())
        assertFalse(recovery.exists())
        // The shared cache's removal is not a request to delete a server file.
        repository.free(id)
        assertEquals("shared edit", files["renamed.mp4"]!!.first)
        assertNull(repository.offline.sharedUri(id))
        assertFalse(database.dao().document(id)!!.cached)
        repository.free(pending)
        assertTrue(android.provider.DocumentsContract.deleteDocument(context.contentResolver,
            repository.offline.folder(database.dao().connection(connectionId)!!, "")))
    }

    @Test fun deferredUploadRetainsEditUntilServerConfirmsIt() = runBlocking(Dispatchers.IO) {
        files["note"] = "original" to "\"base\""
        repository.refresh(connectionId, "")
        val id = database.dao().documentAt(connectionId, "note")!!.id
        val edit = repository.beginEdit(id, true)
        edit.file.writeText("latest")
        repository.finishEdit(edit)
        deferred = true
        assertFalse(repository.sync())
        assertTrue(database.dao().document(id)!!.dirty)
        assertEquals("latest", repository.cachedFile(id).readText())
        assertEquals(1, database.dao().operations(connectionId).size)
        deferred = false
        files["note"] = "latest" to "\"committed\""
        assertTrue(repository.sync())
        assertTrue(database.dao().operations(connectionId).isEmpty())
        assertEquals("latest", repository.cachedFile(id).readText())
    }

    @Test fun pinnedDownloadRetriesShortSuccessWithoutReplacingGoodCache() = runBlocking(Dispatchers.IO) {
        files["note"] = "original" to "\"base\""
        repository.refresh(connectionId, "")
        val id = database.dao().documentAt(connectionId, "note")!!.id
        val cache = repository.cachedFile(id)
        repository.pin(id, true)
        files["note"] = "new content" to "\"changed\""
        shortBody = true
        assertFalse(repository.sync())
        assertEquals("original", cache.readText())
        assertTrue(database.dao().document(id)!!.stale)
        shortBody = false
        assertTrue(repository.sync())
        assertEquals("new content", cache.readText())
    }

    @Test fun failedPinDoesNotBlockLaterDownloads() = runBlocking(Dispatchers.IO) {
        files["a"] = "first" to "\"a\""
        files["b"] = "second" to "\"b\""
        repository.refresh(connectionId, "")
        val a = database.dao().documentAt(connectionId, "a")!!.id
        val b = database.dao().documentAt(connectionId, "b")!!.id
        repository.pin(a, true)
        repository.pin(b, true)
        failedPath = "a"
        assertFalse(repository.sync())
        assertNotNull(database.dao().document(a)!!.error)
        assertNotNull(database.dao().connection(connectionId)!!.error)
        assertTrue(database.dao().document(b)!!.cached)
        failedPath = null
        assertTrue(repository.sync())
        assertNull(database.dao().document(a)!!.error)
        assertNull(database.dao().connection(connectionId)!!.error)
    }

    @Test fun concurrentRemoteEditPreservesBothVersions() = runBlocking(Dispatchers.IO) {
        files["note.txt"] = "base" to "\"base\""
        repository.refresh(connectionId, "")
        val document = database.dao().documentAt(connectionId, "note.txt")!!
        val edit = repository.beginEdit(document.id, false)
        edit.file.writeText("local edit"); repository.finishEdit(edit)
        files["note.txt"] = "remote edit" to "\"changed\""
        repository.sync(); repository.sync()
        assertEquals("remote edit", files["note.txt"]!!.first)
        assertEquals("local edit", files["note.conflict.txt"]!!.first)
        assertTrue(database.dao().documentAt(connectionId, "note.conflict.txt")!!.pinned)
        assertEquals("remote edit", repository.cachedFile(document.id).readText())
    }

    @Test fun repeatedConflictsKeepShortNamesAndPreserveLocalAndRemoteCopies() = runBlocking(Dispatchers.IO) {
        files["note.conflict.txt"] = "base" to "\"base\""
        files["note.conflict.2.txt"] = "older remote copy" to "\"older\""
        repository.refresh(connectionId, "")
        val document = database.dao().documentAt(connectionId, "note.conflict.txt")!!
        val edit = repository.beginEdit(document.id, false)
        edit.file.writeText("local edit"); repository.finishEdit(edit)
        val source = File(context.filesDir, "older-copy").apply { writeText("older local copy") }
        repository.importFile(connectionId, "", "note.conflict.3.txt", source)
        files[document.path] = "remote edit" to "\"changed\""
        assertTrue(repository.sync()); assertTrue(repository.sync())
        assertEquals("remote edit", files[document.path]!!.first)
        assertEquals("older remote copy", files["note.conflict.2.txt"]!!.first)
        assertEquals("older local copy", files["note.conflict.3.txt"]!!.first)
        assertEquals("local edit", files["note.conflict.4.txt"]!!.first)
        val copy = database.dao().documentAt(connectionId, "note.conflict.4.txt")!!
        val nextEdit = repository.beginEdit(copy.id, false)
        nextEdit.file.writeText("another local edit"); repository.finishEdit(nextEdit)
        files[copy.path] = "another remote edit" to "\"changed-again\""
        assertTrue(repository.sync()); assertTrue(repository.sync())
        assertEquals("another remote edit", files[copy.path]!!.first)
        assertEquals("another local edit", files["note.conflict.5.txt"]!!.first)
        assertTrue(files.keys.none { it.contains("conflict.conflict") })
        assertTrue(database.dao().operations(connectionId).isEmpty())
    }

    @Test fun legacyConflictNamesUseTheSameShortPattern() = runBlocking(Dispatchers.IO) {
        for (name in listOf("legacy (conflict 1234567890123).txt",
            "legacy (conflict ccc646e5e52b4a4e84d869502b021e9b) (conflict b707bb25e9ca461fadf6873b69d2fe92).txt")) {
            files[name] = "base" to "\"base\""
            repository.refresh(connectionId, "")
            val document = database.dao().documentAt(connectionId, name)!!
            val edit = repository.beginEdit(document.id, false)
            edit.file.writeText("local edit"); repository.finishEdit(edit)
            files[name] = "remote edit" to "\"changed\""
            assertTrue(repository.sync()); assertTrue(repository.sync())
            assertEquals("remote edit", files[name]!!.first)
        }
        assertEquals("local edit", files["legacy.conflict.txt"]!!.first)
        assertEquals("local edit", files["legacy.conflict.2.txt"]!!.first)
        assertTrue(database.dao().operations(connectionId).isEmpty())
    }

    @Test fun restartRecoversConfirmedSaveAndPendingUpload() = runBlocking(Dispatchers.IO) {
        files["note.txt"] = "base" to "\"base\""
        repository.refresh(connectionId, "")
        val document = database.dao().documentAt(connectionId, "note.txt")!!
        val edit = repository.beginEdit(document.id, false)
        edit.file.writeText("recovered")
        // Simulate process death after the successful close was recorded but before staging.
        assertTrue(File(edit.file.path + ".json").renameTo(File(edit.file.path + ".ready")))
        database.close()
        database = Room.databaseBuilder(context, AxesDatabase::class.java, File(context.filesDir, "test.db").absolutePath).build()
        repository = Repository(context, database, CredentialVault(context))
        assertTrue(repository.sync()); assertEquals("recovered", files["note.txt"]!!.first)
        val source = File(context.filesDir, "source").apply { writeText("queued") }
        repository.importFile(connectionId, "", "queued.txt", source)
        database.close()
        database = Room.databaseBuilder(context, AxesDatabase::class.java, File(context.filesDir, "test.db").absolutePath).build()
        repository = Repository(context, database, CredentialVault(context))
        assertTrue(repository.sync()); assertEquals("queued", files["queued.txt"]!!.first)
        assertTrue(database.dao().operations(connectionId).isEmpty())
    }

    @Test fun remoteDeletionRetainsCachedCopy() = runBlocking(Dispatchers.IO) {
        files["note.txt"] = "keep me" to "\"one\""
        repository.refresh(connectionId, "")
        val document = database.dao().documentAt(connectionId, "note.txt")!!
        repository.cachedFile(document.id); files.remove("note.txt"); repository.sync()
        assertFalse(database.dao().document(document.id)!!.remote)
        assertEquals("keep me", repository.cachedFile(document.id).readText())
    }

    @Test fun changedRemoteVersionBlocksQueuedDelete() = runBlocking(Dispatchers.IO) {
        files["note.txt"] = "base" to "\"base\""
        repository.refresh(connectionId, "")
        val document = database.dao().documentAt(connectionId, "note.txt")!!
        repository.delete(document.id)
        files["note.txt"] = "new" to "\"new\""
        assertFalse(repository.sync()); assertEquals("new", files["note.txt"]!!.first)
        assertNotNull(database.dao().operations(connectionId).single().error)
    }

    @Test fun secondEditorAndDeletionAreBlockedUntilEditorCloses() = runBlocking(Dispatchers.IO) {
        files["note.txt"] = "base" to "\"base\""
        repository.refresh(connectionId, "")
        val document = database.dao().documentAt(connectionId, "note.txt")!!
        val edit = repository.beginEdit(document.id, false)
        try { repository.beginEdit(document.id, false); fail("Expected an exclusive editor") } catch (_: IllegalArgumentException) { }
        try { repository.delete(document.id); fail("Expected editing guard") } catch (_: IllegalArgumentException) { }
        repository.finishEdit(edit)
        assertTrue(database.dao().operations(connectionId).isEmpty())
    }

    @Test fun stalePinnedCopyWorksOfflineButDoesNotReportSuccessfulSync() = runBlocking(Dispatchers.IO) {
        files["note.txt"] = "base" to "\"base\""
        repository.refresh(connectionId, "")
        val document = database.dao().documentAt(connectionId, "note.txt")!!
        repository.cachedFile(document.id); repository.pin(document.id, true)
        files["note.txt"] = "new" to "\"new\""
        repository.refresh(connectionId, ""); failDownloads = true
        assertEquals("base", repository.cachedFile(document.id).readText())
        assertTrue(database.dao().document(document.id)!!.stale)
        assertFalse(repository.sync())
        failDownloads = false
        assertTrue(repository.sync()); assertEquals("new", repository.cachedFile(document.id).readText())
    }

    @Test fun failedDeleteCanBeCancelledAndPendingDeleteCannotBeEdited() = runBlocking(Dispatchers.IO) {
        files["note.txt"] = "base" to "\"base\""
        repository.refresh(connectionId, "")
        val document = database.dao().documentAt(connectionId, "note.txt")!!
        repository.delete(document.id)
        try { repository.beginEdit(document.id, false); fail("Expected pending delete guard") } catch (_: IllegalArgumentException) { }
        files["note.txt"] = "new" to "\"new\""
        assertFalse(repository.sync())
        repository.discardPending(document.id)
        assertTrue(database.dao().operations(connectionId).isEmpty())
        assertTrue(repository.sync()); assertEquals("new", files["note.txt"]!!.first)
        repository.updateConnection(connectionId, "Renamed connection", "", "")
        assertEquals("Renamed connection", database.dao().connection(connectionId)!!.name)
    }

    @Test fun credentialsAreEncryptedAndReadableAfterRecreation() {
        val vault = CredentialVault(context)
        val id = UUID.randomUUID().toString()
        try {
            vault.save(id, "private-password")
            assertEquals("private-password", CredentialVault(context).password(id))
            assertFalse(context.getSharedPreferences("credentials", Context.MODE_PRIVATE).getString(id, "")!!.contains("private-password"))
        } finally { vault.remove(id) }
    }

    @Test fun folderQueriesPreserveCaseAndLiteralUnicodeNames() = runBlocking(Dispatchers.IO) {
        val paths = listOf("Root.txt", "Folder", "Folder/a.txt", "Folder/Sub", "Folder/Sub/deep.txt",
            "folder/other.txt", "FolderX/other.txt", "🗂%_", "🗂%_/literal.txt", "🗂XX/other.txt")
        paths.forEach { path -> database.dao().put(Document(UUID.randomUUID().toString(), connectionId, path,
            directory = path in listOf("Folder", "Folder/Sub", "🗂%_"), cached = path.endsWith("a.txt"))) }
        assertEquals(setOf("Root.txt", "Folder", "🗂%_"), database.dao().children(connectionId, "").map { it.path }.toSet())
        assertEquals(setOf("Folder/a.txt", "Folder/Sub"), database.dao().children(connectionId, "Folder/").map { it.path }.toSet())
        assertEquals(setOf("🗂%_/literal.txt"), database.dao().children(connectionId, "🗂%_/").map { it.path }.toSet())
        assertEquals(setOf("Folder", "Folder/a.txt", "Folder/Sub", "Folder/Sub/deep.txt"),
            database.dao().subtree(connectionId, "Folder").map { it.path }.toSet())
        assertEquals(listOf("Folder/a.txt"), database.dao().observeOffline(connectionId).first().map { it.path })
        assertTrue(database.dao().children("another-connection", "").isEmpty())
    }

    @Test fun cachedReadsAndPauseDoNotWaitForDownload() = runBlocking(Dispatchers.IO) {
        files["cached.txt"] = "available" to "\"cached\""
        files["0-slow.txt"] = "slow download" to "\"slow\""
        files["1-next.txt"] = "next download" to "\"next\""
        repository.refresh(connectionId, "")
        val cached = database.dao().documentAt(connectionId, "cached.txt")!!
        val slow = database.dao().documentAt(connectionId, "0-slow.txt")!!
        val next = database.dao().documentAt(connectionId, "1-next.txt")!!
        repository.cachedFile(cached.id)
        repository.pin(slow.id, true); repository.pin(next.id, true)
        val started = CountDownLatch(1)
        val release = CountDownLatch(1)
        val dispatcher = server.dispatcher
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse {
                if (request.method == "GET" && request.path == "/0-slow.txt") {
                    started.countDown()
                    check(release.await(10, TimeUnit.SECONDS)) { "Test download was not released" }
                }
                return dispatcher.dispatch(request)
            }
        }
        val syncing = async { repository.sync() }
        try {
            assertTrue(started.await(5, TimeUnit.SECONDS))
            assertEquals("available", withTimeout(1_500) { repository.cachedFile(cached.id) }.readText())
            withTimeout(1_500) { repository.pause(connectionId) }
            assertTrue(database.dao().connection(connectionId)!!.paused)
            assertFalse(syncing.isCompleted)
            release.countDown()
            assertTrue(withTimeout(5_000) { syncing.await() })
            assertTrue(database.dao().document(slow.id)!!.cached)
            assertFalse(database.dao().document(next.id)!!.cached)
            assertTrue(synchronized(requests) { requests.none { it == "GET 1-next.txt" } })
            repository.pause(connectionId)
            assertTrue(repository.sync())
            assertEquals("next download", repository.cachedFile(next.id).readText())
        } finally { release.countDown(); syncing.await() }
    }

    @Test fun pausingLastDownloadDoesNotGetOverwrittenBySyncCompletion() = runBlocking(Dispatchers.IO) {
        files["note.txt"] = "original" to "\"original\""
        repository.refresh(connectionId, "")
        val document = database.dao().documentAt(connectionId, "note.txt")!!
        repository.pin(document.id, true)
        val started = CountDownLatch(1)
        val release = CountDownLatch(1)
        val dispatcher = server.dispatcher
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse {
                if (request.method == "GET") {
                    started.countDown()
                    check(release.await(10, TimeUnit.SECONDS)) { "Test download was not released" }
                }
                return dispatcher.dispatch(request)
            }
        }
        val syncing = async { repository.sync() }
        try {
            assertTrue(started.await(5, TimeUnit.SECONDS))
            withTimeout(1_500) { repository.pause(connectionId) }
            release.countDown()
            assertTrue(withTimeout(5_000) { syncing.await() })
            assertTrue(database.dao().connection(connectionId)!!.paused)
            assertEquals(0L, database.dao().connection(connectionId)!!.lastSync)
            assertNull(repository.busy.value)
        } finally { release.countDown(); syncing.await() }
    }

    @Test fun newerQueuedRevisionSurvivesEditsBetweenSyncSteps() = runBlocking(Dispatchers.IO) {
        val source = File(context.filesDir, "source").apply { writeText("queued") }
        repository.importFile(connectionId, "", "a.txt", source)
        repository.importFile(connectionId, "", "b.txt", source)
        val operations = database.dao().operations(connectionId)
        val edited = operations[1]
        val lease = repository.beginEdit(edited.documentId, false)
        lease.file.writeText("newer local edit")
        val started = CountDownLatch(1)
        val release = CountDownLatch(1)
        val dispatcher = server.dispatcher
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse {
                if (request.method == "PUT" && request.path == "/${operations[0].path}") {
                    started.countDown()
                    check(release.await(10, TimeUnit.SECONDS)) { "Test upload was not released" }
                }
                return dispatcher.dispatch(request)
            }
        }
        val syncing = async { repository.sync() }
        try {
            assertTrue(started.await(5, TimeUnit.SECONDS))
            val readAt = withTimeout(1_500) {
                assertEquals("queued", repository.cachedFile(operations[0].documentId).readText())
                database.dao().document(operations[0].documentId)!!.accessed
            }
            val saving = async(start = CoroutineStart.UNDISPATCHED) { repository.finishEdit(lease) }
            release.countDown()
            withTimeout(5_000) { saving.await(); syncing.await() }
            assertTrue(repository.sync())
            assertEquals("newer local edit", files[edited.path]!!.first)
            assertTrue(database.dao().operations(connectionId).isEmpty())
            assertEquals(readAt, database.dao().document(operations[0].documentId)!!.accessed)
        } finally { release.countDown(); syncing.await() }
    }
}
