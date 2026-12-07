# Axes

<img src="windows/src/Axes.Desktop/Assets/axes.png" alt="Axes Earth logo" width="144">

Remote folders, within reach. Axes synchronizes local folders with generic WebDAV servers and provides
files on demand, local caching and offline availability through Windows Explorer.

The native Kotlin [Android application](android/README.md) includes an internal file browser, offline caching,
DAV synchronization and Android document-picker integration. It is an initial development version.

1. Connect multiple WebDAV servers, each with its own local folder.
2. Open online-only files to download them; pin files or folders for offline use, or free cached space.
3. Manage connections, synchronization, recent activity and errors from the desktop window and tray.
4. Store passwords in Windows Credential Manager and preserve both versions of conflicting edits.

The Windows application, command-line client, tests and build instructions are in [windows](windows/README.md).
Builds require the free .NET 10 SDK; Visual Studio is optional.
The [installer instructions](windows/README.md#build-the-windows-installer) produce a self-contained setup EXE
with optional startup at sign-in.

```powershell
cd windows
dotnet restore Axes.slnx --locked-mode
dotnet build Axes.slnx -c Release --no-restore
dotnet test Axes.slnx -c Release --no-build
dotnet run --project src/Axes.Desktop -c Release
```

`main` is the default branch; `develop` is used for ongoing development.

For checkout-specific development settings, copy `.env.example` to `.env` and edit its values.
Run `./dev.ps1 desktop` to launch a separate development configuration, or `./dev.ps1 webdav` /
`./dev.ps1 windows` for the live integration checks. `.env` and generated settings under `windows/artifacts`
are gitignored. See the [development configuration](windows/README.md#development-configuration).

Licensed under [Apache License 2.0](LICENSE).
