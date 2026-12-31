# Axes for Android

Native Kotlin and Jetpack Compose application. Android 8 (API 26) or newer. This is the first development
version; it uses the Axes name and Earth artwork from the Windows app, with an independent Android sync engine.

1. Connect multiple generic WebDAV folders. HTTPS is required when supplying credentials; anonymous HTTP
   is supported for local servers. Redirects are rejected so authentication cannot follow a redirect.
2. Browse folders inside Axes, upload files, create folders, open or edit files using other Android apps,
   rename or delete files, share them, or export an independent copy through Android's document picker.
3. Keep files or folders offline, or free local space. Pinned files, unsent edits and retained copies of
   remotely deleted files are excluded from the automatic 512 MiB cache budget.
4. Browse Axes connections in other apps through Android's Storage Access Framework (`DocumentsProvider`).
   Read descriptors resolve one file on the first size query or read. Writable descriptors queue edits on successful close.
   The provider reports the size of unsent edits even when the server still has an older version.
   In Android's system file picker, open the navigation menu and select the Axes connection by its configured name.
   Offline folders retain their original hierarchy there. **Open** gives a viewer read-only access to the cached file
   without creating another copy. Downloads completed by **Keep available offline** remain accessible without a network.
   A folder kept offline has an **Open in Files** action that opens a file manager at that folder. Wait for all
   its folders and files to finish downloading before using it.
   In **Connection settings → Shared offline folder → Choose folder**, create/select **Internal storage/Axes**.
   The one-time Android folder grant persists across restarts. Existing kept-offline files move there without
   re-downloading, including unsent edits; new offline downloads go there too. Original filenames and folders are
   preserved beneath a stable connection folder, such as `Axes/My server (a1b2c3d4)/Movies/video.mp4`.
   Open VLC's **Browse → Internal memory → Axes**, favourite a folder, or add files to a playlist there.
   Those saved locations survive Axes/VLC restarts, device reboots and remote content updates. Opening an individual
   file through Android's document handoff may still show VLC's `fd://` handle; browse the shared folder to save locations.
   Use **Offline → Sync offline changes** after copying files or folders into a connection's shared folder.
   It imports additions, queues edits and runs normal two-way synchronization. Empty and nested folders are included.
   The scan stays within the selected connection; resume a paused connection first. Uploads and conflicts use the
   durable transfer queue, including a background follow-up pass for newly created conflict copies.
   Missing local files never request server deletion; pinned files download again.
   **Offline → Preserve shared-file dates** offers optional additional Android file access. With it, downloaded
   files retain their server dates. Later local date changes are synchronized even when the file's contents match.
   Without it, folder access still permits synchronization and Axes retains remote dates in its metadata;
   Android may assign the current date to physical shared files. The extra access can be revoked in Android Settings.
5. Sync changes using RFC 6578 `sync-collection`, with token expiry recovery, pagination and a `PROPFIND`
   fallback, including servers that return HTML for unsupported REPORT requests. Incomplete listings fail
   before Room commits the collection's metadata snapshot and token together.
6. Retry durable transfers with WorkManager. Periodic work has a 15-minute minimum and Android decides
   when it runs; use **Sync now** for immediate foreground synchronization.
   Pause takes effect before the next sync step; an already-started transfer or folder request finishes.
   Current cached files remain readable while a network transfer is running.
7. Upload snapshots retain source modified dates across retries and restarts. PUT sends `Last-Modified` in UTC
   with second precision; the server must support this upload hint to retain it. Downloads use the date returned
   with their bytes. Private caches, shared offline files and editor copies track their observed local dates.
   A date-only edit, including an earlier date, uses the normal conditional upload and restart recovery path.
   Dates are compared at second precision. Providers that cannot set dates retain their actual observed date
   as the local baseline, avoiding repeated uploads. Unsent edits keep their own dates.
   Dates already lost on the server cannot be reconstructed.

Passwords are encrypted with an Android Keystore key. Credentials, database and private files are excluded
from backup and device transfer. No development server address or password is included in the APK.

## Build and install

Install an Android SDK containing platform 36, build-tools 36.0.0 and platform-tools. Android Studio is optional.
Set `ANDROID_HOME` to its location, or create a gitignored `local.properties` containing `sdk.dir=...`.
On Windows, use forward slashes and escape the drive colon, for example `sdk.dir=C\:/Android/Sdk`.

The Gradle 9.6.0 wrapper was verified against its published checksum; the distribution checksum is pinned. AGP 9.5.3 provides built-in
Kotlin 2.2.10; the Compose compiler uses the same version. Gradle can run with Java 25; generated bytecode targets Java 17.
This checkout uses GraalVM Community 25 via `JAVA_HOME`. All build tools are free.

```powershell
cd android
./build.ps1
# With an emulator running or a USB-debugging device connected:
./build.ps1 -DeviceTests
adb install -r artifacts/Axes-android-debug.apk
```

On Linux/macOS, use `sh ./gradlew :app:testDebugUnitTest :app:lintDebug :app:assembleDebug`.
The APK is at `app/build/outputs/apk/debug/app-debug.apk`. PowerShell also copies it to
`artifacts/Axes-android-debug.apk` and writes its SHA-256 checksum. Generated files and signing keys are ignored.
The debug APK is signed with the SDK's development key. No Play Store publication is configured.

## Signed releases and updates

Keep `org.weaveworld.axes` and the signing identity unchanged across releases. Increase `versionCode` for each
release. Android replaces the installed APK while retaining Room data, encrypted credentials, offline files,
editor journals and pending uploads. Install with `adb install -r`; uninstalling removes private application data.

On Windows, run `./create-signing-key.ps1` once with `JAVA_HOME` pointing at the Java 25 JDK. It creates a persistent
key under `%LOCALAPPDATA%/Axes/Signing` and a gitignored `signing.properties`. Back up both securely. The script
refuses to overwrite an existing key. You can instead copy `signing.properties.example` and supply an existing key.
The password is saved and protected before key generation. Failed creation removes the new key before removing
its password record, so a failed cleanup leaves the credentials available. `./test-signing-key.ps1` checks write
failures, partial key generation, failures after generation and successful retries using isolated test keys.
Build with `./build.ps1 -Release` to produce `artifacts/Axes-android.apk` and its SHA-256 checksum. Release builds
require a configured key and never fall back to debug signing. Do not commit the key or its passwords.

For GitHub Actions, configure `AXES_ANDROID_KEYSTORE_BASE64` with the base64-encoded keystore and the secrets
`AXES_ANDROID_STORE_PASSWORD`, `AXES_ANDROID_KEY_ALIAS` and `AXES_ANDROID_KEY_PASSWORD`. Pushing an `@*` version tag
runs the **Release** workflow, which builds both ports and publishes the signed APK and Windows installer with
their checksums after both builds pass. The APK asset is named `Axes-Android-<version>.apk`.
To add missing assets to an existing release, manually run **Release** with **release_tag** set to that tag.
Existing assets are kept. The keystore is decoded into a temporary file and removed after building.
Local builds can also use `AXES_ANDROID_KEYSTORE`, `AXES_ANDROID_STORE_PASSWORD`, `AXES_ANDROID_KEY_ALIAS` and
`AXES_ANDROID_KEY_PASSWORD` environment variables instead of `signing.properties`.

The **Android** workflow builds the development APK for branches and pull requests. Both workflows use
`android-actions/setup-android@v4`, which supports the GitHub runner's Node.js 24 runtime.

An existing debug APK has a different signing identity and cannot directly update to a newly generated release key.
Keep using the original key when preserving an existing installation. The upgrade test re-signs only its old test
artifact to exercise a consistent release identity on a disposable emulator.

Run `./test-upgrade.ps1 -PreviousApk <older-apk> -Serial emulator-5580` on a disposable emulator without Axes data.
The test seeds the older app, replaces it with the signed release, checks settings, credentials, offline files,
the sync token and queued bytes, and then resumes the pending upload. It never uninstalls between the two versions.
Room schema version 4 adds durable retry deadlines and deletion review with an additive migration. Existing accounts, cache records,
pending sources and snapshots are retained. Future schema changes also require this upgrade test.
When a repository API changed between versions, pass `-PreviousTestsApk <tests-built-from-the-old-tag>` so the seed
phase uses its matching instrumentation; the verification phase always uses the current tests.
Do not enable destructive migration or delete the existing database during startup.

## Tests

JVM tests exercise DAV requests, exact-case/Unicode paths, conditional writes, redirects, token recovery,
pagination and fallback. Android tests exercise Room persistence, Keystore, caching, deletion safety,
conflicts and interrupted editor recovery.
They also check HTTP connection reuse, literal case-sensitive folder names, cached reads and Pause during
blocked transfers, and newer edits queued between sync steps.
After selecting a shared folder on a disposable device, run `RepositoryTest#sharedOfflineMigrationAndSynchronization`
with instrumentation argument `sharedOfflineTree=content://com.android.externalstorage.documents/tree/primary%3AAxes`.
It checks migration without network requests, pending uploads, remote updates at the same URI, shared edits, interrupted
writes and safe cache removal. `SharedOfflineTest` accepts `sharedOfflinePhase=seed`, `update`, then `offline` across
separate instrumentation runs. After `seed`, select the folder in Axes and save the generated connection folder as a
VLC favourite and `Sound.wav` in a playlist. `update` changes the server bytes and resumes the pending upload. Reboot
the device, run `offline`, then reopen the VLC favourite and playlist and check playback with the fixture server stopped.
`OfflineChangesTest` uses the same folder-grant argument to check nested/empty folder imports, Unicode names,
two-way updates, connection scope, missing cache safety, server conflicts, interrupted imports and the Offline-tab button.

For live checks, put an **anonymous test server's** folder URL in `AXES_DEV_FOLDER_URL` in the root `.env`,
start an emulator/device that can reach it, and run `./build.ps1 -Live`. The test creates a uniquely named
`axes-android-test-...` child folder and deletes only that folder afterward. It also checks the real Android
document provider. Its address is passed as a runtime instrumentation argument, never compiled into an APK.
When invoking `LiveDavTest` directly, `davUsername` and `davPassword` instrumentation arguments enable HTTPS
authentication. Set `preserveDates=true` to check a server that accepts `Last-Modified` on PUT, download dates
and safe repair of an identical cached copy. Keep credentials out of build output and test reports.

## Storage and conflict behavior

1. Room stores connections, collection tokens, remote metadata and explicit transfer operations. DAV names
   are case-sensitive; private cache files use opaque IDs. Shared files use their original names, and a short
   connection ID separates accounts with the same display name. Changing a connection name keeps its folder stable.
2. `files/content` holds transient cached bytes and complete staging copies. After shared storage is configured,
   pinned bytes move to the chosen folder; the private copy is removed only after the shared write is verified.
   Private `offline.json` records owned file URIs and checksums, with a write journal for restart recovery.
   Edits to tracked shared files queue conditional uploads before remote synchronization; remote updates overwrite
   the same shared document so saved VLC paths remain stable. New files are imported only by **Sync offline changes**
   within the selected connection's folder; ordinary background synchronization does not import untracked additions.
   Importing adopts the existing shared file without duplicating the whole backlog. An immutable upload snapshot
   is created only when that file's transfer starts.
   Removing a shared file manually does not delete it on DAV; a pinned file downloads again on synchronization.
   Eviction removes bytes and cache flags only. Remote deletion is an
   explicit queued operation, never an inference from a missing cache file. Remote deletion releases unused
   names. If a deleted file reappears, its retained local bytes remain accessible under a separate name.
3. `files/pending` holds active and previously queued immutable upload payloads. New private imports and editor
   saves retain their durable source in `files/content/*.pending` until confirmed; the queue records its URI.
   Shared edits reference their existing shared file. Upgrades migrate the database without removing old pending
   payloads, accounts or cached files. Superseded unique revisions are kept in `files/recovery`.
   `files/edits` holds editor working copies and their
   captured base versions. After restart, only a journal marked complete by a successful close can resume an upload.
   Interrupted edits and failed closes leave the original intact. Nonempty partial writes appear as separate
   local recovery copies. A successful close can intentionally save an empty file. Damaged journals are isolated
   so other files stay accessible. Axes checks pending bytes against their saved hash before sending them.
   A damaged upload can be recovered from a matching cache copy. HTTP 202 leaves the edit pending.
   An offline download failure is recorded per file and other pinned files continue downloading.
4. Replacements, deletes and renames require strong ETags. New uploads use `If-None-Match: *`. A stale
   upload preserves the local edit as a separate, pinned `name.conflict.ext` file and synchronizes it.
   Existing copies are retained with numbered names such as `name.conflict.2.ext`. Repeated conflicts keep
   the same short naming pattern. A lost upload response is resolved
   by comparing content hashes before retrying. Failed destructive operations remain visible in Activity.
   File actions can discard pending changes explicitly. A rename rejected with HTTP 502 retries with a path-only
   destination, retaining the original ETag and overwrite protections. Updating a connection can replace expired
   credentials. Use a separate connection for another account to keep pending uploads and cached data isolated.
5. Local metadata and credentials belong to this Android installation. Shared files remain after uninstall, but their
   tracking metadata does not. Export private retained files before clearing application data or uninstalling Axes.
   Removing a connection removes its tracked cached/offline files, never server files or unknown shared files.
6. **Transfer settings** controls the shared transfer limit (three by default), free-space reserve (1 GiB) and
   temporary upload-copy limit (16 GiB). Existing payloads can upload even when they exceed the new limit.
   Raise the limit to upload a single larger file. Low disk space stops writes while preserving pending work;
   free space and select **Sync now** to retry. Already cached files remain readable.
   **Verify uploaded contents** is enabled per connection by default. Axes uses a stored-resource SHA-256 digest
   when provided with a matching `Content-Location`; otherwise it downloads and compares the bytes. Disabling
   verification avoids the extra download when the server returns a strong ETag. A mismatch keeps the pending
   source and snapshot and waits for **Sync now** before retrying. Failed transfers defer destructive operations.
   FreeFileSync `.ffs_db`, `.ffs_lock` and `.ffs_tmp` files and temporary folder trees are ignored, including
   during shared-folder import. An external edit made during an upload stays local and queues another revision.
7. Download checkpoints retain partial bytes and a strong ETag across process restarts. Axes validates the returned
   byte range before appending, and replaces the partial copy when the server ignores ranges. Queued uploads retain
   per-file retry deadlines; permission failures wait for a changed revision or **Sync now**. Explicit server deletion
   batches wait for review at 100 files, or all tracked files when at least 20 are affected. Approval applies only to
   the reviewed operation IDs and ETags. Unrelated transfers continue while deletion approval waits.
8. **Transfer settings** also offers unmetered-network and charging-only preferences for background synchronization.
   **Sync now** runs when connected and overrides those background preferences. Long-running workers show progress
   with **Stop this run**; cancellation closes active transfer sockets while preserving pending sources and checkpoints.
9. Background shared-file checks reuse a hash while size, full local modification time and file identity match a
   verified observation. Startup, manual checks and daily audits read contents again. Missing or unstable provider
   metadata falls back to content checks. Independent connections share the same transfer limit; fixed upload workers
   refill available slots and interleave small and large files, retaining metadata-operation barriers and draining
   existing upload snapshots before staging new sources.

## Current limits

1. Folder renaming/deletion and whole-device folder mirroring are not implemented. The browser and Android
   document picker use a cache; Android does not expose a Windows-style local drive. The shared offline folder is
   configured once. If its permission is revoked, select the same folder again using **Restore access**.
2. One file can be edited by one external editor at a time. Editors must close their writable descriptor
   to queue an upload. **Open** reads the existing cache; **Share** hands out a read-only temporary copy.
   Use **Edit in another app** to save back, or edit an existing tracked shared file and synchronize it afterwards.
   Shared files are visible to file browsers and media players with permission to read that device folder.
   Use **Sync offline changes** to import new files and folders placed in shared storage, or upload individual files in Axes.
3. Large transfers use WorkManager foreground notifications with progress and **Stop this run**. Android can still defer
   work or stop the process; validated HTTP download checkpoints survive interruption. Resumable HTTP uploads,
   certificate exceptions and non-Basic authentication are not implemented.
4. The first UI uses the light theme. Physical devices, unusual DAV servers and long-running background behavior
   need broader testing before a production release.

Licensed under the repository's [Apache License 2.0](../LICENSE).
