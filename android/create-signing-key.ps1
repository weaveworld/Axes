param([string]$Directory = (Join-Path $env:LOCALAPPDATA 'Axes/Signing'))

$ErrorActionPreference = 'Stop'
$properties = Join-Path $PSScriptRoot 'signing.properties'
$keystore = Join-Path ([IO.Path]::GetFullPath($Directory)) 'axes-release.jks'
if ((Test-Path -LiteralPath $properties) -or (Test-Path -LiteralPath $keystore)) {
    throw 'Signing configuration or key already exists. Reuse it for updates.'
}
[IO.Directory]::CreateDirectory((Split-Path $keystore)) | Out-Null
$env:AXES_KEY_CREATION_PASSWORD = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
try {
    & (Join-Path $env:JAVA_HOME 'bin/keytool.exe') -genkeypair -keystore $keystore -alias axes -keyalg RSA -keysize 3072 `
        -validity 10000 -dname 'CN=Axes' -storetype PKCS12 -storepass:env AXES_KEY_CREATION_PASSWORD `
        -keypass:env AXES_KEY_CREATION_PASSWORD
    if ($LASTEXITCODE) { throw 'Signing key generation failed.' }
    [IO.File]::WriteAllText($properties,
        "storeFile=$($keystore.Replace('\', '/'))`nstorePassword=$env:AXES_KEY_CREATION_PASSWORD`n" +
        "keyAlias=axes`nkeyPassword=$env:AXES_KEY_CREATION_PASSWORD`n", [Text.UTF8Encoding]::new($false))
    $account = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    & icacls.exe $keystore /inheritance:r /grant:r "${account}:(F)" | Out-Null
    if ($LASTEXITCODE) { throw 'Cannot restrict signing key permissions.' }
    & icacls.exe $properties /inheritance:r /grant:r "${account}:(F)" | Out-Null
    if ($LASTEXITCODE) { throw 'Cannot restrict signing configuration permissions.' }
    Write-Output "Signing key created at $keystore. Back up the key and signing.properties securely before distribution."
} finally { Remove-Item Env:AXES_KEY_CREATION_PASSWORD }
