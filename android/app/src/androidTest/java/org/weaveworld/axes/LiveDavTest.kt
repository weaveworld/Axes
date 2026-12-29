package org.weaveworld.axes

import android.content.ContextWrapper
import android.provider.DocumentsContract
import androidx.room.Room
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import okhttp3.OkHttpClient
import okhttp3.Request
import org.junit.Assert.*
import org.junit.Assume.assumeTrue
import org.junit.Test
import org.junit.runner.RunWith
import java.io.File
import java.util.UUID

@RunWith(AndroidJUnit4::class)
class LiveDavTest {
    /** Opt in with an instrumentation argument; no checkout-specific address is compiled into either APK. */
    @Test fun realDavSynchronizationAndAndroidProvider() = runBlocking(Dispatchers.IO) {
        val arguments = InstrumentationRegistry.getArguments()
        val url = arguments.getString("davUrl").orEmpty()
        assumeTrue("Pass -Pandroid.testInstrumentationRunnerArguments.davUrl=... to run live DAV checks", url.isNotEmpty())
        val app = InstrumentationRegistry.getInstrumentation().targetContext.applicationContext as AxesApplication
        val username = arguments.getString("davUsername").orEmpty()
        val password = arguments.getString("davPassword").orEmpty()
        val preserveDates = arguments.getString("preserveDates") == "true"
        val root = DavClient(url, username, password)
        val name = "axes-android-test-${UUID.randomUUID()}"
        root.mkdir(name)
        val testUrl = root.url(name).toString() + "/"
        val client = DavClient(testUrl, username, password)
        val folder = File(app.cacheDir, name).apply { mkdirs() }
        val context = object : ContextWrapper(app) { override fun getFilesDir(): File = folder }
        val db = Room.databaseBuilder(context, AxesDatabase::class.java, File(folder, "test.db").absolutePath).build()
        var providerConnection: String? = null
        try {
            var repository = Repository(context, db, CredentialVault(context))
            val id = repository.addConnection("Live DAV check", testUrl, username, password)
            assertNotNull(db.dao().collection(id, "")!!.token)
            val source = File(folder, "source").apply { writeText("original") }
            val date = java.time.Instant.parse("2001-02-03T04:05:06Z").toEpochMilli()
            if (preserveDates) assertTrue(source.setLastModified(date))
            val fileId = repository.importFile(id, "", "Résumé & notes.txt", source)
            assertTrue(repository.sync())
            if (preserveDates) assertEquals(date, client.stat("Résumé & notes.txt")!!.modified)
            val initial = client.list("", null)
            assertNotNull(initial.token); assertEquals(1, initial.entries.size)
            repository.free(fileId)
            assertEquals("original", repository.cachedFile(fileId).readText())
            if (preserveDates) {
                val cached = repository.cachedFile(fileId)
                assertEquals(date, cached.modified())
                assertTrue(cached.repairModified(date + 86_400_000, sha256(cached)))
                assertTrue(repository.sync())
                assertEquals(date, cached.modified())
            }
            val lease = repository.beginEdit(fileId, false)
            lease.file.writeText("local edit"); repository.finishEdit(lease)
            source.writeText("server edit")
            client.upload("Résumé & notes.txt", source, client.stat("Résumé & notes.txt")!!.etag)
            repository.sync(); repository.sync()
            val listing = client.list("", initial.token)
            assertTrue(listing.entries.any { it.path.contains("conflict") })
            assertEquals("server edit", repository.cachedFile(fileId).readText())
            val interrupted = repository.beginEdit(fileId, false)
            interrupted.file.writeText("recovered edit")
            repository = Repository(context, db, CredentialVault(context))
            assertTrue(repository.sync())
            val downloaded = File(folder, "downloaded")
            client.download("Résumé & notes.txt", downloaded)
            assertEquals("server edit", downloaded.readText())
            val retained = db.dao().documents(id).single { !it.remote }
            assertEquals("recovered edit", repository.cachedFile(retained.id).readText())
            assertTrue(db.dao().operations(id).isEmpty())
            repository.rename(fileId, "renamed.txt"); assertTrue(repository.sync())
            repository.delete(fileId); assertTrue(repository.sync()); assertNull(client.stat("renamed.txt"))

            // Exercise the real exported provider with a restricted column projection and writable descriptor.
            providerConnection = app.repository.addConnection("Provider test", testUrl, username, password)
            val authority = "${app.packageName}.documents"
            app.contentResolver.query(DocumentsContract.buildRootsUri(authority),
                arrayOf(DocumentsContract.Root.COLUMN_ROOT_ID), null, null, null)!!.use { assertTrue(it.count > 0) }
            val parent = DocumentsContract.buildDocumentUri(authority, "root:$providerConnection")
            val uri = DocumentsContract.createDocument(app.contentResolver, parent, "text/plain", "provider.txt")!!
            app.contentResolver.openOutputStream(uri, "wt")!!.use { it.write("through Android picker".toByteArray()) }
            val expected = File(folder, "expected").apply { writeText("through Android picker") }
            withTimeout(10_000) {
                while (app.repository.dao.documentAt(providerConnection!!, "provider.txt")!!.contentHash != sha256(expected)) delay(50)
            }
            app.repository.sync()
            app.contentResolver.openInputStream(uri)!!.use { assertEquals("through Android picker", it.bufferedReader().readText()) }
            client.download("provider.txt", downloaded)
            assertEquals("through Android picker", downloaded.readText())
        } finally {
            try { providerConnection?.let { app.repository.sync(); app.repository.removeConnection(it) } } finally {
                db.close(); context.filesDir.deleteRecursively()
                val cleanup = Request.Builder().url(root.url(name)).delete()
                if (username.isNotEmpty()) cleanup.header("Authorization", okhttp3.Credentials.basic(username, password))
                OkHttpClient().newCall(cleanup.build()).execute().use {
                    check(it.isSuccessful || it.code == 404) { "Could not remove dedicated DAV test folder" }
                }
            }
        }
    }
}
