param([switch]$DeviceTests, [switch]$Live, [switch]$Release)

$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $tasks = @(':app:testDebugUnitTest', ':app:lintDebug', ':app:assembleDebug', '--console=plain')
    if ($Release) { $tasks += ':app:assembleRelease' }
    if ($DeviceTests -or $Live) { $tasks += ':app:connectedDebugAndroidTest' }
    if ($Live) {
        $configuration = @{}
        foreach ($line in Get-Content -LiteralPath (Join-Path $PSScriptRoot '../.env') -Encoding utf8) {
            if ([string]::IsNullOrWhiteSpace($line) -or $line.TrimStart().StartsWith('#')) { continue }
            $name, $value = $line.Split('=', 2)
            $configuration[$name.Trim()] = $value.Trim().Trim('"').Trim("'")
        }
        if (!$configuration.AXES_DEV_FOLDER_URL) { throw 'Set AXES_DEV_FOLDER_URL in the root .env first.' }
        $tasks += "-Pandroid.testInstrumentationRunnerArguments.davUrl=$($configuration.AXES_DEV_FOLDER_URL)"
    }
    & ./gradlew.bat @tasks
    if ($LASTEXITCODE -ne 0) { throw "Android checks failed ($LASTEXITCODE)." }
    New-Item -ItemType Directory -Force artifacts | Out-Null
    Copy-Item -LiteralPath app/build/outputs/apk/debug/app-debug.apk -Destination artifacts/Axes-android-debug.apk
    $hash = (Get-FileHash artifacts/Axes-android-debug.apk -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText((Join-Path $PSScriptRoot 'artifacts/Axes-android-debug.apk.sha256'),
        "$hash  Axes-android-debug.apk`n", [Text.UTF8Encoding]::new($false))
    Write-Output 'APK: android/artifacts/Axes-android-debug.apk (development signing key)'
    if ($Release) {
        Copy-Item -LiteralPath app/build/outputs/apk/release/app-release.apk -Destination artifacts/Axes-android.apk
        $hash = (Get-FileHash artifacts/Axes-android.apk -Algorithm SHA256).Hash.ToLowerInvariant()
        [IO.File]::WriteAllText((Join-Path $PSScriptRoot 'artifacts/Axes-android.apk.sha256'),
            "$hash  Axes-android.apk`n", [Text.UTF8Encoding]::new($false))
        Write-Output 'APK: android/artifacts/Axes-android.apk (persistent release signing key)'
    }
}
finally { Pop-Location }
