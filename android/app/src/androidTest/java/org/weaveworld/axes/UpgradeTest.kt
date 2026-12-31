package org.weaveworld.axes

import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.runBlocking
import okhttp3.mockwebserver.Dispatcher
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.mockwebserver.RecordedRequest
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import java.io.File

/** Invoked on each side of an actual APK replacement. The orchestration script never uninstalls the app. */
@RunWith(AndroidJUnit4::class)
class UpgradeTest {
    @Test fun preserveDataAcrossUpdate() = runBlocking(Dispatchers.IO) {
        val app = InstrumentationRegistry.getInstrumentation().targetContext.applicationContext as AxesApplication
        val repo = app.repository
        val phase = InstrumentationRegistry.getArguments().getString("upgradePhase")
        org.junit.Assume.assumeTrue("Run with test-upgrade.ps1", phase != null)
        val marker = File(app.filesDir, "upgrade-check.json")
        val server = MockWebServer()
        var uploaded: String? = null
        var uploadedDate: Long? = null
        val sourceDate = java.time.Instant.parse("2001-02-03T04:05:06Z").toEpochMilli()
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse {
                if (request.method == "PUT") {
                    if (phase == "seed") return MockResponse().setResponseCode(503)
                    uploaded = request.body.readUtf8()
                    request.getHeader("Last-Modified")?.let {
                        uploadedDate = java.time.ZonedDateTime.parse(it, java.time.format.DateTimeFormatter.RFC_1123_DATE_TIME)
                            .toInstant().toEpochMilli()
                    }
                    return MockResponse().setResponseCode(201).setHeader("ETag", "\"uploaded\"")
                }
                if (request.method == "GET") return if (request.path == "/pending.txt")
                    MockResponse().setHeader("ETag", "\"uploaded\"").setBody(uploaded.orEmpty()).apply {
                        uploadedDate?.let { setHeader("Last-Modified", "Sat, 03 Feb 2001 04:05:06 GMT") }
                    } else
                    MockResponse().setHeader("ETag", "\"cached\"").setBody("offline content")
                if (request.method == "REPORT") return MockResponse().setResponseCode(405)
                val paths = if (request.getHeader("Depth") == "0") listOf("/")
                    else listOf("/", "/cached.txt") + if (uploaded == null) emptyList() else listOf("/pending.txt")
                return MockResponse().setResponseCode(207).setBody("<d:multistatus xmlns:d='DAV:'>" + paths.joinToString("") {
                    val body = if (it == "/cached.txt") "offline content" else uploaded.orEmpty()
                    val tag = if (it == "/cached.txt") "cached" else "uploaded"
                    "<d:response><d:href>$it</d:href><d:propstat><d:prop><d:resourcetype>" +
                        (if (it == "/") "<d:collection/>" else "") + "</d:resourcetype><d:getetag>&quot;$tag&quot;</d:getetag>" +
                        "<d:getcontentlength>${body.length}</d:getcontentlength></d:prop><d:status>HTTP/1.1 200 OK</d:status>" +
                        "</d:propstat></d:response>"
                } + "</d:multistatus>")
            }
        }
        try {
            if (phase == "seed") {
                assertTrue("Use an emulator without Axes data", repo.dao.connections().isEmpty())
                server.start()
                val cid = repo.addConnection("Upgrade connection", server.url("/").toString(), "", "")
                repo.pause(cid)
                repo.dao.put(Connection("upgrade-credentials", "Saved account", "https://example.invalid/dav/", "upgrade", paused = true))
                CredentialVault(app).save("upgrade-credentials", "upgrade-only-secret")
                val cached = repo.dao.documentAt(cid, "cached.txt")!!
                app.contentResolver.openInputStream(android.provider.DocumentsContract.buildDocumentUri(
                    "${app.packageName}.documents", cached.id))!!.use { assertEquals("offline content", it.bufferedReader().readText()) }
                repo.pin(cached.id, true)
                val source = File(app.cacheDir, "upgrade-source").apply { writeText("unsent edit"); setLastModified(sourceDate) }
                val pending = repo.importFile(cid, "", "pending.txt", source)
                source.delete()
                // Freeze a failed transfer before replacing the APK, preserving an actual retry snapshot and its date.
                repo.pause(cid)
                assertFalse(repo.sync())
                repo.pause(cid)
                val operation = repo.dao.operations(cid).single()
                repo.dao.put(CollectionState(cid, "", "upgrade-token"))
                marker.writeText(JSONObject().put("connection", cid).put("url", server.url("/").toString())
                    .put("cached", cached.id).put("pending", pending).put("operation", operation.id)
                    .put("payload", operation.payload).toString())
            } else {
                assertEquals("verify", phase)
                val saved = JSONObject(marker.readText())
                val cid = saved.getString("connection")
                val connection = repo.dao.connection(cid)!!
                assertEquals(2, repo.dao.connections().size)
                assertEquals("Upgrade connection", connection.name)
                assertEquals(saved.getString("url"), connection.url)
                assertEquals("", connection.username)
                assertTrue(connection.paused)
                val account = repo.dao.connection("upgrade-credentials")!!
                assertEquals("https://example.invalid/dav/", account.url)
                assertEquals("upgrade", account.username)
                assertTrue(account.paused)
                assertEquals("upgrade-only-secret", CredentialVault(app).password(account.id))
                assertEquals("upgrade-token", repo.dao.collection(cid, "")!!.token)
                val cached = repo.dao.document(saved.getString("cached"))!!
                assertTrue(cached.cached && cached.pinned)
                assertEquals("offline content", repo.cachedFile(cached.id).readText())
                val pending = repo.dao.document(saved.getString("pending"))!!
                assertTrue(pending.dirty)
                assertEquals("unsent edit", repo.cachedFile(pending.id).readText())
                val operation = repo.dao.operations(cid).single()
                assertEquals(saved.getString("operation"), operation.id)
                assertEquals(saved.getString("payload"), operation.payload)
                assertEquals("unsent edit", File(app.filesDir, "pending/${operation.payload}").readText())
                assertEquals(sourceDate, File(app.filesDir, "pending/${operation.payload}").lastModified())
                // The old fixture stopped before APK replacement. Move only the verified test connection
                // to the new fixture's port after asserting the original URL and all retained data above.
                server.start()
                repo.dao.put(connection.copy(url = server.url("/").toString()))
                repo.pause(cid)
                assertTrue(repo.sync())
                assertEquals("unsent edit", uploaded)
                assertEquals(sourceDate, uploadedDate)
                assertEquals(sourceDate, repo.cachedFile(pending.id).modified())
                assertTrue(repo.dao.operations(cid).isEmpty())
                assertFalse(repo.dao.document(pending.id)!!.dirty)
                marker.delete()
                repo.removeConnection(cid)
                repo.removeConnection(account.id)
            }
        } finally { server.shutdown() }
    }
}
