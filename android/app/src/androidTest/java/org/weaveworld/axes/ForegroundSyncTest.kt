package org.weaveworld.axes

import android.app.NotificationManager
import android.content.Intent
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import androidx.work.NetworkType
import androidx.work.WorkManager
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import okhttp3.mockwebserver.Dispatcher
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.mockwebserver.RecordedRequest
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import java.io.File
import java.util.concurrent.ConcurrentLinkedQueue
import java.util.concurrent.TimeUnit

@RunWith(AndroidJUnit4::class)
class ForegroundSyncTest {
    @Test fun stoppingWhileReadingFolderMetadataClosesTheResponseBody() = runBlocking(Dispatchers.IO) {
        val app = InstrumentationRegistry.getInstrumentation().targetContext.applicationContext as AxesApplication
        val repository = app.repository
        val work = WorkManager.getInstance(app)
        work.cancelUniqueWork("requested-sync").result.get()
        app.startActivity(Intent(app, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
        val server = MockWebServer()
        val slow = java.util.concurrent.atomic.AtomicBoolean(false)
        val started = java.util.concurrent.CountDownLatch(1)
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse = MockResponse().setResponseCode(207).setBody(
                "<d:multistatus xmlns:d='DAV:'><d:response><d:href>/</d:href><d:propstat><d:prop>" +
                    "<d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status>" +
                    "</d:propstat></d:response>" + " ".repeat(100_000) + "</d:multistatus>").apply {
                if (slow.get() && repository.transfers.calls.any { it.request().method == "PROPFIND" }) {
                    started.countDown(); throttleBody(1, 100, TimeUnit.MILLISECONDS)
                }
            }
        }
        var connection: String? = null
        try {
            server.start()
            connection = repository.addConnection("Metadata cancellation", server.url("/").toString(), "", "")
            slow.set(true)
            requestSync(app, manual = true)
            assertTrue(started.await(10, TimeUnit.SECONDS))
            assertTrue(repository.transfers.calls.any { it.request().method == "PROPFIND" })
            delay(300)
            work.cancelUniqueWork("requested-sync").result.get()
            withTimeout(10_000) { while (repository.busy.value != null) delay(100) }
            assertTrue(repository.transfers.calls.isEmpty())
        } finally {
            slow.set(false)
            work.cancelUniqueWork("requested-sync").result.get()
            try {
                DavClient.cancelTransfers(repository.transfers)
                withTimeout(10_000) { while (repository.busy.value != null) delay(100) }
                connection?.let { repository.removeConnection(it) }
            } finally { server.shutdown() }
        }
    }

    @Test fun stoppingForegroundDownloadRetainsCheckpointAndTheNextWorkerResumes() = runBlocking(Dispatchers.IO) {
        val app = InstrumentationRegistry.getInstrumentation().targetContext.applicationContext as AxesApplication
        val repository = app.repository
        val work = WorkManager.getInstance(app)
        work.cancelUniqueWork("requested-sync").result.get()
        app.startActivity(Intent(app, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
        val server = MockWebServer()
        val ranges = ConcurrentLinkedQueue<String>()
        val body = "x".repeat(200_000)
        val slow = java.util.concurrent.atomic.AtomicBoolean(true)
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse {
                if (request.method == "PROPFIND") return MockResponse().setResponseCode(207).setBody("""
                    <d:multistatus xmlns:d="DAV:"><d:response><d:href>/</d:href><d:propstat><d:prop>
                    <d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
                    <d:response><d:href>/large.bin</d:href><d:propstat><d:prop><d:resourcetype/>
                    <d:getetag>&quot;one&quot;</d:getetag><d:getcontentlength>${body.length}</d:getcontentlength></d:prop>
                    <d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>
                """.trimIndent())
                val range = request.getHeader("Range").orEmpty()
                ranges.add(range)
                val start = if (range.isEmpty()) 0 else range.removePrefix("bytes=").removeSuffix("-").toInt()
                return MockResponse().setHeader("ETag", "\"one\"").setBody(body.substring(start)).apply {
                    if (start > 0) setResponseCode(206).setHeader("Content-Range", "bytes $start-${body.length - 1}/${body.length}")
                    if (slow.get()) throttleBody(1024, 100, TimeUnit.MILLISECONDS)
                }
            }
        }
        var connection: String? = null
        try {
            server.start()
            connection = repository.addConnection("Foreground recovery", server.url("/").toString(), "", "")
            val document = repository.dao.documentAt(connection, "large.bin")!!
            val partial = File(app.filesDir, "content/${document.id}.download")
            repository.pin(document.id, true)
            requestSync(app, manual = true)
            withTimeout(20_000) {
                while (partial.length() == 0L || app.getSystemService(NotificationManager::class.java)
                    .activeNotifications.none { it.id == 4101 }) delay(100)
            }
            work.cancelUniqueWork("requested-sync").result.get()
            withTimeout(10_000) { while (repository.busy.value != null) delay(100) }
            assertTrue(partial.length() in 1 until body.length.toLong())
            assertFalse(repository.dao.document(document.id)!!.cached)
            slow.set(false)
            requestSync(app, manual = true)
            withTimeout(20_000) { while (repository.dao.document(document.id)?.cached != true) delay(100) }
            assertEquals(body, repository.cachedFile(document.id).readText())
            assertTrue(ranges.any { it.startsWith("bytes=") })
            assertFalse(partial.exists())
        } finally {
            work.cancelUniqueWork("requested-sync").result.get()
            try {
                DavClient.cancelTransfers(repository.transfers)
                withTimeout(10_000) { while (repository.busy.value != null) delay(100) }
                connection?.let { repository.removeConnection(it) }
            } finally { server.shutdown() }
        }
    }

    @Test fun manualSyncOverridesSavedBackgroundNetworkAndChargingPreferences() {
        val app = InstrumentationRegistry.getInstrumentation().targetContext.applicationContext as AxesApplication
        val repository = app.repository
        val unmetered = repository.unmeteredOnly
        val charging = repository.chargingOnly
        try {
            repository.configureNetwork(true, true)
            assertEquals(NetworkType.UNMETERED, syncConstraints(app).requiredNetworkType)
            assertTrue(syncConstraints(app).requiresCharging())
            assertEquals(NetworkType.CONNECTED, syncConstraints(app, manual = true).requiredNetworkType)
            assertFalse(syncConstraints(app, manual = true).requiresCharging())
        } finally { repository.configureNetwork(unmetered, charging) }
    }
}
