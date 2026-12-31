param([Parameter(Mandatory)][string]$PreviousApk, [Parameter(Mandatory)][string]$Serial, [string]$PreviousTestsApk)

$ErrorActionPreference = 'Stop'
if (!$Serial.StartsWith('emulator-')) { throw 'Use a disposable emulator for upgrade checks.' }
$PreviousApk = (Resolve-Path -LiteralPath $PreviousApk).Path
if ($PreviousTestsApk) { $PreviousTestsApk = (Resolve-Path -LiteralPath $PreviousTestsApk).Path }
$sdk = if ($env:ANDROID_HOME) { $env:ANDROID_HOME } else { Join-Path $env:LOCALAPPDATA 'Android/Sdk' }
$adb = Join-Path $sdk 'platform-tools/adb.exe'
$signer = Join-Path $sdk 'build-tools/36.0.0/apksigner.bat'
$configuration = @{}
$properties = Join-Path $PSScriptRoot 'signing.properties'
if (Test-Path -LiteralPath $properties) {
    foreach ($line in Get-Content -LiteralPath $properties) {
        if ($line -match '^([^#=]+)=(.*)$') { $configuration[$matches[1]] = $matches[2] }
    }
}
$key = if ($env:AXES_ANDROID_KEYSTORE) { $env:AXES_ANDROID_KEYSTORE } else { $configuration.storeFile }
$alias = if ($env:AXES_ANDROID_KEY_ALIAS) { $env:AXES_ANDROID_KEY_ALIAS } else { $configuration.keyAlias }
$env:AXES_UPGRADE_STORE_PASSWORD = if ($env:AXES_ANDROID_STORE_PASSWORD) { $env:AXES_ANDROID_STORE_PASSWORD } else { $configuration.storePassword }
$env:AXES_UPGRADE_KEY_PASSWORD = if ($env:AXES_ANDROID_KEY_PASSWORD) { $env:AXES_ANDROID_KEY_PASSWORD } else { $configuration.keyPassword }
if (!$key -or !$env:AXES_UPGRADE_STORE_PASSWORD -or !$alias -or !$env:AXES_UPGRADE_KEY_PASSWORD) {
    throw 'Configure persistent release signing first.'
}
Push-Location $PSScriptRoot
try {
    ./gradlew.bat :app:assembleRelease :app:assembleDebugAndroidTest --console=plain
    if ($LASTEXITCODE) { throw 'Upgrade APK build failed.' }
    $root = Join-Path $PSScriptRoot ('artifacts/upgrade/' + [guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($root) | Out-Null
    # Re-sign only the old test artifact, so both versions use the persistent release identity.
    # Existing debug installations have a different identity and cannot update to this release key.
    $artifacts = @(@($PreviousApk, 'previous.apk'), @('app/build/outputs/apk/androidTest/debug/app-debug-androidTest.apk', 'tests.apk'))
    if ($PreviousTestsApk) { $artifacts += ,@($PreviousTestsApk, 'old-tests.apk') }
    foreach ($apk in $artifacts) {
        & $signer sign --ks $key --ks-key-alias $alias --ks-pass env:AXES_UPGRADE_STORE_PASSWORD `
            --key-pass env:AXES_UPGRADE_KEY_PASSWORD --out (Join-Path $root $apk[1]) $apk[0]
        if ($LASTEXITCODE) { throw 'Cannot sign upgrade test artifact.' }
    }
    & $adb -s $Serial install -r (Join-Path $root 'previous.apk')
    if ($LASTEXITCODE) { throw 'Previous APK installation failed. Use an emulator without Axes installed.' }
    & $adb -s $Serial install -r (Join-Path $root $(if ($PreviousTestsApk) { 'old-tests.apk' } else { 'tests.apk' }))
    if ($LASTEXITCODE) { throw 'Instrumentation installation failed.' }
    foreach ($phase in @('seed', 'verify')) {
        if ($phase -eq 'verify') {
            & $adb -s $Serial shell am force-stop org.weaveworld.axes
            & $adb -s $Serial install -r app/build/outputs/apk/release/app-release.apk
            if ($LASTEXITCODE) { throw 'APK update failed.' }
            & $adb -s $Serial install -r (Join-Path $root 'tests.apk')
            if ($LASTEXITCODE) { throw 'Updated instrumentation installation failed.' }
        }
        $result = & $adb -s $Serial shell am instrument -w -e class org.weaveworld.axes.UpgradeTest `
            -e upgradePhase $phase org.weaveworld.axes.test/androidx.test.runner.AndroidJUnitRunner
        $result | Write-Output
        if (($result -join "`n") -notmatch 'OK \(1 test\)') { throw "Upgrade $phase failed." }
    }
    Write-Output 'PASS: signed APK update preserves accounts, credentials, offline files, sync token and queued bytes, then uploads them'
} finally {
    Remove-Item Env:AXES_UPGRADE_STORE_PASSWORD, Env:AXES_UPGRADE_KEY_PASSWORD -ErrorAction SilentlyContinue
    Pop-Location
}
