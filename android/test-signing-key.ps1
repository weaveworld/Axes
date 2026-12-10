$ErrorActionPreference = 'Stop'
$source = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'create-signing-key.ps1'))
$root = Join-Path $PSScriptRoot ('artifacts/signing-tests/' + [guid]::NewGuid().ToString('N'))
foreach ($failure in @('configuration', 'keytool', 'after-key')) {
    $folder = Join-Path $root $failure
    [IO.Directory]::CreateDirectory($folder) | Out-Null
    $script = Join-Path $folder 'create-signing-key.ps1'
    $properties = Join-Path $folder 'signing.properties'
    $keystore = Join-Path $folder 'key/axes-release.jks'
    $checkpoint = switch ($failure) {
        'configuration' { '    [IO.File]::WriteAllText($properties,' }
        'keytool' { "    & (Join-Path " + '$env:JAVA_HOME' + " 'bin/keytool.exe')" }
        'after-key' { "    if (" + '$LASTEXITCODE' + ") { throw 'Signing key generation failed.' }" }
    }
    if (!$source.Contains($checkpoint)) { throw "Missing failure checkpoint: $failure" }
    $injection = switch ($failure) {
        'configuration' { '    [IO.File]::WriteAllText($properties, "partial")' }
        'keytool' { '    [IO.File]::WriteAllText($keystore, "partial")' }
        'after-key' { '' }
    }
    $injection += "`n    throw 'Injected $failure failure'`n"
    $faulted = if ($failure -eq 'after-key') { $source.Replace($checkpoint, $checkpoint + $injection) }
        else { $source.Replace($checkpoint, $injection + $checkpoint) }
    [IO.File]::WriteAllText($script, $faulted, [Text.UTF8Encoding]::new($false))
    $failed = $false
    try { & $script -Directory (Split-Path $keystore) *> (Join-Path $folder 'failure.log') }
    catch {
        if ($_.Exception.Message -notlike "*Injected $failure failure*") { throw }
        $failed = $true
    }
    if (!$failed -or (Test-Path -LiteralPath $keystore) -or (Test-Path -LiteralPath $properties) -or
        (Test-Path Env:AXES_KEY_CREATION_PASSWORD)) { throw "Incomplete rollback after $failure" }
    [IO.File]::WriteAllText($script, $source, [Text.UTF8Encoding]::new($false))
    & $script -Directory (Split-Path $keystore) *> (Join-Path $folder 'retry.log')
    $saved = @{}
    foreach ($line in Get-Content -LiteralPath $properties) {
        $name, $value = $line.Split('=', 2)
        $saved[$name] = $value
    }
    $env:AXES_KEY_TEST_PASSWORD = $saved.storePassword
    try {
        & (Join-Path $env:JAVA_HOME 'bin/keytool.exe') -list -keystore $keystore -alias axes `
            -storepass:env AXES_KEY_TEST_PASSWORD *> (Join-Path $folder 'verify.log')
        if ($LASTEXITCODE) { throw 'Saved password does not open the generated key.' }
    } finally { Remove-Item Env:AXES_KEY_TEST_PASSWORD }
    $before = (Get-FileHash -LiteralPath $keystore).Hash
    try { & $script -Directory (Split-Path $keystore) *> (Join-Path $folder 'existing.log'); throw 'Existing key overwritten' }
    catch { if ($_.Exception.Message -notlike '*already exists*') { throw } }
    if ((Get-FileHash -LiteralPath $keystore).Hash -ne $before) { throw 'Existing key changed.' }
    Write-Output "PASS: $failure failure rolls back, retry creates a usable key, existing identity is preserved"
}
