param([string]$PreviousRef = '@1.2.20261209', [string]$Installer)

$ErrorActionPreference = 'Stop'
if (Get-Process Axes -ErrorAction SilentlyContinue) { throw 'Exit Axes before running the upgrade check.' }
$repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$root = Join-Path $repository ('windows/artifacts/upgrade-source/' + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($root) | Out-Null
Push-Location $repository
try {
    git archive --format=zip "--output=$root/previous.zip" $PreviousRef
    if ($LASTEXITCODE) { throw 'Fetch the previous release tag before running this check.' }
    Expand-Archive -LiteralPath "$root/previous.zip" -DestinationPath "$root/previous"
    & "$root/previous/windows/installer/build.ps1"
    dotnet build "$root/previous/windows/src/Axes.Cli" -c Release
    if ($LASTEXITCODE) { throw 'Previous CLI build failed.' }
    if (!$Installer) {
        & "$PSScriptRoot/build.ps1"
        $version = ([xml](Get-Content windows/Directory.Build.props -Raw)).Project.PropertyGroup.Version
        $Installer = Join-Path $repository "windows/artifacts/installer/Axes-Setup-$version-x64.exe"
    }
    $previousVersion = ([xml](Get-Content "$root/previous/windows/Directory.Build.props" -Raw)).Project.PropertyGroup.Version
    dotnet run --project windows/tools/Axes.UpgradeChecks -c Release -- `
        "$root/previous/windows/artifacts/installer/Axes-Setup-$previousVersion-x64.exe" $Installer `
        "$root/previous/windows/src/Axes.Cli/bin/Release/net10.0/Axes.Cli.dll"
    if ($LASTEXITCODE) { throw 'Windows upgrade check failed.' }
} finally { Pop-Location }
