# Axes

A C#/.NET Windows application for synchronizing local folders with generic WebDAV servers.
The desktop application provides files on demand through the Windows Cloud Files API.
The command-line application synchronizes fully downloaded ordinary files.
No rclone, WinFsp or Visual Studio installation is required.

## Included

1. Multiple independent WebDAV connections, each with a separate local folder and its own synchronization state.
2. Recursive, two-way file and folder synchronization using PROPFIND, GET, PUT, MKCOL, MOVE and DELETE.
3. SQLite baselines and a persistent pending queue. Upload snapshots are created only when a transfer starts.
4. Conditional writes/deletes to detect remote changes, requiring the server to enforce preconditions atomically.
5. Conflict copies, recovery files, restart reconciliation and individual retries for temporary file failures.
6. File/folder exclusions, a single-pass command, continuous polling and a read-only status command.
7. WPF settings and status window, independent server sessions, pause/resume, activity/errors and a notification-area icon.
8. Password storage in Windows Credential Manager, separate from the settings file and synchronization database.
9. Native Explorer placeholders, download on opening, folder/file pinning and freeing cached local space.
10. RFC 6578 DAV Sync with persistent collection tokens and cached remote metadata; ordinary WebDAV fallback.

## Build and test

Install the .NET 10 SDK. `global.json` selects the installed 10.0.404 SDK and permits newer patches in that feature band.
The initial Windows distribution target is `win-x64`; it is included in dependency locking for every project.
The desktop targets Windows 10 build 19041 APIs. Use an NTFS local folder and a
[Windows release supported by .NET 10](https://learn.microsoft.com/en-us/dotnet/core/install/windows).
The SDK alone can build the application; Visual Studio is optional.

```powershell
dotnet restore Axes.slnx --locked-mode
dotnet build Axes.slnx -c Release --no-restore
dotnet test Axes.slnx -c Release --no-build
```

Tests run against an isolated loopback WebDAV server using real HTTP requests and temporary local folders.

Large deletion batches (100 items, or all tracked items when at least 20 are affected) wait for **Review deletions**.
Approval records the specific paths and versions and survives restart; unrelated uploads continue. Pending upload
records and payloads are preserved by additive database changes. Automatic transfer retries retain their deadlines
across restart; permission failures wait for a changed revision or **Sync now**. Interrupted full-file downloads retain
their partial bytes and strong ETag and resume with validated HTTP ranges, falling back to a complete download when
the server ignores ranges. These temporary files remain subject to the free-space reserve.

Background Windows scans reuse hashes only while size, full-resolution local time and NTFS identity match a verified
observation. Startup, manual checks and watcher-overflow recovery read contents again; observations expire after one day.
File renames with unchanged bytes and dates use conditional DAV MOVE where available, with a durable rename journal.
Unsupported servers retain the copy-before-delete flow. Transfer selection interleaves small and large files within
the existing shared concurrency limit.
They cover two-way synchronization, offline/restart recovery, lost upload responses, partial downloads,
concurrent edits, conditional-write races, exclusions, deletion ordering, path safety and the console host.
They do not require access to your WebDAV accounts.

## Desktop application

```powershell
dotnet run --project src/Axes.Desktop -c Release
```

1. Add a server, enter the direct WebDAV folder URL and choose its local NTFS folder. Each server needs its own
   non-overlapping folder. Leave the username empty for anonymous access; password authentication requires HTTPS.
2. Save the settings. Remote names appear in Explorer without downloading file contents. Opening a file downloads
   its current version. Cached files remain available offline; online-only files require the server and running client.
3. Use Explorer's **Always keep on this device** to pin files or folders, or **Free up space** to remove cached bytes
   while keeping the names. The desktop window also offers these actions for individual files.
   Unsynchronized local changes cannot be evicted.
4. The desktop watches local changes and batches them after about one quiet second. It checks the changed paths,
   their parents and any changed subtrees. Periodic checks catch missed events and remote edits.
   **Sync now** requests a full pass. **Pause** suspends automatic checks after the current pass. Opening an online-only
   file can still download it while paused. Closing the window keeps the application in the notification area;
   use **Exit** in the window or tray menu to stop it.
   A left click on the tray icon shows or hides the window. Right click opens its menu.
   The tray badge indicates checking, syncing, pause or an error. Hover for totals across servers.
   The window shows the number of pending paths and the active transfer's filename and byte count. The progress bar shows
   a percentage when the size is known. Rounded upload speed is sampled once per second in KB/s or MB/s and
   totals concurrent uploads for the selected server. **Verify uploaded contents** checks a stored-resource SHA-256
   checksum returned by the server, or downloads the uploaded bytes to compare them. It is enabled for new and existing connections.
   Verification hashes the response stream without saving another complete local copy.
   Disabling it avoids this extra download when the server returns a strong ETag; conditional writes remain enabled.
   A failed content check retains the pending bytes and waits for **Sync now** before another attempt.
   During discovery, the status shows the local file count/path and the server-check phase. New files are queued
   without hashing the entire backlog first; their contents are read when a transfer worker reaches them.
5. Settings live in `%LOCALAPPDATA%\Axes\settings.json`. Passwords live in Windows Credential Manager under
   `Axes/<credential-id>`; JSON stores only the reference. An empty password field keeps the saved password
   only for the same scheme, host, port and username.
   Replacement credentials are staged separately and the running connection changes only after settings are saved.
   A failed save keeps the previous configuration, connection and password. Anonymous access removes the old password
   after saving succeeds.
   The optional `--settings <filename>` argument selects a separate desktop configuration file.
6. Select a saved server and choose **Remove connection…** to stop its session, remove its Explorer entry,
   delete its saved password and remove it from settings. Downloaded files and remote files are kept.
   Online-only items disappear locally; reconnect the remote folder and local folder to list and open them again.
   Previous synchronization state and staged transfers are retained under `.axes-sync/recovery/removed-connection-*`;
   reconnecting starts with a fresh merge so placeholder removal cannot propagate as remote deletion.

Cloud Files registrations persist across application exits so existing placeholders reconnect on the next launch.
The application must be running to download an online-only file. Keep the published application folder in a stable
location when running an unpacked build. The installer provides a stable location and optional startup at sign-in.

## Configure and run the command-line application

1. Copy `syncsettings.example.json` to `syncsettings.local.json` and edit the connection URLs and local folders.
   Remove the second example connection if you only need one.
2. Use a separate, non-overlapping local folder for each connection. Relative paths resolve beside the settings file.
   The remote folder must already exist. Use its direct WebDAV URL; HTTP redirects are not followed.
3. Set the password environment variables in the PowerShell session that starts the application. For example:

   ```powershell
   $credential = Get-Credential -UserName 'your-user'
   $env:AXES_DAV_WORK_PASSWORD = $credential.GetNetworkCredential().Password
   ```

   Repeat for another connection using its configured variable name. Connection passwords are not stored in JSON or SQLite.
   Set `username` to `null` and omit the variable for anonymous access. Basic authentication requires HTTPS,
   except on loopback addresses used for local development.
4. Run one synchronization pass:

   ```powershell
   dotnet run --project src/Axes.Cli -- sync syncsettings.local.json
   ```

5. Or poll continuously, using the configured interval in seconds:

   ```powershell
   dotnet run --project src/Axes.Cli -- watch syncsettings.local.json
   ```

   Each connection runs independently. Press Ctrl+C to stop; pending work remains on disk.
6. Inspect queued operations, retry counts and the last errors, including while `watch` is running:

   ```powershell
   dotnet run --project src/Axes.Cli -- status syncsettings.local.json
   ```

   `status` does not contact the server or require password variables. `sync` returns exit code 1 if any connection
   or file fails, and 0 on success. A conflict that preserves both versions is considered successfully handled.

## Synchronization rules

1. The first pass merges existing local and remote files and folders, including empty folders. Matching content
   is adopted without an upload. On upgrade, folders are first recorded when present on both sides.
2. After a successful baseline exists, a change on one side propagates to the other. Deletions propagate too.
   Only a tracked item can cause deletion. After a lost first PUT response, a remote file is retained even if its
   bytes match a deleted local draft. For an existing file, Axes compares the remote bytes with the upload snapshot
   and the synchronized baseline before conditionally deleting a matching version. A different remote edit is kept.
   If a later local edit or undo supersedes an unconfirmed PUT, Axes verifies the server bytes before retrying.
   Upload snapshots are checked against their saved hash before transmission. A changed ETag with unchanged
   content does not conflict with a local edit when the baseline hash is known.
   Downloads validate expected lengths and resumed byte ranges. A listing must succeed before its paths are reconciled.
   Upload snapshots retain the source file's modified date across retries and restarts. PUT sends it as a UTC
   `Last-Modified` header with second precision; preserving it remotely requires a server that accepts this upload hint.
   Downloads retain the date returned with their bytes. The local date is saved alongside the content baseline.
   Changing that date, even to an earlier value with identical contents, queues a normal conditional upload.
   Server-side date changes still apply locally when there is no local edit. Dates are compared at HTTP second precision.
   Existing cached listings seed date history during upgrades when their ETag matches the synchronized version;
   queued uploads and their source dates survive the migration. Dates previously lost on the server cannot be reconstructed.
   New or edited children restore missing parents. Folder creation runs parent first and removal runs child first.
   A Depth:0 PROPFIND discovers capabilities without enumerating folder members. Servers advertising
   `sync-collection` use an initial REPORT snapshot and then incremental reports per folder.
   Tokens and the corresponding remote tree are saved atomically in SQLite, so restart recovery can replay changes
   even after the server reports no further updates. Expired tokens trigger a fresh collection snapshot.
   Paginated reports are accumulated before reconciliation; unsupported servers use recursive PROPFIND.
   Up to four sibling collections are checked concurrently. Targeted checks never advance the saved tokens.
   Changing exclusions rebuilds the filtered remote snapshot. The desktop polls independently of local events.
   For idle desktop connections with more than 64 subfolders and strong file ETags, each background poll checks
   the root and a rotating batch of subfolders. Every subfolder is checked within four successful idle polls.
   Detected changes trigger a full walk before reconciliation. Startup and **Sync now** always check the whole tree.
   Metadata caches from earlier builds are refreshed once; file baselines and queued transfers are retained.
3. When both sides edit a file differently, the remote version occupies the original path. The current local version
   is copied beside it as `name.conflict.ext` and is uploaded on the next pass. Existing conflict copies are kept,
   using `name.conflict.2.ext`, `name.conflict.3.ext`, etc. Further conflicts reuse this short naming pattern.
4. An edit wins against a concurrent deletion: a local edit recreates a remotely deleted file, and a remote edit
   restores a locally deleted file. A changed ETag between listing and mutation causes a retry instead of an overwrite.
5. Remote changes that replace or remove ordinary local content retain the previous bytes in
   `.axes-sync/recovery/<unique-id>/<original-relative-path>`. This also preserves data if the process stops between
   filesystem changes and a database commit. Recovery files are not cleaned automatically. Clean, unpinned cloud
   files can instead discard their old cache when updated; dirty files retain the normal conflict/recovery protection.
6. New/updated transfers run before deletions. A failed transfer defers deletions for that connection until a later pass,
   protecting the old copy when a rename's new copy cannot yet be transferred. Verified file renames use conditional
   MOVE, including a path-only Destination retry for reverse proxies; other renames retain copy-before-delete.
7. `excludedPaths` contains relative file paths or folder prefixes, with case-insensitive matching and `/` separators.
   Excluding a folder leaves existing copies and baselines intact; it does not delete either side.
   Pending operations under an excluded path are retained but are not executed while excluded.
8. Each local root reserves `.axes-sync` for its database, lock, transfer snapshots and recovery files.
   It is never synchronized. Axes rejects junctions and symbolic links in these storage locations.
   Startup moves unreferenced upload snapshots to `recovery/unreferenced-uploads` and removes abandoned download
   temporaries. Version-bound `.part` download checkpoints survive restart, including Explorer hydration.
   Superseded upload revisions are deleted only when their bytes are proven redundant; uncertain
   revisions move to recovery. Do not edit this folder while Axes runs. A folder lock prevents two writers
   using the same root; the database also rejects reassignment to a different remote URL or account.
9. Up to three file transfers run concurrently, sharing a limit across connections and Explorer downloads.
   Database changes are serialized. New upload snapshots have a 16 GiB limit per volume and transfers keep a
   1 GiB free-space reserve. Copies use at most 1 GiB per file and each worker's share of the staging budget.
   Larger files, exhausted staging budgets and insufficient space for an extra copy use a read lock on the
   original file instead. Writes and deletion of that file wait until the transfer finishes; its bytes are streamed
   without a second complete local copy. The staging limit does not limit file size. Existing queued snapshots
   remain usable above the limit, so an upgrade can drain a large backlog without discarding it.
   Uploads can run longer than ten minutes while making progress; five minutes without progress stops an upload.
   Disk-full errors pause the desktop session; free space and select **Sync now** to resume.
   The desktop's `settings.json` and CLI settings accept `maximumTransfers`, `minimumFreeBytes` and
   `maximumSnapshotBytes`; restart the desktop after changing these global settings. `verifyUploads` is per connection.
   FreeFileSync files ending in `.ffs_db`, `.ffs_lock` or `.ffs_tmp`, including temporary folder trees, are ignored.
   Existing remote copies and pending operations for ignored paths are retained.

## Current boundaries

1. The CLI's `watch` command polls both sides. The desktop also uses Windows filesystem notifications.
   Ordinary or dirty files are hashed. Unchanged Cloud Files placeholders use Windows' in-sync state without
   downloading their contents. Interrupted uploads restart from the beginning; downloads resume with a strong ETag
   and validated HTTP byte ranges, including Explorer hydration.
2. Strong ETags are required to overwrite or delete remote files safely. Servers without them can be read and
   accept new files, but unsafe updates/deletions remain pending with an error. Weak/missing ETags require full reads
   to detect remote content changes. Servers must enforce HTTP preconditions atomically with the write or deletion;
   client-side checks cannot prevent lost updates if a server permits simultaneous writers past the same precondition.
3. WebDAV DELETE is recursive. Axes requests an exclusive, infinite-depth write lock on the remote folder,
   checks for children including exclusions with an unfiltered Depth:1 PROPFIND, then sends DELETE with the lock
   token. Servers must enforce the lock and the If header. If locking is unavailable, Axes leaves the folder
   on the server and reports the error. Directory metadata, ACLs, case-only renames and
   alternative authentication methods are outside this stage.
4. Symbolic links and junctions inside the sync folder are skipped, including their children. Existing remote copies,
   baselines and pending operations for those paths are retained. Cloud Files placeholders synchronize normally,
   including paths longer than 260 characters. Windows-incompatible remote names, case-colliding remote paths and
   file/directory type conflicts stop the affected pass instead of guessing how to map them.
5. Transfer snapshots and recovery copies need local disk space. The staging limit bounds new upload copies;
   it does not limit downloaded/pinned files or recovery copies. There is no automatic recovery cleanup.
   The desktop queues locked files and uses increasing, persistent retry delays capped below five minutes.
   Permission failures wait for a changed revision or **Sync now**. An unreadable file does not stop unrelated transfers or deletions.
   Windows rename notifications link both paths for retries. Axes also records NTFS file IDs to recognize a
   renamed file after restart, even if its length has changed. If identity is unavailable during a lock, Axes
   conservatively defers deletion. Failed transfers retry on subsequent polls.
   Interrupted uploads restart from the beginning. Hydration stages
   a whole remote file before transferring its bytes to Windows; downloads are not streamed directly from the server.
6. A remote change between polling and opening can fail that open. The desktop requests a metadata refresh when
   synchronization is active. If paused, use **Sync now** or **Resume**, then retry opening after synchronization
   completes. This prevents returning bytes from a different remote version.

## Development configuration

Copy the repository-root `.env.example` to `.env` and set your development server URL, dedicated test folder,
local folder, stable connection ID and polling interval. The parser accepts literal `KEY=VALUE` lines, optional
single/double quotes around values, and full-line `#` comments. Relative local paths resolve from the repository root.
The example contains placeholders only; `.env` and `.env.*` are gitignored, except `.env.example`.

From the repository root:

```powershell
./dev.ps1 desktop
./dev.ps1 webdav
./dev.ps1 windows
```

`desktop` generates its separate settings JSON at `AXES_DEV_SETTINGS_FILE` and launches the app with `--settings`.
Edit `.env` for persistent changes to this development connection; launching it again regenerates that JSON.
Exit Axes before rerunning the desktop command after changing `.env`.
The normal desktop settings in `%LOCALAPPDATA%/Axes/settings.json` and Windows Credential Manager remain the
stores for regular user connections. Development settings do not replace them.

## Real server and Windows checks

These are opt-in executable checks, separate from the loopback test suite. They create unique remote test folders
and deliberately edit/delete files only inside those folders. They leave the folders and JSON reports for inspection.
The native Windows checks use anonymous access; run them against a development endpoint that permits it.
The WebDAV checks also accept `AXES_TEST_DAV_USERNAME` and `AXES_TEST_DAV_PASSWORD` environment variables
for HTTPS endpoints. Pass `--preserve-dates` after their URL to check a server that accepts `Last-Modified` on PUT.
Reports and logs include the configured server URL and local paths. Keep generated artifacts private or redact them
before sharing; the `windows/artifacts` directory is gitignored.

```powershell
# Run from the repository root; the server and dedicated folder come from .env.
./dev.ps1 webdav
./dev.ps1 windows
```

1. WebDAV checks cover uploads/downloads, incremental reports and token persistence across restart when supported,
   edits on both sides, stale conditional writes, conflicts, deletions,
   offline restart, lost upload responses, nested Unicode names and exact binary content.
   Optional date checks cover upload/download preservation and an earlier date-only upload across an offline restart.
   Reports are written to `windows/artifacts/webdav-checks/*.json`.
2. Windows checks use the real Cloud Files driver and Windows Credential Manager. They verify metadata-only
   placeholders, repeated polling without hydration, file/folder policies, ordinary file opening, dirty-file protection,
   open-file sharing and retries, conflicts, renames, remote updates, deletion, reconnecting persisted placeholders,
   cancellation of stalled downloads, automatic local file and folder changes, pause/manual-sync behavior,
   swapped placeholders and edits/deletions during uploads.
   Cleanup removes test registrations and credentials on normal completion and attempts it on failure.
   Reports are written to `windows/artifacts/windows-checks/*.json`.

## Projects

1. `src/Axes.Sync`: WebDAV transport, SQLite state and reconciliation engine with an optional cloud-files backend.
2. `src/Axes.Cli`: configuration, authentication, cancellation, polling and queue inspection.
3. `src/Axes.Windows`: native Cloud Files provider, Windows credentials and background server sessions.
4. `src/Axes.Desktop`: WPF settings/status window and notification-area host.
5. `tests/Axes.Sync.Tests`: HTTP integration tests and a test-only WebDAV server.
6. `tools/Axes.WebDavChecks` and `tools/Axes.WindowsChecks`: opt-in live integration checks.

## Build the Windows installer

Install Inno Setup 6.3 or newer alongside the .NET SDK, then run from the repository root:

```powershell
./windows/installer/build.ps1
```

The script restores locked dependencies, publishes a self-contained x64 application and compiles
`windows/artifacts/installer/Axes-Setup-1.4.20261231-x64.exe` plus its `.sha256` checksum. Generated output is gitignored.
Pass `-Iscc <path-to-ISCC.exe>` if the compiler is outside its usual installation directories.
`windows/Directory.Build.props` owns the version shared by application assemblies and setup.

Setup installs for the current user under `%LOCALAPPDATA%/Programs/Axes`, adds a Start menu shortcut and offers
startup at sign-in. It needs no administrator privileges or separate .NET installation. Upgrades request a graceful
shutdown before replacing the application. Setup aborts if the application cannot exit safely.

Uninstall stops Axes and removes its normal configuration's Explorer registrations. Downloaded files, unsynchronized
local files, settings, saved credentials and recovery data are retained. Online-only names disappear locally.
The previous synchronization baselines and transfer queue are archived under `.axes-sync/recovery/removed-connection-*`
so reinstalling starts with a fresh merge. Use **Remove connection** before uninstalling to delete saved credentials.
For a custom `--settings` configuration, run `Axes.exe --uninstall --settings <filename>` before uninstalling.
The `--shutdown` command exits the running instance; `--background` starts it in the tray without opening the window.

The Release workflow can be run manually to produce downloadable build artifacts. Pushing a version tag matching
the shared version (for example `@1.4.20261231`) builds/tests both ports and attaches the Windows installer, signed
Android APK and their checksums to a GitHub Release after both builds pass. Configure the Android signing secrets
as described in `android/README.md`. The Windows installer is unsigned; Windows code signing requires a separately
configured signing identity. To add missing assets to an existing release, run Release with `release_tag` set to
its tag. Existing assets are kept.
`Directory.Build.props` holds the release version. Windows binary version fields have smaller numeric components,
so `AssemblyVersion` is `1.4.0.0` and `FileVersion` splits the date as `1.4.2026.1231`.
The installer builder is [Inno Setup](https://jrsoftware.org/).

Upgrades reuse the stable `AppId=Axes`, previous installation directory and startup preference. Setup stops Axes
with `--shutdown`, replaces the program files and offers to launch the updated app. It does not run uninstall
cleanup. Connections in `%LOCALAPPDATA%/Axes/settings.json`, Credential Manager entries, local files, Explorer
registrations and `.axes-sync` queues stay in place. Future settings/database changes must migrate retained data
instead of resetting it. Additive synchronization-state migrations retain the existing pending queue and payloads.

`./windows/installer/test-upgrade.ps1` builds the older `@1.2.20261209` installer and CLI, creates a failed upload
with that older engine, and upgrades to the current installer. It checks retained settings, credentials, startup
choice and queued bytes, then uses the installed update to complete the upload. Exit Axes first. When an Axes
installation already exists, the check upgrades that installation and preserves its normal settings. Otherwise it
creates and removes a test installation. `-PreviousRef` selects another older revision and `-Installer` reuses a
previously built current installer. The Windows workflow runs this check after its installer lifecycle check.
If the upgrade fails after replacing an existing installation, the helper reapplies the current installer before
returning the failure. A profile containing portable Cloud Files connections without an installer registration
must be tested in an isolated Windows profile, because uninstall cleanup would detach those real connections.
`./windows/installer/test-recovery.ps1 -PreviousInstaller <old-setup> -Installer <current-setup> -PreviousCli <old-cli.dll>`
checks that portable settings are protected and that an injected installer failure restores an existing installation.
Run it with Axes closed and a current registered installation. It reuses the artifacts produced by the upgrade check.
`./windows/installer/test-recovery-timeout.ps1` independently checks successful, failed and stalled recovery using
harmless installer fixtures. It verifies process-tree termination and temporary credential cleanup on every path.

`./windows/installer/test.ps1` checks per-user installation, startup selection, updating a running instance,
aborting removal when cleanup cannot run, and uninstalling without changing retained files/settings. Run it in a
Windows profile without an existing Axes installation, configured connections, shortcut or startup entry.
It uses an isolated folder under `windows/artifacts/installer-checks` and removes its test installation afterward.

## Publish an unpacked Windows x64 build

```powershell
dotnet publish src/Axes.Desktop -c Release -r win-x64 --self-contained true -o artifacts/app
dotnet publish src/Axes.Cli -c Release -r win-x64 --self-contained true -o artifacts/win-x64
```

The output includes the runtime. Copy your settings separately and launch:

```powershell
.\artifacts\app\Axes.exe
.\artifacts\win-x64\Axes.Cli.exe watch .\syncsettings.local.json
```

Copy the whole published folder, including its DLLs. The runtime is included; the destination computer needs no SDK.
Publishing does not register anything in Explorer. Saving/enabling a desktop connection registers its local folder.
