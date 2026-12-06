param([string]$Installer)

$ErrorActionPreference = 'Stop'
$windows = Split-Path $PSScriptRoot -Parent
$version = ([xml](Get-Content -LiteralPath (Join-Path $windows 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
if (!$Installer) { $Installer = Join-Path $windows "artifacts\installer\Axes-Setup-$version-x64.exe" }
$Installer = (Resolve-Path -LiteralPath $Installer).Path
$registration = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Axes_is1'
$startup = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'Axes.lnk'
if ((Test-Path -LiteralPath $registration) -or (Test-Path -LiteralPath $shortcut) -or
    (Get-ItemProperty -LiteralPath $startup -ErrorAction SilentlyContinue).Axes) {
    throw 'This check requires no existing Axes installation, shortcut or startup entry.'
}
if (Get-Process Axes -ErrorAction SilentlyContinue) { throw 'Exit Axes before running the installer checks.' }

$root = Join-Path $windows ('artifacts\installer-checks\' + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($root) | Out-Null
$app = Join-Path $root 'app'
$exe = Join-Path $app 'Axes.exe'
$uninstaller = Join-Path $app 'unins000.exe'
$settings = Join-Path $root 'settings.json'
$retained = Join-Path $root 'unsynchronized.txt'
[IO.File]::WriteAllText($settings, '{"Connections":[]}', [Text.UTF8Encoding]::new($false))
[IO.File]::WriteAllText($retained, 'retained local bytes', [Text.UTF8Encoding]::new($false))
$normalSettings = Join-Path $env:LOCALAPPDATA 'Axes\settings.json'
if ((Test-Path -LiteralPath $normalSettings) -and
    @((Get-Content -LiteralPath $normalSettings -Raw | ConvertFrom-Json).Connections).Count -gt 0) {
    throw 'Run installer checks in a Windows profile without configured Axes connections.'
}
$before = if (Test-Path -LiteralPath $normalSettings) { (Get-FileHash -LiteralPath $normalSettings).Hash } else { $null }
$process = $null
try {
    $setup = Start-Process -FilePath $Installer -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART',
        '/TASKS=startup', ('/DIR="' + $app + '"'), ('/LOG="' + (Join-Path $root 'install.log') + '"')) `
        -WindowStyle Hidden -PassThru -Wait
    if ($setup.ExitCode -ne 0 -or !(Test-Path -LiteralPath $exe) -or
        !(Test-Path -LiteralPath (Join-Path $app 'coreclr.dll')) -or !(Test-Path -LiteralPath $registration) -or
        !(Test-Path -LiteralPath $shortcut) -or
        (Get-ItemPropertyValue -LiteralPath $startup -Name Axes) -ne ('"' + $exe + '" --background')) {
        throw 'Installation, shortcut or startup registration failed.'
    }
    Write-Output 'PASS: per-user installation, Start menu shortcut and optional startup'

    $process = Start-Process -FilePath $exe -ArgumentList @('--background', '--settings', ('"' + $settings + '"')) `
        -WindowStyle Hidden -PassThru
    if (!$process.WaitForInputIdle(10000)) { throw 'Installed application did not start.' }
    $setup = Start-Process -FilePath $Installer -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART',
        '/TASKS=', ('/DIR="' + $app + '"'), ('/LOG="' + (Join-Path $root 'upgrade.log') + '"')) `
        -WindowStyle Hidden -PassThru -Wait
    if ($setup.ExitCode -ne 0 -or !$process.WaitForExit(5000) -or
        (Get-ItemProperty -LiteralPath $startup -ErrorAction SilentlyContinue).Axes) {
        throw 'Updating the running application or clearing startup failed.'
    }
    $process.Dispose()
    $process = $null
    Write-Output 'PASS: in-place update gracefully exits the running app and applies startup selection'

    Move-Item -LiteralPath $exe -Destination ($exe + '.disabled')
    try {
        $remove = Start-Process -FilePath $uninstaller -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART',
            ('/LOG="' + (Join-Path $root 'blocked-uninstall.log') + '"')) -WindowStyle Hidden -PassThru -Wait
        if (!(Test-Path -LiteralPath $uninstaller) -or !(Test-Path -LiteralPath $registration)) {
            throw 'Uninstall removed the app despite a failed preparation step.'
        }
    }
    finally { Move-Item -LiteralPath ($exe + '.disabled') -Destination $exe }
    Write-Output 'PASS: uninstall aborts before removing files if application cleanup cannot run'

    $process = Start-Process -FilePath $exe -ArgumentList @('--background', '--settings', ('"' + $settings + '"')) `
        -WindowStyle Hidden -PassThru
    if (!$process.WaitForInputIdle(10000)) { throw 'Installed application did not restart.' }
    $remove = Start-Process -FilePath $uninstaller -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART',
        ('/LOG="' + (Join-Path $root 'uninstall.log') + '"')) -WindowStyle Hidden -PassThru -Wait
    if ($remove.ExitCode -ne 0 -or !$process.WaitForExit(5000) -or (Test-Path -LiteralPath $exe) -or
        (Test-Path -LiteralPath $registration) -or (Test-Path -LiteralPath $shortcut) -or
        [IO.File]::ReadAllText($retained) -ne 'retained local bytes' -or
        [IO.File]::ReadAllText($settings) -ne '{"Connections":[]}') {
        throw 'Uninstall failed or changed retained local data.'
    }
    $after = if (Test-Path -LiteralPath $normalSettings) { (Get-FileHash -LiteralPath $normalSettings).Hash } else { $null }
    if ($before -ne $after) { throw 'Installer checks changed normal desktop settings.' }
    Write-Output 'PASS: uninstall exits the app, removes integration and preserves settings and local data'
    Write-Output "Installer check logs: $root"
}
finally {
    if ((Test-Path -LiteralPath $uninstaller) -and (Test-Path -LiteralPath $exe)) {
        Start-Process -FilePath $uninstaller -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART') `
            -WindowStyle Hidden -Wait
    }
    if ($process) { $process.Dispose() }
}
