package org.weaveworld.axes

import okhttp3.Credentials
import okhttp3.HttpUrl
import okhttp3.HttpUrl.Companion.toHttpUrl
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import org.xmlpull.v1.XmlPullParser
import org.xmlpull.v1.XmlPullParserFactory
import java.io.File
import java.io.IOException
import java.time.ZonedDateTime
import java.time.Instant
import java.time.ZoneOffset
import java.time.format.DateTimeFormatter
import java.util.Locale
import java.util.concurrent.TimeUnit

data class DavEntry(val path: String, val directory: Boolean, val etag: String?, val size: Long, val modified: Long)
data class DavListing(val entries: List<DavEntry>, val deleted: Set<String>, val token: String?, val full: Boolean)
data class DavDownload(val etag: String?, val modified: Long)
data class DavUpload(val etag: String?, val modified: Long = 0, val checksum: String? = null)
class DavException(val status: Int, message: String) : IOException("HTTP $status: $message")

/** A connection is confined to its configured DAV root; credentials never follow redirects. */
class DavClient(url: String, private val username: String, private val password: String,
    private val transfers: TransferPolicy = TransferPolicy(), private val requestOwner: Any? = null) {
    val root: HttpUrl = url.toHttpUrl().let { parsed ->
        require(parsed.query == null && parsed.fragment == null) { "Use a folder URL without a query or fragment" }
        require(parsed.username.isEmpty() && parsed.password.isEmpty()) { "Enter credentials separately" }
        parsed.newBuilder().apply { if (!parsed.encodedPath.endsWith('/')) addPathSegment("") }.build()
    }
    init { require(root.isHttps || (username.isEmpty() && password.isEmpty())) { "Passwords require HTTPS" } }

    fun url(path: String, directory: Boolean = false): HttpUrl = root.newBuilder().apply {
        if (path.isNotEmpty()) path.split('/').forEach {
            require(it.isNotEmpty() && it != "." && it != "..") { "Invalid DAV path" }
            addPathSegment(it)
        }
        if (directory && path.isNotEmpty()) addPathSegment("")
    }.build()

    private fun request(path: String, directory: Boolean = false): Request.Builder = Request.Builder().url(url(path, directory))
        .tag(TransferPolicy::class.java, transfers).tag(Any::class.java, requestOwner).apply {
        if (username.isNotEmpty() || password.isNotEmpty()) header("Authorization", Credentials.basic(username, password))
    }

    fun list(path: String, previousToken: String?): DavListing {
        var token = previousToken
        if (token == null) {
            val discovery = request(path, true).header("Depth", "0").method("PROPFIND", """
                <d:propfind xmlns:d="DAV:"><d:prop><d:supported-report-set/></d:prop></d:propfind>
            """.trimIndent().toRequestBody(XML)).build()
            val call = http.newCall(discovery)
            transfers.calls.add(call)
            try { call.execute().use { response ->
                if (!response.isSuccessful) throw DavException(response.code, "Cannot read folder")
                if (!parse(response.body!!.string()).contains("sync-collection")) return propfind(path)
            } } finally { transfers.calls.remove(call) }
        }
        val entries = linkedMapOf<String, DavEntry>()
        val deleted = linkedSetOf<String>()
        val seen = hashSetOf<String>()
        var full = previousToken == null
        var restarted = false
        while (true) {
            val escaped = token.orEmpty().replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;")
            val report = """<d:sync-collection xmlns:d="DAV:"><d:sync-token>$escaped</d:sync-token>
                <d:sync-level>1</d:sync-level><d:prop><d:resourcetype/><d:getetag/><d:getcontentlength/>
                <d:getlastmodified/></d:prop></d:sync-collection>""".trimIndent()
            val call = http.newCall(request(path, true).method("REPORT", report.toRequestBody(XML)).build())
            transfers.calls.add(call)
            try { call.execute().use { response ->
                if (response.code == 405 || response.code == 501) return propfind(path)
                if (response.code == 403 && !restarted && token != null &&
                    parse(response.body!!.string()).contains("valid-sync-token")) {
                    restarted = true
                    token = null; full = true; entries.clear(); deleted.clear(); seen.clear()
                } else {
                    if (response.code != 207) throw DavException(response.code, "DAV synchronization failed")
                    val xml = parse(response.body!!.string())
                    val page = listing(xml, path, report = true)
                    page.entries.forEach { entries[it.path] = it; deleted.remove(it.path) }
                    page.deleted.forEach { entries.remove(it); deleted.add(it) }
                    val next = xml.children.firstOrNull { it.name == "sync-token" }?.text?.trim()?.takeIf(String::isNotEmpty)
                        ?: throw IOException("DAV sync response omitted its token")
                    val more = xml.children.any { it.name == "response" && it.contains("number-of-matches-within-limits") }
                    if (!more) return DavListing(entries.values.toList(), deleted, next, full)
                    if (!seen.add(next) || next == token) throw IOException("DAV sync pagination did not advance")
                    token = next
                }
            } } finally { transfers.calls.remove(call) }
        }
    }

    private fun propfind(path: String): DavListing {
        val body = """<d:propfind xmlns:d="DAV:"><d:prop><d:resourcetype/><d:getetag/>
            <d:getcontentlength/><d:getlastmodified/></d:prop></d:propfind>""".trimIndent()
        val call = http.newCall(request(path, true).header("Depth", "1").method("PROPFIND", body.toRequestBody(XML)).build())
        transfers.calls.add(call)
        try { call.execute().use {
            if (it.code != 207) throw DavException(it.code, "Cannot list folder")
            return listing(parse(it.body!!.string()), path, report = false)
        } } finally { transfers.calls.remove(call) }
    }

    fun stat(path: String, directory: Boolean = false): DavEntry? {
        val body = """<d:propfind xmlns:d="DAV:"><d:prop><d:resourcetype/><d:getetag/>
            <d:getcontentlength/><d:getlastmodified/></d:prop></d:propfind>""".trimIndent()
        val call = http.newCall(request(path, directory).header("Depth", "0").method("PROPFIND", body.toRequestBody(XML)).build())
        transfers.calls.add(call)
        try { call.execute().use {
            if (it.code == 404) return null
            if (it.code != 207) throw DavException(it.code, "Cannot read file properties")
            return parse(it.body!!.string()).children.filter { n -> n.name == "response" }.mapNotNull { n -> entry(n) }
                .firstOrNull { n -> n.path == path }
        } } finally { transfers.calls.remove(call) }
    }

    fun download(path: String, target: File, etag: String? = null, size: Long = -1, resume: Boolean = false): DavDownload {
        val journal = File(target.path + ".resume")
        val identity = listOf(root.toString(), username, path, etag.orEmpty(), size.toString()).joinToString("") { "${it.length}:$it" }
        val strong = etag != null && !etag.startsWith("W/")
        var completeLength = size
        var offset = if (resume && strong && target.exists() && journal.exists() && journal.readText() == identity)
            target.length().takeIf { size < 0 || it < size } ?: 0 else 0
        if (resume) {
            if (offset == 0L) check(!target.exists() || target.delete()) { "Cannot replace partial download" }
            journal.writeText(identity)
        }
        val download = request(path).header("Accept-Encoding", "identity")
        if (strong) download.header("If-Match", etag!!)
        if (offset > 0) download.header("Range", "bytes=$offset-")
        val call = http.newCall(download.get().build())
        transfers.calls.add(call)
        try { call.execute().use {
            val tag = it.header("ETag")
            if (it.code == 200 && it.header("Content-Range") == null) offset = 0
            else {
                val range = Regex("bytes ([0-9]+)-([0-9]+)/([0-9]+)").matchEntire(it.header("Content-Range").orEmpty())
                val from = range?.groupValues?.get(1)?.toLongOrNull()
                val to = range?.groupValues?.get(2)?.toLongOrNull()
                val total = range?.groupValues?.get(3)?.toLongOrNull()
                if (offset <= 0 || it.code != 206 || tag != etag || from != offset || total == null || to != total - 1 ||
                    size >= 0 && total != size || it.body!!.contentLength().let { count -> count >= 0 && count != total - offset })
                    throw DavException(it.code, "Cannot validate resumed download")
                completeLength = total
            }
            if (it.header("Content-Encoding")?.equals("identity", true) == false)
                throw IOException("A byte-range download requires an unencoded representation")
            val bytes = transfers.reserveDisk(target, it.body!!.contentLength().takeIf { n -> n >= 0 } ?: size.coerceAtLeast(0)).use { _ ->
                it.body!!.byteStream().use { input -> java.io.FileOutputStream(target, offset > 0).use { output ->
                    val buffer = ByteArray(64 * 1024)
                    var total = offset
                    var nextCheck = 0L
                    while (true) {
                        val count = input.read(buffer)
                        if (count < 0) break
                        if (total >= nextCheck) {
                            transfers.checkSpace(target.parentFile!!.usableSpace, count.toLong())
                            nextCheck = total + (16L shl 20)
                        }
                        output.write(buffer, 0, count); total += count
                        transfers.progress.value = TransferProgress(path, total, size)
                    }
                    output.fd.sync()
                    total
                } }
            }
            if (completeLength >= 0 && (tag == null || tag == etag) && bytes != completeLength)
            {
                // Retain the previous checkpoint, excluding bytes from a completed but malformed response.
                java.io.RandomAccessFile(target, "rw").use { file -> file.setLength(offset); file.fd.sync() }
                throw IOException("Download length differs from the DAV listing for $path")
            }
            if (resume) check(!journal.exists() || journal.delete()) { "Cannot retire download checkpoint" }
            val modified = it.header("Last-Modified")?.let { date -> runCatching {
                ZonedDateTime.parse(date, DateTimeFormatter.RFC_1123_DATE_TIME).toInstant().toEpochMilli()
            }.getOrNull() } ?: 0
            if (modified > 0) check(target.setLastModified(modified)) { "Cannot preserve download date" }
            return DavDownload(tag, modified)
        } } finally { transfers.calls.remove(call) }
    }

    fun upload(path: String, source: File, etag: String?): DavUpload {
        require(etag == null || (!etag.startsWith("W/") && etag.startsWith('"'))) { "Server must supply a strong ETag to replace a file" }
        val call = http.newCall(request(path).header(if (etag == null) "If-None-Match" else "If-Match", etag ?: "*")
            .header("Want-Repr-Digest", "sha-256=10").header("Accept-Encoding", "identity")
            .header("Last-Modified", HTTP_DATE.format(Instant.ofEpochMilli(source.lastModified())))
            .put(object : okhttp3.RequestBody() {
                override fun contentType(): okhttp3.MediaType? = null
                override fun contentLength() = source.length()
                override fun writeTo(sink: okio.BufferedSink) {
                    source.inputStream().use { input ->
                        val buffer = ByteArray(64 * 1024)
                        var sent = 0L
                        while (true) {
                            val count = input.read(buffer)
                            if (count < 0) break
                            sink.write(buffer, 0, count); sent += count
                            transfers.progress.value = TransferProgress(path, sent, source.length())
                        }
                    }
                }
            }).build())
        transfers.calls.add(call)
        try { call.execute().use {
            if (it.code !in listOf(200, 201, 204)) throw DavException(it.code, "Upload not confirmed")
            // Require matching Content-Location and identity encoding; a receipt's digest cannot verify stored bytes.
            val checksum = if (it.header("Content-Location")?.let(url(path)::resolve) == url(path) &&
                (it.header("Content-Encoding") == null || it.header("Content-Encoding").equals("identity", true)))
                Regex("^sha-256=:([A-Za-z0-9+/]{43}=):$").matchEntire(it.header("Repr-Digest").orEmpty().trim())
                    ?.groupValues?.get(1)?.let { digest -> java.util.Base64.getDecoder().decode(digest)
                        .joinToString("") { byte -> "%02x".format(byte) } } else null
            val modified = it.header("Last-Modified")?.let { date -> runCatching {
                ZonedDateTime.parse(date, DateTimeFormatter.RFC_1123_DATE_TIME).toInstant().toEpochMilli()
            }.getOrNull() } ?: 0
            return DavUpload(it.header("ETag"), modified, checksum)
        } } finally { transfers.calls.remove(call) }
    }

    fun mkdir(path: String) {
        val call = http.newCall(request(path, true).method("MKCOL", ByteArray(0).toRequestBody()).build())
        transfers.calls.add(call)
        try { call.execute().use {
            if (!it.isSuccessful) throw DavException(it.code, "Cannot create folder")
        } } finally { transfers.calls.remove(call) }
    }

    fun delete(path: String, etag: String) {
        require(!etag.startsWith("W/") && etag.startsWith('"')) { "Server must supply a strong ETag to delete a file" }
        val call = http.newCall(request(path).header("If-Match", etag).delete().build())
        transfers.calls.add(call)
        try { call.execute().use {
            if (it.code !in listOf(200, 204, 404)) throw DavException(it.code, "Cannot delete file")
        } } finally { transfers.calls.remove(call) }
    }

    fun move(path: String, destination: String, etag: String) {
        require(!etag.startsWith("W/") && etag.startsWith('"')) { "Server must supply a strong ETag to rename a file" }
        val target = url(destination)
        // Reverse proxies may reject their own public origin. A path-only destination stays on this server.
        for (address in listOf(target.toString(), target.encodedPath)) {
            val call = http.newCall(request(path).header("If-Match", etag).header("Destination", address)
                .header("Overwrite", "F").method("MOVE", null).build())
            transfers.calls.add(call)
            try { call.execute().use {
                if (it.code == 201 || it.code == 204) return
                if (it.code != 502 || address == target.encodedPath) throw DavException(it.code, "Cannot rename file")
            } } finally { transfers.calls.remove(call) }
        }
    }

    private fun listing(xml: Node, folder: String, report: Boolean): DavListing {
        if (xml.name != "multistatus") throw IOException("Invalid DAV folder response")
        var foundFolder = false
        val entries = mutableListOf<DavEntry>()
        val deleted = mutableSetOf<String>()
        xml.children.filter { it.name == "response" }.forEach { response ->
            val href = response.children.firstOrNull { it.name == "href" }?.text?.takeIf { it.isNotBlank() }
                ?: throw IOException("DAV response omitted its path")
            val path = relative(href) ?: return@forEach
            val status = response.children.firstOrNull { it.name == "status" }?.text?.trim()?.split(Regex("\\s+"))?.getOrNull(1)
            if (report && path == folder && status == "507" && response.contains("number-of-matches-within-limits"))
                return@forEach
            if (status != null && status != "200" && !(report && status == "404" && path != folder))
                throw IOException("Incomplete DAV listing: HTTP $status")
            if (path == folder) {
                if (!report && entry(response)?.directory != true) throw IOException("DAV folder is no longer a collection")
                foundFolder = true
            } else if (path.substringBeforeLast('/', "") == folder) {
                if (status == "404") deleted.add(path) else entry(response)?.let(entries::add)
            }
        }
        if (!report && !foundFolder) throw IOException("Incomplete DAV folder listing")
        return DavListing(entries, deleted, null, !report)
    }

    private fun entry(response: Node): DavEntry? {
        val path = relative(response.children.firstOrNull { it.name == "href" }?.text.orEmpty()) ?: return null
        val props = response.children.filter { it.name == "propstat" }.filter {
            it.children.firstOrNull { n -> n.name == "status" }?.text?.split(' ')?.getOrNull(1) == "200"
        }.flatMap { it.children.filter { n -> n.name == "prop" }.flatMap(Node::children) }
        if (props.none { it.name == "resourcetype" }) throw IOException("DAV response omitted resource type")
        val modified = props.firstOrNull { it.name == "getlastmodified" }?.text?.let {
            runCatching { ZonedDateTime.parse(it.trim(), DateTimeFormatter.RFC_1123_DATE_TIME).toInstant().toEpochMilli() }.getOrNull()
        } ?: 0
        return DavEntry(path, props.first { it.name == "resourcetype" }.contains("collection"),
            props.firstOrNull { it.name == "getetag" }?.text?.trim()?.takeIf(String::isNotEmpty),
            props.firstOrNull { it.name == "getcontentlength" }?.text?.trim()?.toLongOrNull() ?: -1, modified)
    }

    private fun relative(href: String): String? {
        val resolved = root.resolve(href.trim()) ?: return null
        if (resolved.scheme != root.scheme || resolved.host != root.host || resolved.port != root.port) return null
        if (resolved.encodedPath == root.encodedPath.trimEnd('/')) return ""
        if (!resolved.encodedPath.startsWith(root.encodedPath)) return null
        val parts = resolved.pathSegments.drop(root.pathSegments.size - 1).filter(String::isNotEmpty)
        if (parts.any { '/' in it || it == "." || it == ".." }) return null
        return parts.joinToString("/")
    }

    private data class Node(val name: String, var text: String = "", val children: MutableList<Node> = mutableListOf()) {
        fun contains(name: String): Boolean = this.name == name || children.any { it.contains(name) }
    }

    private fun parse(xml: String): Node {
        val parser = XmlPullParserFactory.newInstance().apply { isNamespaceAware = true }.newPullParser()
        parser.setInput(xml.reader())
        val root = Node("")
        val stack = mutableListOf(root)
        while (parser.eventType != XmlPullParser.END_DOCUMENT) {
            when (parser.eventType) {
                XmlPullParser.DOCDECL -> throw IOException("DAV XML document types are not supported")
                XmlPullParser.START_TAG -> {
                    val node = Node(if (parser.namespace == "DAV:") parser.name else "")
                    stack.last().children.add(node); stack.add(node)
                }
                XmlPullParser.TEXT, XmlPullParser.CDSECT -> stack.last().text += parser.text
                XmlPullParser.ENTITY_REF -> stack.last().text += parser.text ?: throw IOException("Unresolved XML entity")
                XmlPullParser.END_TAG -> stack.removeAt(stack.lastIndex)
            }
            parser.nextToken()
        }
        return root.children.firstOrNull() ?: Node("")
    }

    companion object {
        fun cancelTransfers(policy: TransferPolicy, requestOwner: Any? = null) {
            // Closing active sockets makes worker cancellation prompt; queued sources stay on disk.
            // Synchronous calls leave the dispatcher after headers, so retain body readers until their response closes.
            // A run owns its calls even when another worker or an opened file shares the transfer budget.
            (policy.calls + http.dispatcher.runningCalls().filter { it.request().tag(TransferPolicy::class.java) === policy })
                .filter { requestOwner == null || it.request().tag(Any::class.java) === requestOwner }
                .forEach { it.cancel() }
        }
        private val HTTP_DATE = DateTimeFormatter.ofPattern("EEE, dd MMM yyyy HH:mm:ss 'GMT'", Locale.US).withZone(ZoneOffset.UTC)
        private val http = OkHttpClient.Builder().followRedirects(false).followSslRedirects(false)
            .connectTimeout(15, TimeUnit.SECONDS).readTimeout(90, TimeUnit.SECONDS).callTimeout(5, TimeUnit.MINUTES).build()
        private val XML = okhttp3.MediaType.Companion.run { "application/xml; charset=utf-8".toMediaType() }
    }
}
