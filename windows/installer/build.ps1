param([string]$Iscc)

$ErrorActionPreference = 'Stop'
$windows = Split-Path $PSScriptRoot -Parent
$properties = ([xml](Get-Content -LiteralPath (Join-Path $windows 'Directory.Build.props') -Raw)).Project.PropertyGroup
$version = $properties.Version
if (!$Iscc) {
    $Iscc = (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source
    foreach ($root in @(${env:ProgramFiles(x86)}, $env:ProgramFiles, (Join-Path $env:LOCALAPPDATA 'Programs'))) {
        foreach ($name in @('Inno Setup 7', 'Inno Setup 6')) {
            $candidate = Join-Path $root "$name\ISCC.exe"
            if (!$Iscc -and (Test-Path -LiteralPath $candidate)) { $Iscc = $candidate }
        }
    }
}
if (!$Iscc) { throw 'Install Inno Setup 6.3 or newer, or pass its compiler path with -Iscc.' }

$artifacts = [IO.Path]::GetFullPath((Join-Path $windows 'artifacts'))
$publish = [IO.Path]::GetFullPath((Join-Path $artifacts 'publish\win-x64'))
$output = Join-Path $artifacts 'installer'
if (!$publish.StartsWith($artifacts + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Publish cleanup target is outside the artifacts directory.'
}
if (Test-Path -LiteralPath $publish) { Remove-Item -LiteralPath $publish -Recurse -Force }
dotnet restore (Join-Path $windows 'Axes.slnx') --locked-mode
if ($LASTEXITCODE -ne 0) { throw 'Dependency restore failed.' }
dotnet publish (Join-Path $windows 'src\Axes.Desktop') -c Release -r win-x64 --self-contained true --no-restore `
    -p:DebugType=None -p:DebugSymbols=false -o $publish
if ($LASTEXITCODE -ne 0) { throw 'Application publish failed.' }
Copy-Item -LiteralPath (Join-Path (Split-Path $windows -Parent) 'LICENSE') -Destination $publish
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'THIRD-PARTY-NOTICES.txt') -Destination $publish
$licenses = Join-Path $publish 'licenses'
[IO.Directory]::CreateDirectory($licenses) | Out-Null
Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'licenses') -File | Copy-Item -Destination $licenses
$assets = Get-Content -LiteralPath (Join-Path $windows 'src\Axes.Desktop\obj\project.assets.json') -Raw | ConvertFrom-Json
$packageRoot = @($assets.packageFolders.PSObject.Properties.Name)[0]
$dependencies = Get-Content -LiteralPath (Join-Path $publish 'Axes.deps.json') -Raw | ConvertFrom-Json
foreach ($library in $dependencies.libraries.PSObject.Properties) {
    if ($library.Value.type -eq 'project') { continue }
    $package = ($library.Name -replace '^runtimepack\.', '').ToLowerInvariant()
    $folder = Join-Path $packageRoot $package
    if (!(Test-Path -LiteralPath $folder)) { continue }
    foreach ($notice in Get-ChildItem -LiteralPath $folder -File |
        Where-Object { $_.Name -match '^(LICENSE|NOTICE|THIRD-PARTY-NOTICES|COPYING)(\.|$)' }) {
        $destination = Join-Path $licenses $package
        [IO.Directory]::CreateDirectory($destination) | Out-Null
        Copy-Item -LiteralPath $notice.FullName -Destination $destination
    }
}
& $Iscc /Q "/DAppVersion=$version" "/DAppFileVersion=$($properties.FileVersion)" `
    "/DPublishDir=$publish" "/DOutputDir=$output" (Join-Path $PSScriptRoot 'Axes.iss')
if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed.' }
$installer = Join-Path $output "Axes-Setup-$version-x64.exe"
[IO.File]::WriteAllText($installer + '.sha256',
    (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash.ToLowerInvariant() + '  ' +
    [IO.Path]::GetFileName($installer) + "`n", [Text.UTF8Encoding]::new($false))
Write-Output "Installer: $installer"
