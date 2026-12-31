package org.weaveworld.axes

import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import org.junit.After
import org.junit.Assert.*
import org.junit.Before
import org.junit.Test
import java.io.File

class DavClientTest {
    @Test fun cancellingOneWorkerLeavesOtherReadersOnTheSamePolicyRunning() {
        val policy = TransferPolicy(minimumFreeBytes = 0)
        val owner = Any()
        val first = File.createTempFile("axes-cancel", ".part")
        val second = File.createTempFile("axes-reader", ".part")
        val executor = java.util.concurrent.Executors.newFixedThreadPool(2)
        server.dispatcher = object : okhttp3.mockwebserver.Dispatcher() {
            override fun dispatch(request: okhttp3.mockwebserver.RecordedRequest) =
                if (request.path!!.endsWith("worker.bin")) MockResponse().setBody("x".repeat(1000))
                    .throttleBody(1, 100, java.util.concurrent.TimeUnit.MILLISECONDS)
                else MockResponse().setBody("other reader").setBodyDelay(1, java.util.concurrent.TimeUnit.SECONDS)
        }
        try {
            val worker = DavClient(server.url("/dav/").toString(), "", "", policy, owner)
            val reader = DavClient(server.url("/dav/").toString(), "", "", policy, Any())
            val cancelled = executor.submit<java.io.IOException?> {
                try { worker.download("worker.bin", first, null); null } catch (e: java.io.IOException) { e }
            }
            assertNotNull(server.takeRequest(5, java.util.concurrent.TimeUnit.SECONDS))
            val continuing = executor.submit<DavDownload> { reader.download("reader.bin", second, null) }
            assertNotNull(server.takeRequest(5, java.util.concurrent.TimeUnit.SECONDS))
            DavClient.cancelTransfers(policy, owner)
            assertNotNull(cancelled.get(5, java.util.concurrent.TimeUnit.SECONDS))
            continuing.get(5, java.util.concurrent.TimeUnit.SECONDS)
            assertEquals("other reader", second.readText())
        } finally {
            DavClient.cancelTransfers(policy); executor.shutdownNow(); first.delete(); second.delete()
        }
    }

    @Test fun resumedDownloadUsesTheRangeTotalEvenWhenListingLengthWasUnknown() {
        val target = File.createTempFile("axes-resume", ".part")
        val body = "a".repeat(100_000)
        try {
            server.enqueue(MockResponse().setBody(body).setHeader("ETag", "\"one\"")
                .setSocketPolicy(okhttp3.mockwebserver.SocketPolicy.DISCONNECT_DURING_RESPONSE_BODY))
            assertThrows(java.io.IOException::class.java) { client.download("large.bin", target, "\"one\"", resume = true) }
            val offset = target.length()
            server.enqueue(MockResponse().setResponseCode(206).setHeader("ETag", "\"one\"")
                .setHeader("Content-Range", "bytes $offset-${body.length - 1}/${body.length}").setChunkedBody("bad", 3))
            assertThrows(java.io.IOException::class.java) { client.download("large.bin", target, "\"one\"", resume = true) }
            assertTrue(File(target.path + ".resume").exists())
            assertEquals(offset, target.length())
            server.enqueue(MockResponse().setResponseCode(206).setHeader("ETag", "\"one\"")
                .setHeader("Content-Range", "bytes $offset-${body.length - 1}/${body.length}").setBody(body.substring(offset.toInt())))
            client.download("large.bin", target, "\"one\"", resume = true)
            assertEquals(body, target.readText())
        } finally { target.delete(); File(target.path + ".resume").delete() }
    }
    @Test fun interruptedDownloadResumesWithTheSameVersionAfterClientRestart() {
        val target = File.createTempFile("axes-resume", ".part")
        val body = "a".repeat(200_000)
        try {
            server.enqueue(MockResponse().setBody(body).setHeader("ETag", "\"one\"")
                .setSocketPolicy(okhttp3.mockwebserver.SocketPolicy.DISCONNECT_DURING_RESPONSE_BODY))
            assertThrows(java.io.IOException::class.java) { client.download("large.bin", target, "\"one\"", body.length.toLong(), true) }
            val offset = target.length()
            assertTrue(offset in 1 until body.length.toLong())
            client = DavClient(server.url("/dav/").toString(), "", "")
            server.enqueue(MockResponse().setResponseCode(206).setHeader("ETag", "\"one\"")
                .setHeader("Content-Range", "bytes $offset-${body.length - 1}/${body.length}").setBody(body.substring(offset.toInt())))
            client.download("large.bin", target, "\"one\"", body.length.toLong(), true)
            assertEquals(body, target.readText())
            server.takeRequest()
            assertEquals("bytes=$offset-", server.takeRequest().getHeader("Range"))
            assertFalse(File(target.path + ".resume").exists())
        } finally { target.delete(); File(target.path + ".resume").delete() }
    }

    @Test fun downloadRangeFallbackAndChangedVersionNeverAppendIncorrectBytes() {
        val target = File.createTempFile("axes-resume", ".part")
        val body = "a".repeat(100_000)
        try {
            server.enqueue(MockResponse().setBody(body).setHeader("ETag", "\"one\"")
                .setSocketPolicy(okhttp3.mockwebserver.SocketPolicy.DISCONNECT_DURING_RESPONSE_BODY))
            assertThrows(java.io.IOException::class.java) { client.download("large.bin", target, "\"one\"", body.length.toLong(), true) }
            server.enqueue(MockResponse().setBody(body).setHeader("ETag", "\"one\""))
            client.download("large.bin", target, "\"one\"", body.length.toLong(), true)
            assertEquals(body, target.readText())
            server.enqueue(MockResponse().setBody(body).setHeader("ETag", "\"one\"")
                .setSocketPolicy(okhttp3.mockwebserver.SocketPolicy.DISCONNECT_DURING_RESPONSE_BODY))
            assertThrows(java.io.IOException::class.java) { client.download("large.bin", target, "\"one\"", body.length.toLong(), true) }
            val newer = "z".repeat(body.length)
            server.enqueue(MockResponse().setBody(newer).setHeader("ETag", "\"two\""))
            client.download("large.bin", target, "\"two\"", newer.length.toLong(), true)
            repeat(3) { server.takeRequest() }
            assertNull(server.takeRequest().getHeader("Range"))
            assertEquals(newer, target.readText())
        } finally { target.delete(); File(target.path + ".resume").delete() }
    }
    private lateinit var server: MockWebServer
    private lateinit var client: DavClient
    @Before fun start() { server = MockWebServer(); server.start(); client = DavClient(server.url("/dav/").toString(), "", "") }
    @After fun stop() { server.shutdown() }

    @Test fun uploadsAndDownloadsPreserveUtcDatesAtHttpPrecision() {
        val source = File.createTempFile("axes", "upload")
        val target = File.createTempFile("axes", "download")
        val date = java.time.OffsetDateTime.parse("2001-02-03T09:35:06.789+05:30").toInstant().toEpochMilli()
        try {
            source.writeText("bytes"); assertTrue(source.setLastModified(date))
            server.enqueue(MockResponse().setResponseCode(201).setHeader("ETag", "\"one\""))
            client.upload("dated.txt", source, null)
            val upload = server.takeRequest()
            assertEquals("Sat, 03 Feb 2001 04:05:06 GMT", upload.getHeader("Last-Modified"))
            assertNull(upload.getHeader("X-OC-Mtime")); assertNull(upload.getHeader("X-Once-Modified"))
            assertEquals("*", upload.getHeader("If-None-Match"))
            assertEquals("bytes", upload.body.readUtf8())
            server.enqueue(MockResponse().setBody("bytes").setHeader("ETag", "\"one\"")
                .setHeader("Last-Modified", "Sat, 03 Feb 2001 04:05:06 GMT"))
            val downloaded = client.download("dated.txt", target, "\"one\"", 5)
            assertEquals(date / 1000 * 1000, downloaded.modified)
            assertEquals(downloaded.modified, target.lastModified())
            assertEquals("bytes", target.readText())
        } finally { source.delete(); target.delete() }
    }

    @Test fun initialAndIncrementalSyncPreserveExactNamesAndDeletions() {
        server.enqueue(MockResponse().setResponseCode(207).setBody("<d:multistatus xmlns:d='DAV:'><d:sync-collection/></d:multistatus>"))
        server.enqueue(MockResponse().setResponseCode(207).setBody("""<d:multistatus xmlns:d="DAV:">
            ${entry("/dav/Case%20%26%20%C3%A1.txt", "&quot;one&quot;")}
            ${entry("/dav/case%20%26%20%C3%A1.txt", "&quot;two&quot;")}
            <d:sync-token>token&amp;1</d:sync-token></d:multistatus>"""))
        val initial = client.list("", null)
        assertTrue(initial.full); assertEquals(2, initial.entries.size); assertEquals("token&1", initial.token)
        assertEquals("Case & á.txt", initial.entries[0].path)
        server.enqueue(MockResponse().setResponseCode(207).setBody("""<d:multistatus xmlns:d="DAV:">
            <d:response><d:href>/dav/Case%20%26%20%C3%A1.txt</d:href><d:status>HTTP/1.1 404 Not Found</d:status></d:response>
            <d:sync-token>token2</d:sync-token></d:multistatus>"""))
        val delta = client.list("", initial.token)
        assertFalse(delta.full); assertEquals(setOf("Case & á.txt"), delta.deleted)
        assertEquals("PROPFIND", server.takeRequest().method); assertEquals("REPORT", server.takeRequest().method)
        assertTrue(server.takeRequest().body.readUtf8().contains("token&amp;1"))
    }

    @Test fun expiredTokenRestartsWithCompleteSnapshot() {
        server.enqueue(MockResponse().setResponseCode(403).setBody("<d:error xmlns:d='DAV:'><d:valid-sync-token/></d:error>"))
        server.enqueue(MockResponse().setResponseCode(207).setBody("<d:multistatus xmlns:d='DAV:'><d:sync-token>fresh</d:sync-token></d:multistatus>"))
        val listing = client.list("", "expired")
        assertTrue(listing.full); assertEquals("fresh", listing.token)
        server.takeRequest(); assertTrue(server.takeRequest().body.readUtf8().contains("<d:sync-token></d:sync-token>"))
    }

    @Test fun paginatedSyncCombinesPagesBeforeReturningToken() {
        server.enqueue(MockResponse().setResponseCode(207).setBody("""<d:multistatus xmlns:d="DAV:">
            ${entry("/dav/one", "&quot;1&quot;")}<d:response><d:href>/dav/</d:href><d:status>HTTP/1.1 507 Insufficient Storage</d:status>
            <d:error><d:number-of-matches-within-limits/></d:error></d:response><d:sync-token>page2</d:sync-token></d:multistatus>"""))
        server.enqueue(MockResponse().setResponseCode(207).setBody("""<d:multistatus xmlns:d="DAV:">
            ${entry("/dav/two", "&quot;2&quot;")}<d:sync-token>done</d:sync-token></d:multistatus>"""))
        val listing = client.list("", "before")
        assertEquals(listOf("one", "two"), listing.entries.map(DavEntry::path)); assertEquals("done", listing.token)
    }

    @Test fun unsupportedReportsFallBackToDepthOnePropfind() {
        server.enqueue(MockResponse().setResponseCode(405).setBody("<!DOCTYPE html><html>Unsupported REPORT</html>"))
        server.enqueue(MockResponse().setResponseCode(207).setBody("""<d:multistatus xmlns:d="DAV:">
            ${entry("/dav/", "").replace("<d:resourcetype/>", "<d:resourcetype><d:collection/></d:resourcetype>")}
            ${entry("/dav/one", "&quot;1&quot;")}</d:multistatus>"""))
        val listing = client.list("", "old")
        assertTrue(listing.full); assertNull(listing.token); assertEquals("one", listing.entries.single().path)
        server.takeRequest(); assertEquals("1", server.takeRequest().getHeader("Depth"))
    }

    @Test fun incompleteSnapshotsAndFailedDeltasCannotAdvanceState() {
        server.enqueue(MockResponse().setResponseCode(501).setBody("unsupported"))
        server.enqueue(MockResponse().setResponseCode(207).setBody("<d:multistatus xmlns:d='DAV:'/>"))
        assertThrows(java.io.IOException::class.java) { client.list("", "old") }
        server.enqueue(MockResponse().setResponseCode(207).setBody("""<d:multistatus xmlns:d="DAV:">
            <d:response><d:href>/dav/file</d:href><d:status>HTTP/1.1 503 Busy</d:status></d:response>
            <d:sync-token>next</d:sync-token></d:multistatus>"""))
        assertThrows(java.io.IOException::class.java) { client.list("", "old") }
    }

    @Test fun partialTransferResponsesAreNotSuccess() {
        val file = File.createTempFile("axes", "test")
        try {
            server.enqueue(MockResponse().setResponseCode(206).setBody("part"))
            assertThrows(DavException::class.java) { client.download("a", file) }
            server.enqueue(MockResponse().setResponseCode(207))
            assertThrows(DavException::class.java) { client.delete("a", "\"v1\"") }
            server.enqueue(MockResponse().setResponseCode(207))
            assertThrows(DavException::class.java) { client.move("a", "b", "\"v1\"") }
        } finally { file.delete() }
    }

    @Test fun collectionRequestsUseTrailingSlashAndPartialPropfindFails() {
        server.enqueue(MockResponse().setResponseCode(405))
        server.enqueue(MockResponse().setResponseCode(207).setBody("""<d:multistatus xmlns:d="DAV:"><d:response>
            <d:href>/dav/folder/</d:href><d:status>HTTP/1.1 507 Insufficient Storage</d:status></d:response></d:multistatus>"""))
        assertThrows(java.io.IOException::class.java) { client.list("folder", "old") }
        assertEquals("/dav/folder/", server.takeRequest().path)
        assertEquals("/dav/folder/", server.takeRequest().path)
    }

    @Test fun listingDoesNotEscapeConnectionOrIncludeGrandchildren() {
        server.enqueue(MockResponse().setResponseCode(207).setBody("""<d:multistatus xmlns:d="DAV:">
            ${entry("https://elsewhere.example/dav/foreign", "&quot;1&quot;")}${entry("/dav-other/foreign", "&quot;1&quot;")}
            ${entry("/dav/folder/grandchild", "&quot;1&quot;")}${entry("/dav/valid", "&quot;1&quot;")}
            <d:sync-token>ok</d:sync-token></d:multistatus>"""))
        assertEquals(listOf("valid"), client.list("", "old").entries.map(DavEntry::path))
    }

    @Test fun writesAndDeletesUsePreconditions() {
        val file = File.createTempFile("axes", "test").apply { writeText("local") }
        try {
            server.enqueue(MockResponse().setResponseCode(201).setHeader("ETag", "\"new\""))
            assertEquals("\"new\"", client.upload("a #.txt", file, null).etag)
            server.takeRequest().let { assertEquals("*", it.getHeader("If-None-Match")); assertEquals("/dav/a%20%23.txt", it.path) }
            server.enqueue(MockResponse().setResponseCode(204)); client.upload("a", file, "\"base\"")
            assertEquals("\"base\"", server.takeRequest().getHeader("If-Match"))
            server.enqueue(MockResponse().setResponseCode(404)); client.delete("a", "\"base\"")
            assertEquals("\"base\"", server.takeRequest().getHeader("If-Match"))
        } finally { file.delete() }
    }

    @Test fun proxyRenameRetryPreservesBothPreconditions() {
        server.enqueue(MockResponse().setResponseCode(502))
        server.enqueue(MockResponse().setResponseCode(201))
        client.move("old", "new name", "\"base\"")
        val first = server.takeRequest()
        val second = server.takeRequest()
        assertEquals(server.url("/dav/new%20name").toString(), first.getHeader("Destination"))
        assertEquals("/dav/new%20name", second.getHeader("Destination"))
        assertEquals("F", second.getHeader("Overwrite"))
        assertEquals("\"base\"", second.getHeader("If-Match"))
    }

    @Test fun staleWriteIsReportedAsConflict() {
        server.enqueue(MockResponse().setResponseCode(412))
        val file = File.createTempFile("axes", "test")
        try { client.upload("a", file, "\"old\""); fail("Expected a conflict") }
        catch (e: DavException) { assertEquals(412, e.status) } finally { file.delete() }
    }

    @Test fun redirectsAreNotFollowed() {
        server.enqueue(MockResponse().setResponseCode(302).setHeader("Location", "https://elsewhere.example/"))
        val file = File.createTempFile("axes", "test")
        try { client.download("a", file); fail("Expected a redirect error") }
        catch (e: DavException) { assertEquals(302, e.status) } finally { file.delete() }
        assertEquals(1, server.requestCount)
    }

    @Test fun separateClientsReuseTheConnectionPool() {
        val first = File.createTempFile("axes", "test")
        val second = File.createTempFile("axes", "test")
        try {
            server.enqueue(MockResponse().setBody("first"))
            client.download("first", first)
            server.enqueue(MockResponse().setBody("second"))
            DavClient(server.url("/dav").toString(), "", "").download("second", second)
            assertEquals("first", first.readText()); assertEquals("second", second.readText())
            assertEquals(0, server.takeRequest().sequenceNumber)
            assertEquals(1, server.takeRequest().sequenceNumber)
        } finally { first.delete(); second.delete() }
    }

    @Test fun passwordsRequireTlsAndMustNotBeEmbeddedInUrls() {
        assertThrows(IllegalArgumentException::class.java) { DavClient("http://dav.example.com/", "user", "secret") }
        assertThrows(IllegalArgumentException::class.java) { DavClient("https://user:secret@dav.example.com/", "", "") }
        assertThrows(IllegalArgumentException::class.java) { client.url("../outside") }
    }

    @Test fun cyclicPaginationAndMissingTokensFailWithoutAdvancingState() {
        server.enqueue(MockResponse().setResponseCode(207).setBody("""<d:multistatus xmlns:d="DAV:"><d:response><d:href>/dav/</d:href>
            <d:error><d:number-of-matches-within-limits/></d:error></d:response><d:sync-token>same</d:sync-token></d:multistatus>"""))
        assertThrows(java.io.IOException::class.java) { client.list("", "same") }
        server.enqueue(MockResponse().setResponseCode(207).setBody("<d:multistatus xmlns:d='DAV:'/>"))
        assertThrows(java.io.IOException::class.java) { client.list("", "old") }
    }

    private fun entry(href: String, etag: String) = """<d:response><d:href>$href</d:href><d:propstat><d:prop>
        <d:resourcetype/><d:getetag>$etag</d:getetag><d:getcontentlength>5</d:getcontentlength>
        </d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>"""
}
