package org.weaveworld.axes

import android.content.ClipData
import android.content.Intent
import android.net.Uri
import android.os.Bundle
import android.os.Build
import android.provider.Settings
import android.provider.DocumentsContract
import android.provider.OpenableColumns
import android.text.format.Formatter
import androidx.activity.ComponentActivity
import androidx.activity.compose.BackHandler
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.compose.setContent
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.outlined.ArrowBack
import androidx.compose.material.icons.automirrored.outlined.InsertDriveFile
import androidx.compose.material.icons.automirrored.outlined.OpenInNew
import androidx.compose.material.icons.automirrored.outlined.Undo
import androidx.compose.material.icons.filled.CheckCircle
import androidx.compose.material.icons.outlined.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.core.content.FileProvider
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.compose.LifecycleEventEffect
import androidx.lifecycle.Lifecycle
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.flowOf
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.io.File
import java.text.DateFormat
import java.util.Date
import java.util.UUID

class MainActivity : ComponentActivity() {
    private val repository get() = (application as AxesApplication).repository
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContent {
            MaterialTheme(colorScheme = lightColorScheme(primary = Color(0xFF176B9C), secondary = Color(0xFF247856),
                primaryContainer = Color(0xFFD9EDF8), onPrimaryContainer = Color(0xFF124E73),
                secondaryContainer = Color(0xFFD8EDE5), background = Color(0xFFF5F8FB), surface = Color.White,
                surfaceContainer = Color(0xFFEBF1F6))) {
                AxesBrowser()
            }
        }
    }

    @OptIn(ExperimentalMaterial3Api::class)
    @Composable private fun AxesBrowser() {
        val connections by repository.dao.observeConnections().collectAsStateWithLifecycle(emptyList())
        val events by repository.dao.observeEvents().collectAsStateWithLifecycle(emptyList())
        val busy by repository.busy.collectAsStateWithLifecycle()
        val storageError by repository.storageError.collectAsStateWithLifecycle()
        var connectionId by rememberSaveable { mutableStateOf("") }
        var path by rememberSaveable { mutableStateOf("") }
        var tab by rememberSaveable { mutableIntStateOf(0) }
        var search by rememberSaveable { mutableStateOf("") }
        val documents by remember(connectionId, path, tab) {
            when (tab) {
                0 -> repository.dao.observeChildren(connectionId, if (path.isEmpty()) "" else "$path/")
                1 -> repository.dao.observeOffline(connectionId)
                else -> flowOf(emptyList<Document>())
            }
        }.collectAsStateWithLifecycle(emptyList())
        val operations by remember(connectionId) { repository.dao.observeOperations(connectionId) }
            .collectAsStateWithLifecycle(emptyList())
        var addConnection by remember { mutableStateOf(false) }
        var editConnection by remember { mutableStateOf<Connection?>(null) }
        var chooseConnection by remember { mutableStateOf(false) }
        var connectionMenu by remember { mutableStateOf(false) }
        var createFolder by remember { mutableStateOf(false) }
        var selected by remember { mutableStateOf<Document?>(null) }
        var rename by remember { mutableStateOf<Document?>(null) }
        var delete by remember { mutableStateOf<Document?>(null) }
        var discard by remember { mutableStateOf<Document?>(null) }
        var remove by remember { mutableStateOf<Connection?>(null) }
        var export by remember { mutableStateOf<Document?>(null) }
        var offlineFolder by remember { mutableStateOf(false) }
        var dateAccessDialog by remember { mutableStateOf(false) }
        var transferSettings by remember { mutableStateOf(false) }
        var deletionReview by remember { mutableStateOf<List<Operation>?>(null) }
        var sharedDateAccess by remember { mutableStateOf(CachedContent.hasSharedDateAccess(this@MainActivity)) }
        val scope = rememberCoroutineScope()
        val snackbar = remember { SnackbarHostState() }
        val notifications = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { }
        val startSync: (String?) -> Unit = { offlineId ->
            if (Build.VERSION.SDK_INT >= 33 && checkSelfPermission(android.Manifest.permission.POST_NOTIFICATIONS) !=
                android.content.pm.PackageManager.PERMISSION_GRANTED) notifications.launch(android.Manifest.permission.POST_NOTIFICATIONS)
            requestSync(this@MainActivity, manual = true, offlineConnectionId = offlineId)
        }
        val connection = connections.firstOrNull { it.id == connectionId }
        val run: (suspend () -> Unit) -> Unit = { action -> scope.launch {
            try { action() } catch (e: Exception) {
                if (e is kotlinx.coroutines.CancellationException) throw e
                snackbar.showSnackbar(e.message ?: "Operation failed")
            }
        } }
        LifecycleEventEffect(Lifecycle.Event.ON_RESUME) {
            sharedDateAccess = CachedContent.hasSharedDateAccess(this@MainActivity)
        }
        val dateAccessSettings = rememberLauncherForActivityResult(ActivityResultContracts.StartActivityForResult()) {
            sharedDateAccess = CachedContent.hasSharedDateAccess(this@MainActivity)
            if (sharedDateAccess) run { repository.sync() }
        }
        val legacyDateAccess = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
            sharedDateAccess = granted
            if (granted) run { repository.sync() }
        }
        LaunchedEffect(connections.map(Connection::id)) {
            if (connections.none { it.id == connectionId }) { connectionId = connections.firstOrNull()?.id.orEmpty(); path = "" }
        }
        LaunchedEffect(connectionId, path) {
            if (connectionId.isNotEmpty()) run { repository.refresh(connectionId, path) }
        }
        BackHandler(path.isNotEmpty() && tab == 0) { path = path.substringBeforeLast('/', "") }
        val upload = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri ->
            if (uri != null && connection != null) run {
                val destinationConnection = connection.id
                val destinationPath = path
                withContext(Dispatchers.IO) {
                    var modified = 0L
                    val name = contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME,
                        DocumentsContract.Document.COLUMN_LAST_MODIFIED), null, null, null)?.use {
                        if (!it.moveToFirst()) null else {
                            val column = it.getColumnIndex(DocumentsContract.Document.COLUMN_LAST_MODIFIED)
                            if (column >= 0 && !it.isNull(column)) modified = it.getLong(column)
                            it.getString(0)
                        }
                    } ?: "Uploaded file"
                    val temporary = File.createTempFile("import", ".upload", cacheDir)
                    try {
                        contentResolver.openInputStream(uri)!!.use { input -> temporary.outputStream().use(input::copyTo) }
                        if (modified > 0) check(temporary.setLastModified(modified)) { "Cannot preserve imported file date" }
                        repository.importFile(destinationConnection, destinationPath, name, temporary)
                    } finally { temporary.delete() }
                }
            }
        }
        val exportFile = rememberLauncherForActivityResult(ActivityResultContracts.CreateDocument("application/octet-stream")) { uri ->
            val document = export
            if (uri != null && document != null) run {
                val file = repository.cachedFile(document.id)
                withContext(Dispatchers.IO) {
                    contentResolver.openOutputStream(uri, "wt")!!.use { output -> file.inputStream().use { it.copyTo(output) } }
                }
                snackbar.showSnackbar("Exported ${document.name}")
            }
            export = null
        }
        val chooseOfflineFolder = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { uri ->
            if (uri != null) run {
                repository.configureOfflineFolder(uri)
                snackbar.showSnackbar("Offline files moved to the shared folder")
            }
        }
        val open: (Document, Boolean) -> Unit = { document, edit -> run {
            val cached = repository.cachedFile(document.id)
            val uri = if (!edit && cached.uri.scheme == "content") cached.uri
                else DocumentsContract.buildDocumentUri("$packageName.documents", document.id)
            startActivity(Intent(if (edit) Intent.ACTION_EDIT else Intent.ACTION_VIEW).setDataAndType(uri, mimeType(document))
                .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or (if (edit) Intent.FLAG_GRANT_WRITE_URI_PERMISSION else 0))
                .apply { clipData = ClipData.newRawUri(document.name, uri); putExtra(Intent.EXTRA_TITLE, document.name) })
        } }

        Scaffold(snackbarHost = { SnackbarHost(snackbar) }, bottomBar = {
            NavigationBar {
                listOf("Files" to Icons.Outlined.Folder, "Offline" to Icons.Outlined.OfflinePin, "Activity" to Icons.Outlined.History)
                    .forEachIndexed { index, item -> NavigationBarItem(selected = tab == index, onClick = { tab = index; search = "" },
                        icon = { Icon(item.second, item.first) }, label = { Text(item.first) }) }
            }
        }, floatingActionButton = {
            if (tab == 0 && connection != null) FloatingActionButton(onClick = { upload.launch(arrayOf("*/*")) }) {
                Icon(Icons.Outlined.UploadFile, "Upload file")
            }
        }) { padding ->
            Column(Modifier.fillMaxSize().padding(padding)) {
                Row(Modifier.fillMaxWidth().padding(20.dp, 12.dp), verticalAlignment = Alignment.CenterVertically) {
                    Image(painterResource(R.drawable.axes_earth), "Axes Earth", Modifier.size(58.dp))
                    Column(Modifier.weight(1f).padding(start = 12.dp)) {
                        Text("Axes", style = MaterialTheme.typography.headlineMedium, fontWeight = FontWeight.SemiBold)
                        Text("Remote folders, within reach.", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    }
                    IconButton(onClick = { addConnection = true }) { Icon(Icons.Outlined.AddLink, "Add connection") }
                }
                if (connections.isNotEmpty()) {
                    Row(Modifier.fillMaxWidth().padding(horizontal = 16.dp), verticalAlignment = Alignment.CenterVertically) {
                        Box(Modifier.weight(1f)) {
                            OutlinedButton(onClick = { chooseConnection = true }, modifier = Modifier.fillMaxWidth()) {
                                Icon(Icons.Outlined.Dns, null, Modifier.size(18.dp)); Spacer(Modifier.width(8.dp))
                                Text(connection?.name ?: "Choose connection", Modifier.weight(1f), maxLines = 1, overflow = TextOverflow.Ellipsis)
                                Icon(Icons.Outlined.ExpandMore, null)
                            }
                            DropdownMenu(expanded = chooseConnection, onDismissRequest = { chooseConnection = false }) {
                                connections.forEach { item -> DropdownMenuItem(text = { Text(item.name) }, onClick = {
                                    connectionId = item.id; path = ""; chooseConnection = false
                                }) }
                            }
                        }
                        IconButton(onClick = { startSync(null) }, enabled = busy == null) { Icon(Icons.Outlined.Sync, "Sync now") }
                        Box {
                            IconButton(onClick = { connectionMenu = true }) { Icon(Icons.Outlined.MoreVert, "Connection settings") }
                            DropdownMenu(expanded = connectionMenu, onDismissRequest = { connectionMenu = false }) {
                                DropdownMenuItem(text = { Text("Shared offline folder") }, onClick = { connectionMenu = false; offlineFolder = true })
                                DropdownMenuItem(text = { Text("Transfer settings") }, enabled = busy == null,
                                    onClick = { connectionMenu = false; transferSettings = true })
                                DropdownMenuItem(text = { Text("Edit connection") }, onClick = { connectionMenu = false; editConnection = connection })
                                DropdownMenuItem(text = { Text(if (connection?.paused == true) "Resume sync" else "Pause sync") }, onClick = {
                                    connectionMenu = false; connection?.let { run { repository.pause(it.id) } }
                                })
                                DropdownMenuItem(text = { Text("Remove connection") }, onClick = { connectionMenu = false; remove = connection })
                            }
                        }
                    }
                    val pending = operations.count { it.connectionId == connectionId }
                    operations.mapNotNull(Operation::automaticRetryAt).minOrNull()?.let { at ->
                        Text("Next retry: ${DateFormat.getTimeInstance(DateFormat.SHORT).format(Date(at))}",
                            Modifier.padding(horizontal = 20.dp), style = MaterialTheme.typography.bodySmall)
                    }
                    if (operations.any { it.reviewRequired && !it.deletionApproved })
                        TextButton(onClick = { deletionReview = operations.filter { it.reviewRequired && !it.deletionApproved } }) {
                            Text("Review planned deletions")
                        }
                    storageError?.let {
                        Text(it, Modifier.padding(horizontal = 16.dp), color = MaterialTheme.colorScheme.error,
                            style = MaterialTheme.typography.bodySmall)
                        TextButton(onClick = { transferSettings = true }) { Text("Transfer settings") }
                    }
                    Text(when {
                        connection?.paused == true -> "Synchronization paused"
                        busy != null -> busy!!
                        connection?.error != null -> connection.error!!
                        pending > 0 -> "$pending pending transfer${if (pending == 1) "" else "s"}"
                        connection?.lastSync == 0L -> "Ready to synchronize"
                        else -> "Up to date · ${DateFormat.getTimeInstance(DateFormat.SHORT).format(Date(connection?.lastSync ?: 0))}"
                    }, Modifier.padding(horizontal = 20.dp, vertical = 6.dp), style = MaterialTheme.typography.bodySmall,
                        color = if (connection?.error != null) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurfaceVariant,
                        maxLines = 2, overflow = TextOverflow.Ellipsis)
                    if (busy != null) LinearProgressIndicator(Modifier.fillMaxWidth())
                }
                if (tab == 2) {
                    Text("Recent activity", Modifier.padding(20.dp, 12.dp), style = MaterialTheme.typography.titleLarge)
                    LazyColumn(Modifier.weight(1f)) {
                        if (events.isEmpty()) item { Text("Transfers and synchronization errors will appear here.", Modifier.padding(20.dp)) }
                        items(events, key = Event::id) { event ->
                            ListItem(headlineContent = { Text(event.message) }, supportingContent = {
                                Text(DateFormat.getDateTimeInstance(DateFormat.SHORT, DateFormat.SHORT).format(Date(event.time)))
                            }, leadingContent = { Icon(if (event.error) Icons.Outlined.ErrorOutline else Icons.Outlined.CheckCircle, null,
                                tint = if (event.error) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.secondary) })
                            HorizontalDivider()
                        }
                    }
                } else if (connections.isEmpty()) {
                    Column(Modifier.fillMaxWidth().padding(28.dp), horizontalAlignment = Alignment.CenterHorizontally) {
                        Spacer(Modifier.height(32.dp))
                        Text("Your folders. Any DAV server.", style = MaterialTheme.typography.titleLarge)
                        Spacer(Modifier.height(12.dp))
                        Text("Connect a WebDAV folder, browse its files and keep what you need offline.", style = MaterialTheme.typography.bodyLarge)
                        Spacer(Modifier.height(24.dp))
                        Button(onClick = { addConnection = true }) { Text("Add a connection") }
                    }
                } else {
                    Row(Modifier.fillMaxWidth().padding(start = 12.dp, end = 8.dp), verticalAlignment = Alignment.CenterVertically) {
                        IconButton(onClick = { path = path.substringBeforeLast('/', "") }, enabled = path.isNotEmpty() && tab == 0) {
                            Icon(Icons.AutoMirrored.Outlined.ArrowBack, "Parent folder")
                        }
                        Text(if (tab == 1) "Available offline" else path.ifEmpty { "All files" }, Modifier.weight(1f),
                            style = MaterialTheme.typography.titleMedium, maxLines = 1, overflow = TextOverflow.Ellipsis)
                        if (tab == 0) {
                            IconButton(onClick = { createFolder = true }) { Icon(Icons.Outlined.CreateNewFolder, "New folder") }
                            IconButton(onClick = { run { repository.refresh(connectionId, path) } }) { Icon(Icons.Outlined.Refresh, "Refresh folder") }
                        }
                    }
                    if (tab == 1) FilledTonalButton(onClick = {
                        if (repository.offline.root == null) offlineFolder = true
                        else {
                            startSync(connectionId)
                        }
                    }, enabled = busy == null && connection?.paused == false,
                        modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 4.dp)) {
                        Icon(Icons.Outlined.CloudUpload, null, Modifier.size(18.dp))
                        Spacer(Modifier.width(8.dp))
                        Text("Sync offline changes")
                    }
                    if (tab == 1 && repository.offline.root != null && !sharedDateAccess)
                        TextButton(onClick = { dateAccessDialog = true }, modifier = Modifier.fillMaxWidth()) {
                            Text("Preserve shared-file dates")
                        }
                    OutlinedTextField(search, { search = it }, Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 4.dp),
                        placeholder = { Text("Filter files") }, leadingIcon = { Icon(Icons.Outlined.Search, null) }, singleLine = true,
                        shape = RoundedCornerShape(14.dp))
                    // A newly selected query can briefly retain the previous Flow's value before Room emits.
                    val visible = documents.filter { it.connectionId == connectionId &&
                        (if (tab == 0) it.parent == path && (it.remote || it.cached || it.dirty || it.directory)
                        else !it.directory && (it.cached || it.dirty)) &&
                        it.name.contains(search, ignoreCase = true) }.sortedWith(compareBy<Document> { !it.directory }.thenBy { it.name.lowercase() })
                    LazyColumn(Modifier.weight(1f), contentPadding = PaddingValues(bottom = 90.dp, top = 8.dp)) {
                        if (visible.isEmpty()) item {
                            Text(if (tab == 1) "Files you cache or keep offline will appear here." else "No files here yet.",
                                Modifier.padding(24.dp), color = MaterialTheme.colorScheme.onSurfaceVariant)
                        }
                        items(visible, key = Document::id) { document ->
                            Row(Modifier.fillMaxWidth().background(MaterialTheme.colorScheme.surface).clickable {
                                if (document.directory) { path = document.path; tab = 0 } else open(document, false)
                            }.heightIn(min = 56.dp).padding(start = 16.dp, end = 4.dp, top = 4.dp, bottom = 4.dp),
                                verticalAlignment = Alignment.CenterVertically) {
                                Icon(if (document.directory) Icons.Outlined.Folder else Icons.AutoMirrored.Outlined.InsertDriveFile,
                                    if (document.directory) "Folder" else "File", Modifier.size(22.dp),
                                    tint = MaterialTheme.colorScheme.primary)
                                Column(Modifier.weight(1f).padding(start = 12.dp), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                                    Text(document.name, style = MaterialTheme.typography.bodyMedium,
                                        maxLines = 2, overflow = TextOverflow.Ellipsis)
                                    val (icon, label, tint) = when {
                                        document.error != null -> Triple(Icons.Outlined.ErrorOutline, "Error", MaterialTheme.colorScheme.error)
                                        document.dirty -> Triple(Icons.Outlined.Sync, "Waiting to upload", MaterialTheme.colorScheme.primary)
                                        document.pinned && (document.directory || document.cached && !document.stale) -> Triple(Icons.Filled.CheckCircle, "Kept offline", MaterialTheme.colorScheme.secondary)
                                        document.pinned -> Triple(Icons.Outlined.Sync, "Waiting for offline copy", MaterialTheme.colorScheme.primary)
                                        document.cached -> Triple(Icons.Outlined.CheckCircle, "Cached", MaterialTheme.colorScheme.secondary)
                                        else -> Triple(Icons.Outlined.CloudQueue, "Online", MaterialTheme.colorScheme.primary)
                                    }
                                    Row(verticalAlignment = Alignment.CenterVertically,
                                        horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                                        Icon(icon, label, Modifier.size(16.dp), tint = tint)
                                        if (!document.directory && document.size >= 0) Text(Formatter.formatShortFileSize(this@MainActivity, document.size),
                                            style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                                        if (document.error != null || document.dirty) Text(document.error ?: "Waiting to upload",
                                            Modifier.weight(1f), maxLines = 2, overflow = TextOverflow.Ellipsis,
                                            style = MaterialTheme.typography.bodySmall,
                                            color = if (document.error != null) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurfaceVariant)
                                    }
                                }
                                IconButton(onClick = { selected = document }) { Icon(Icons.Outlined.MoreVert, "File actions") }
                            }
                            HorizontalDivider(Modifier.padding(start = 50.dp), color = MaterialTheme.colorScheme.surfaceContainer)
                        }
                    }
                }
            }
        }
        if (addConnection) ConnectionDialog(onDismiss = { addConnection = false }, onSave = { name, url, user, password ->
            connectionId = repository.addConnection(name, url, user, password); path = ""; addConnection = false
        })
        editConnection?.let { item -> ConnectionDialog(item, { editConnection = null }) { name, _, user, password ->
            repository.updateConnection(item.id, name, user, password); editConnection = null
        } }
        if (createFolder) NameDialog("New folder", "", { createFolder = false }) { name ->
            createFolder = false; run { repository.createFolder(connectionId, path, name) }
        }
        rename?.let { document -> NameDialog("Rename file", document.name, { rename = null }) { name ->
            rename = null; run { repository.rename(document.id, name) }
        } }
        delete?.let { document -> AlertDialog(onDismissRequest = { delete = null }, title = { Text("Delete ${document.name}?") },
            text = { Text("This queues deletion on the server. Other synchronized devices will also lose this file.") },
            confirmButton = { TextButton(onClick = { delete = null; run { repository.delete(document.id) } }) { Text("Delete") } },
            dismissButton = { TextButton(onClick = { delete = null }) { Text("Cancel") } }) }
        discard?.let { document -> AlertDialog(onDismissRequest = { discard = null }, title = { Text("Discard pending changes?") },
            text = { Text("Unsent edits to ${document.name} will be lost. Pending renames or deletions will be cancelled. Server files remain unchanged.") },
            confirmButton = { TextButton(onClick = { discard = null; run { repository.discardPending(document.id) } }) { Text("Discard") } },
            dismissButton = { TextButton(onClick = { discard = null }) { Text("Cancel") } }) }
        remove?.let { item -> AlertDialog(onDismissRequest = { remove = null }, title = { Text("Remove ${item.name}?") },
            text = { Text("Cached and offline files on this device will be removed. Server files remain. Export any retained local copies first.") },
            confirmButton = { TextButton(onClick = { remove = null; run { repository.removeConnection(item.id) } }) { Text("Remove") } },
            dismissButton = { TextButton(onClick = { remove = null }) { Text("Cancel") } }) }
        selected?.let { document -> ModalBottomSheet(onDismissRequest = { selected = null },
            sheetState = rememberModalBottomSheetState(skipPartiallyExpanded = true)) {
            Column(Modifier.fillMaxWidth().verticalScroll(rememberScrollState())) {
            Text(document.name, Modifier.padding(24.dp, 8.dp), style = MaterialTheme.typography.titleLarge)
            if (operations.any { it.documentId == document.id }) ListItem(
                modifier = Modifier.clickable { selected = null; discard = document },
                headlineContent = { Text("Discard pending changes") }, leadingContent = { Icon(Icons.AutoMirrored.Outlined.Undo, null) })
            if (!document.directory) {
                ListItem(modifier = Modifier.clickable { selected = null; open(document, false) }, headlineContent = { Text("Open") }, leadingContent = { Icon(Icons.AutoMirrored.Outlined.OpenInNew, null) })
                ListItem(modifier = Modifier.clickable { selected = null; open(document, true) }, headlineContent = { Text("Edit in another app") }, leadingContent = { Icon(Icons.Outlined.Edit, null) })
            } else if (document.pinned) {
                ListItem(modifier = Modifier.clickable { selected = null; run {
                    require(withContext(Dispatchers.IO) {
                        repository.dao.subtree(document.connectionId, document.path).all {
                            if (it.directory) !it.remote || repository.dao.collection(it.connectionId, it.path) != null
                            else it.cached
                        }
                    }) { "This folder is still downloading. Wait until its files are available offline." }
                    val shared = withContext(Dispatchers.IO) { repository.offline.root?.let {
                        repository.offline.folder(repository.dao.connection(document.connectionId)!!, document.path)
                    } }
                    val tree = repository.offline.root ?: DocumentsContract.buildTreeDocumentUri("$packageName.documents", document.id)
                    val uri = shared ?: DocumentsContract.buildDocumentUri("$packageName.documents", document.id)
                    startActivity(Intent(Intent.ACTION_VIEW).setDataAndType(uri, DocumentsContract.Document.MIME_TYPE_DIR)
                        .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_PREFIX_URI_PERMISSION)
                        .apply { clipData = ClipData.newRawUri(document.name, tree) })
                } }, headlineContent = { Text("Open in Files") }, leadingContent = { Icon(Icons.AutoMirrored.Outlined.OpenInNew, null) })
            }
            ListItem(modifier = Modifier.clickable { selected = null; run { repository.pin(document.id, !document.pinned) } },
                headlineContent = { Text(if (document.pinned) "Stop keeping offline" else "Keep available offline") }, leadingContent = { Icon(Icons.Outlined.OfflinePin, null) })
            ListItem(modifier = Modifier.clickable { selected = null; run { repository.free(document.id) } }, headlineContent = { Text("Free local space") }, leadingContent = { Icon(Icons.Outlined.CloudQueue, null) })
            if (!document.directory) {
                ListItem(modifier = Modifier.clickable { selected = null; export = document; exportFile.launch(document.name) }, headlineContent = { Text("Export a copy") }, leadingContent = { Icon(Icons.Outlined.SaveAlt, null) })
                ListItem(modifier = Modifier.clickable { selected = null; run {
                    val file = repository.cachedFile(document.id)
                    val copy = withContext(Dispatchers.IO) { file.copyTo(File(File(cacheDir, "exports/${UUID.randomUUID()}").apply { mkdirs() }, document.name.replace('\\', '_'))) }
                    val uri = FileProvider.getUriForFile(this@MainActivity, "$packageName.files", copy)
                    startActivity(Intent.createChooser(Intent(Intent.ACTION_SEND).setType(mimeType(document)).putExtra(Intent.EXTRA_STREAM, uri)
                        .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION).apply { clipData = ClipData.newRawUri(document.name, uri) }, "Share file"))
                } }, headlineContent = { Text("Share") }, leadingContent = { Icon(Icons.Outlined.Share, null) })
                ListItem(modifier = Modifier.clickable { selected = null; rename = document }, headlineContent = { Text("Rename") }, leadingContent = { Icon(Icons.Outlined.DriveFileRenameOutline, null) })
                ListItem(modifier = Modifier.clickable { selected = null; delete = document }, headlineContent = { Text("Delete") }, leadingContent = { Icon(Icons.Outlined.DeleteOutline, null) })
            }
            Spacer(Modifier.height(24.dp))
            }
        } }
        deletionReview?.let { review -> AlertDialog(onDismissRequest = { deletionReview = null },
            title = { Text("Review planned deletions") }, text = {
                Text("Delete ${review.size} server files?\n\n" + review.take(12).joinToString("\n") { it.path } +
                    if (review.size > 12) "\n… and ${review.size - 12} more" else "")
            }, confirmButton = { TextButton(onClick = { run {
                repository.approveDeletions(review); deletionReview = null
            } }) { Text("Delete reviewed files") } }, dismissButton = {
                TextButton(onClick = { deletionReview = null }) { Text("Keep waiting") }
            }) }
        if (transferSettings) TransferSettingsDialog(repository.transfers, repository.verifyUploads(connectionId),
            repository.unmeteredOnly, repository.chargingOnly,
            onDismiss = { transferSettings = false }) { maximum, reserve, snapshots, verify, unmetered, charging -> run {
                repository.configureTransfers(maximum, reserve, snapshots)
                repository.setUploadVerification(connectionId, verify)
                repository.configureNetwork(unmetered, charging)
                transferSettings = false
            } }
        if (dateAccessDialog) AlertDialog(onDismissRequest = { dateAccessDialog = false },
            title = { Text("Preserve shared-file dates") }, text = {
                Text("Android's All files access allows Axes to preserve and repair shared-file dates. " +
                    "It grants access to shared storage beyond your offline folder. " +
                    "Folder access alone still allows synchronization and keeps dates in Axes metadata.")
            }, confirmButton = { TextButton(onClick = {
                dateAccessDialog = false
                if (Build.VERSION.SDK_INT >= 30) dateAccessSettings.launch(Intent(Settings.ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION,
                    Uri.parse("package:$packageName")))
                else legacyDateAccess.launch(android.Manifest.permission.WRITE_EXTERNAL_STORAGE)
            }) { Text("Allow file access") } }, dismissButton = {
                TextButton(onClick = { dateAccessDialog = false }) { Text("Not now") }
            })
        if (offlineFolder) AlertDialog(onDismissRequest = { offlineFolder = false }, title = { Text("Shared offline folder") },
            text = { Column { Text(if (repository.offline.root == null)
                "Create or select Axes in Internal storage. Kept-offline files will move there, grouped by connection, and stay synchronized. In VLC, browse Internal storage → Axes and add a folder to favourites, or files to a playlist."
                else "Offline folder: ${DocumentsContract.getTreeDocumentId(repository.offline.root!!)}. Files are grouped by connection. Browse this folder in VLC to add favourites and playlists. If access was revoked, select this same folder again.")
                if (repository.offline.root != null) TextButton(onClick = { run {
                    startActivity(Intent(Intent.ACTION_VIEW).setDataAndType(DocumentsContract.buildDocumentUriUsingTree(
                        repository.offline.root!!, DocumentsContract.getTreeDocumentId(repository.offline.root!!)), DocumentsContract.Document.MIME_TYPE_DIR)
                        .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_PREFIX_URI_PERMISSION))
                } }) { Text("Open folder") }
            } },
            confirmButton = { TextButton(onClick = {
                offlineFolder = false
                chooseOfflineFolder.launch(repository.offline.root ?: DocumentsContract.buildDocumentUri(
                    "com.android.externalstorage.documents", "primary:Axes"))
            }) { Text(if (repository.offline.root == null) "Choose folder" else "Restore access") } },
            dismissButton = { TextButton(onClick = { offlineFolder = false }) { Text("Close") } })
    }
}

@Composable private fun ConnectionDialog(initial: Connection? = null, onDismiss: () -> Unit, onSave: suspend (String, String, String, String) -> Unit) {
    var name by remember { mutableStateOf(initial?.name.orEmpty()) }
    var url by remember { mutableStateOf(initial?.url ?: "https://") }
    var user by remember { mutableStateOf(initial?.username.orEmpty()) }
    var password by remember { mutableStateOf("") }
    var connecting by remember { mutableStateOf(false) }
    var error by remember { mutableStateOf<String?>(null) }
    val scope = rememberCoroutineScope()
    AlertDialog(onDismissRequest = { if (!connecting) onDismiss() }, title = { Text(if (initial == null) "Add WebDAV connection" else "Edit connection") }, text = {
        Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(10.dp)) {
            OutlinedTextField(name, { name = it }, label = { Text("Name") }, singleLine = true)
            OutlinedTextField(url, { url = it }, label = { Text("Folder URL") }, placeholder = { Text("https://dav.example.com/files/") }, singleLine = true, readOnly = initial != null)
            OutlinedTextField(user, { user = it }, label = { Text("Username (optional)") }, singleLine = true, readOnly = initial != null)
            OutlinedTextField(password, { password = it }, label = { Text("Password (optional)") }, singleLine = true,
                visualTransformation = PasswordVisualTransformation())
            Text("Use HTTPS for authenticated connections. Passwords are protected by Android Keystore.", style = MaterialTheme.typography.bodySmall)
            if (initial != null) Text("Enter the password again to update this connection. Add a separate connection for another account.", style = MaterialTheme.typography.bodySmall)
            if (connecting) LinearProgressIndicator(Modifier.fillMaxWidth())
            error?.let { Text(it, color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodySmall) }
        }
    }, confirmButton = { TextButton(onClick = {
        connecting = true; error = null
        scope.launch {
            try { onSave(name, url, user, password) } catch (e: Exception) {
                if (e is kotlinx.coroutines.CancellationException) throw e
                error = e.message ?: "Cannot connect"
            } finally { connecting = false }
        }
    }, enabled = url.isNotBlank() && !connecting) { Text(if (connecting) "Connecting…" else "Connect") } },
        dismissButton = { TextButton(onClick = onDismiss, enabled = !connecting) { Text("Cancel") } })
}

@Composable private fun TransferSettingsDialog(policy: TransferPolicy, initialVerification: Boolean,
    initialUnmetered: Boolean, initialCharging: Boolean,
    onDismiss: () -> Unit, onSave: (Int, Long, Long, Boolean, Boolean, Boolean) -> Unit) {
    var maximum by remember { mutableStateOf(policy.maximumTransfers.toString()) }
    var reserve by remember { mutableStateOf((policy.minimumFreeBytes / 1048576).toString()) }
    var snapshots by remember { mutableStateOf((policy.maximumSnapshotBytes / 1048576).toString()) }
    var verify by remember { mutableStateOf(initialVerification) }
    var unmetered by remember { mutableStateOf(initialUnmetered) }
    var charging by remember { mutableStateOf(initialCharging) }
    AlertDialog(onDismissRequest = onDismiss, title = { Text("Transfer settings") }, text = {
        Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(10.dp)) {
            Text("Transfer and space limits apply to all connections.")
            OutlinedTextField(maximum, { maximum = it }, label = { Text("Simultaneous transfers (1–16)") }, singleLine = true)
            OutlinedTextField(reserve, { reserve = it }, label = { Text("Keep free space (MiB)") }, singleLine = true)
            OutlinedTextField(snapshots, { snapshots = it }, label = { Text("Temporary upload copies limit (MiB)") }, singleLine = true)
            Row(verticalAlignment = Alignment.CenterVertically) {
                Checkbox(verify, { verify = it })
                Text("Verify this connection's uploaded contents using a server checksum or download")
            }
            Row(verticalAlignment = Alignment.CenterVertically) {
                Checkbox(unmetered, { unmetered = it }); Text("Background sync on unmetered networks only")
            }
            Row(verticalAlignment = Alignment.CenterVertically) {
                Checkbox(charging, { charging = it }); Text("Background sync while charging only")
            }
            Text("Sync now runs immediately when connected.")
        }
    }, confirmButton = { TextButton(onClick = {
        onSave(maximum.toInt(), Math.multiplyExact(reserve.toLong(), 1048576),
            Math.multiplyExact(snapshots.toLong(), 1048576), verify, unmetered, charging)
    }, enabled = maximum.toIntOrNull() in 1..16 && (reserve.toLongOrNull() ?: -1) in 0..(Long.MAX_VALUE / 1048576) &&
        (snapshots.toLongOrNull() ?: -1) in 0..(Long.MAX_VALUE / 1048576)) { Text("Save") } },
        dismissButton = { TextButton(onClick = onDismiss) { Text("Cancel") } })
}

@Composable private fun NameDialog(title: String, initial: String, onDismiss: () -> Unit, onSave: (String) -> Unit) {
    var value by remember { mutableStateOf(initial) }
    AlertDialog(onDismissRequest = onDismiss, title = { Text(title) }, text = {
        OutlinedTextField(value, { value = it }, label = { Text("Name") }, singleLine = true)
    }, confirmButton = { TextButton(onClick = { onSave(value) }, enabled = value.isNotBlank()) { Text("Save") } },
        dismissButton = { TextButton(onClick = onDismiss) { Text("Cancel") } })
}
