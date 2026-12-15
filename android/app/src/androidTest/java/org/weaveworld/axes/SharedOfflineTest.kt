package org.weaveworld.axes

import android.provider.DocumentsContract
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.runBlocking
import okhttp3.mockwebserver.Dispatcher
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.mockwebserver.RecordedRequest
import okio.Buffer
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import java.io.File
import java.nio.ByteBuffer
import java.nio.ByteOrder
import kotlin.math.PI
import kotlin.math.sin

/** Run seed, select Internal storage/Axes in the app, then update and offline across actual process/device restarts.
 * VLC can favourite the resulting connection folder and put Sound.wav in a playlist between these phases. */
@RunWith(AndroidJUnit4::class)
class SharedOfflineTest {
    @Test fun mediaSurvivesMigrationAndRestart() = runBlocking(Dispatchers.IO) {
        val phase = InstrumentationRegistry.getArguments().getString("sharedOfflinePhase")
        org.junit.Assume.assumeTrue("Run with sharedOfflinePhase=seed, update or offline", phase != null)
        val app = InstrumentationRegistry.getInstrumentation().targetContext.applicationContext as AxesApplication
        val repo = app.repository
        val marker = File(app.filesDir, "shared-offline-check.json")
        if (phase == "offline") {
            val saved = JSONObject(marker.readText())
            val uri = repo.cachedFile(saved.getString("sound")).uri
            assertEquals(saved.getString("uri"), uri.toString())
            assertFalse(File(app.filesDir, "content/${saved.getString("sound")}").exists())
            assertEquals(saved.getString("hash"), sha256(repo.cachedFile(saved.getString("sound"))))
            assertTrue(repo.dao.operations(saved.getString("connection")).isEmpty())
            return@runBlocking
        }
        val data = ByteBuffer.allocate(44 + 8000 * 2 * 30).order(ByteOrder.LITTLE_ENDIAN).apply {
            put("RIFF".toByteArray()); putInt(capacity() - 8); put("WAVEfmt ".toByteArray()); putInt(16)
            putShort(1); putShort(1); putInt(8000); putInt(16000); putShort(2); putShort(16)
            put("data".toByteArray()); putInt(capacity() - 44)
            repeat(8000 * 30) { putShort((sin(2 * PI * (if (phase == "seed") 440 else 880) * it / 8000) * 2000).toInt().toShort()) }
        }.array()
        var uploaded: ByteArray? = null
        val server = MockWebServer()
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse {
                val path = request.requestUrl!!.encodedPath.removePrefix("/")
                if (request.method == "PUT") {
                    uploaded = request.body.readByteArray()
                    return MockResponse().setResponseCode(201).setHeader("ETag", "\"uploaded\"")
                }
                val sound = path == "Sound.wav"
                val body = if (sound) data else uploaded ?: ByteArray(0)
                val tag = if (sound) "sound-$phase" else "uploaded"
                if (request.method == "GET") return MockResponse().setBody(Buffer().write(body)).setHeader("ETag", "\"$tag\"")
                if (request.method == "PROPFIND") {
                    val paths = if (request.getHeader("Depth") == "0") listOf(path)
                        else listOf("", "Sound.wav") + if (uploaded == null) emptyList() else listOf("Queued.txt")
                    return MockResponse().setResponseCode(207).setBody("<d:multistatus xmlns:d='DAV:'>" + paths.joinToString("") {
                        val root = it.isEmpty()
                        val bytes = if (it == "Sound.wav") data else uploaded ?: ByteArray(0)
                        val etag = if (it == "Sound.wav") "sound-$phase" else "uploaded"
                        "<d:response><d:href>/$it</d:href><d:propstat><d:prop><d:resourcetype>" +
                            (if (root) "<d:collection/>" else "") + "</d:resourcetype><d:getetag>&quot;$etag&quot;</d:getetag>" +
                            "<d:getcontentlength>${bytes.size}</d:getcontentlength></d:prop>" +
                            "<d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>"
                    } + "</d:multistatus>")
                }
                return MockResponse().setResponseCode(405)
            }
        }
        server.start(19345)
        try {
            if (phase == "seed") {
                check(repo.offline.root == null) { "Seed this check before configuring shared storage" }
                val cid = repo.addConnection("VLC offline check", server.url("/").toString(), "", "")
                repo.dao.put(repo.dao.connection(cid)!!.copy(paused = true))
                val sound = repo.dao.documentAt(cid, "Sound.wav")!!
                repo.cachedFile(sound.id); repo.pin(sound.id, true)
                val source = File(app.cacheDir, "queued-test.txt").apply { writeText("unsent before migration") }
                val pending = repo.importFile(cid, "", "Queued.txt", source)
                repo.pin(pending, true); source.delete()
                marker.writeText(JSONObject().put("connection", cid).put("sound", sound.id).put("pending", pending).toString())
                assertTrue(File(app.filesDir, "content/${sound.id}").exists())
            } else {
                val saved = JSONObject(marker.readText())
                val cid = saved.getString("connection")
                val id = saved.getString("sound")
                assertNotNull(repo.offline.root)
                assertFalse(File(app.filesDir, "content/$id").exists())
                val uri = repo.cachedFile(id).uri
                assertTrue(DocumentsContract.getDocumentId(uri).endsWith("/Sound.wav"))
                assertEquals("unsent before migration", repo.cachedFile(saved.getString("pending")).readText())
                assertTrue(repo.dao.operations(cid).isNotEmpty())
                repo.dao.put(repo.dao.connection(cid)!!.copy(paused = false))
                assertTrue(repo.sync())
                repo.dao.put(repo.dao.connection(cid)!!.copy(paused = true))
                assertArrayEquals(data, repo.cachedFile(id).inputStream().use { it.readBytes() })
                assertEquals(uri, repo.cachedFile(id).uri)
                assertEquals("unsent before migration", uploaded!!.toString(Charsets.UTF_8))
                marker.writeText(saved.put("uri", uri.toString()).put("hash", sha256(repo.cachedFile(id))).toString())
            }
        } finally { server.shutdown() }
    }
}
