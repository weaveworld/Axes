package org.weaveworld.axes

import okhttp3.Credentials
import okhttp3.HttpUrl
import okhttp3.HttpUrl.Companion.toHttpUrl
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.asRequestBody
import okhttp3.RequestBody.Companion.toRequestBody
import org.xmlpull.v1.XmlPullParser
import org.xmlpull.v1.XmlPullParserFactory
import java.io.File
import java.io.IOException
import java.time.ZonedDateTime
import java.time.format.DateTimeFormatter
import java.util.concurrent.TimeUnit

data class DavEntry(val path: String, val directory: Boolean, val etag: String?, val size: Long, val modified: Long)
data class DavListing(val entries: List<DavEntry>, val deleted: Set<String>, val token: String?, val full: Boolean)
class DavException(val status: Int, message: String) : IOException("HTTP $status: $message")

/** A connection is confined to its configured DAV root; credentials never follow redirects. */
class DavClient(url: String, private val username: String, private val password: String) {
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

    private fun request(path: String, directory: Boolean = false): Request.Builder = Request.Builder().url(url(path, directory)).apply {
        if (username.isNotEmpty() || password.isNotEmpty()) header("Authorization", Credentials.basic(username, password))
    }

    fun list(path: String, previousToken: String?): DavListing {
        var token = previousToken
        if (token == null) {
            val discovery = request(path, true).header("Depth", "0").method("PROPFIND", """
                <d:propfind xmlns:d="DAV:"><d:prop><d:supported-report-set/></d:prop></d:propfind>
            """.trimIndent().toRequestBody(XML)).build()
            http.newCall(discovery).execute().use { response ->
                if (!response.isSuccessful) throw DavException(response.code, "Cannot read folder")
                if (!parse(response.body!!.string()).contains("sync-collection")) return propfind(path)
            }
        }
        val entries = linkedMapOf<String, DavEntry>()
        val deleted = linkedSetOf<String>()
        val seen = hashSetOf<String>()
        var full = previousToken == null
        while (true) {
            val escaped = token.orEmpty().replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;")
            val report = """<d:sync-collection xmlns:d="DAV:"><d:sync-token>$escaped</d:sync-token>
                <d:sync-level>1</d:sync-level><d:prop><d:resourcetype/><d:getetag/><d:getcontentlength/>
                <d:getlastmodified/></d:prop></d:sync-collection>""".trimIndent()
            http.newCall(request(path, true).method("REPORT", report.toRequestBody(XML)).build()).execute().use { response ->
                val xml = parse(response.body?.string().orEmpty())
                if (response.code in listOf(405, 501)) return propfind(path)
                if (response.code == 403 && token != null && xml.contains("valid-sync-token")) {
                    token = null; full = true; entries.clear(); deleted.clear(); seen.clear()
                } else {
                    if (response.code != 207) throw DavException(response.code, "DAV synchronization failed")
                    val page = listing(xml, path)
                    page.entries.forEach { entries[it.path] = it; deleted.remove(it.path) }
                    page.deleted.forEach { entries.remove(it); deleted.add(it) }
                    val next = xml.children.firstOrNull { it.name == "sync-token" }?.text?.trim()
                        ?: throw IOException("DAV sync response omitted its token")
                    val more = xml.children.any { it.name == "response" && it.contains("number-of-matches-within-limits") }
                    if (!more) return DavListing(entries.values.toList(), deleted, next, full)
                    if (!seen.add(next) || next == token) throw IOException("DAV sync pagination did not advance")
                    token = next
                }
            }
        }
    }

    private fun propfind(path: String): DavListing {
        val body = """<d:propfind xmlns:d="DAV:"><d:prop><d:resourcetype/><d:getetag/>
            <d:getcontentlength/><d:getlastmodified/></d:prop></d:propfind>""".trimIndent()
        http.newCall(request(path, true).header("Depth", "1").method("PROPFIND", body.toRequestBody(XML)).build()).execute().use {
            if (it.code != 207) throw DavException(it.code, "Cannot list folder")
            val xml = parse(it.body!!.string())
            if (xml.children.filter { n -> n.name == "response" }.any { n ->
                n.children.firstOrNull { child -> child.name == "status" }?.text?.split(' ')?.getOrNull(1)?.let { status -> status != "200" && status != "404" } == true
            }) throw IOException("Server returned an incomplete folder listing")
            return listing(xml, path).copy(full = true)
        }
    }

    fun stat(path: String, directory: Boolean = false): DavEntry? {
        val body = """<d:propfind xmlns:d="DAV:"><d:prop><d:resourcetype/><d:getetag/>
            <d:getcontentlength/><d:getlastmodified/></d:prop></d:propfind>""".trimIndent()
        http.newCall(request(path, directory).header("Depth", "0").method("PROPFIND", body.toRequestBody(XML)).build()).execute().use {
            if (it.code == 404) return null
            if (it.code != 207) throw DavException(it.code, "Cannot read file properties")
            return parse(it.body!!.string()).children.filter { n -> n.name == "response" }.mapNotNull { n -> entry(n) }
                .firstOrNull { n -> n.path == path }
        }
    }

    fun download(path: String, target: File): String? {
        http.newCall(request(path).get().build()).execute().use {
            if (!it.isSuccessful) throw DavException(it.code, "Download failed")
            it.body!!.byteStream().use { input -> target.outputStream().use(input::copyTo) }
            return it.header("ETag")
        }
    }

    fun upload(path: String, source: File, etag: String?): String? {
        require(etag == null || (!etag.startsWith("W/") && etag.startsWith('"'))) { "Server must supply a strong ETag to replace a file" }
        http.newCall(request(path).header(if (etag == null) "If-None-Match" else "If-Match", etag ?: "*")
            .put(source.asRequestBody()).build()).execute().use {
            if (!it.isSuccessful) throw DavException(it.code, "Upload failed")
            return it.header("ETag")
        }
    }

    fun mkdir(path: String) {
        http.newCall(request(path, true).method("MKCOL", ByteArray(0).toRequestBody()).build()).execute().use {
            if (!it.isSuccessful) throw DavException(it.code, "Cannot create folder")
        }
    }

    fun delete(path: String, etag: String) {
        require(!etag.startsWith("W/") && etag.startsWith('"')) { "Server must supply a strong ETag to delete a file" }
        http.newCall(request(path).header("If-Match", etag).delete().build()).execute().use {
            if (!it.isSuccessful && it.code != 404) throw DavException(it.code, "Cannot delete file")
        }
    }

    fun move(path: String, destination: String, etag: String) {
        require(!etag.startsWith("W/") && etag.startsWith('"')) { "Server must supply a strong ETag to rename a file" }
        http.newCall(request(path).header("If-Match", etag).header("Destination", url(destination).toString())
            .header("Overwrite", "F").method("MOVE", null).build()).execute().use {
                if (!it.isSuccessful) throw DavException(it.code, "Cannot rename file")
            }
    }

    private fun listing(xml: Node, folder: String): DavListing {
        val entries = mutableListOf<DavEntry>()
        val deleted = mutableSetOf<String>()
        xml.children.filter { it.name == "response" }.forEach { response ->
            val path = relative(response.children.firstOrNull { it.name == "href" }?.text.orEmpty()) ?: return@forEach
            if (path == folder || path.substringBeforeLast('/', "") != folder) return@forEach
            val status = response.children.firstOrNull { it.name == "status" }?.text.orEmpty()
            if (status.split(' ').getOrNull(1) == "404") deleted.add(path)
            else entry(response)?.let(entries::add)
        }
        return DavListing(entries, deleted, null, false)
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
            props.firstOrNull { it.name == "getcontentlength" }?.text?.trim()?.toLongOrNull() ?: 0, modified)
    }

    private fun relative(href: String): String? {
        val resolved = root.resolve(href.trim()) ?: return null
        if (resolved.scheme != root.scheme || resolved.host != root.host || resolved.port != root.port) return null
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
        private val http = OkHttpClient.Builder().followRedirects(false).followSslRedirects(false)
            .connectTimeout(15, TimeUnit.SECONDS).readTimeout(90, TimeUnit.SECONDS).callTimeout(5, TimeUnit.MINUTES).build()
        private val XML = okhttp3.MediaType.Companion.run { "application/xml; charset=utf-8".toMediaType() }
    }
}
