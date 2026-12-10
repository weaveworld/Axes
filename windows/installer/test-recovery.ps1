param([Parameter(Mandatory)][string]$PreviousInstaller, [Parameter(Mandatory)][string]$Installer,
    [Parameter(Mandatory)][string]$PreviousCli)

$ErrorActionPreference = 'Stop'
if (Get-Process Axes -ErrorAction SilentlyContinue) { throw 'Exit Axes before running recovery checks.' }
$PreviousInstaller = (Resolve-Path -LiteralPath $PreviousInstaller).Path
$Installer = (Resolve-Path -LiteralPath $Installer).Path
$PreviousCli = (Resolve-Path -LiteralPath $PreviousCli).Path
$windows = Split-Path $PSScriptRoot -Parent
$installed = Get-ItemProperty 'HKCU:/Software/Microsoft/Windows/CurrentVersion/Uninstall/Axes_is1' -ErrorAction Stop
$exe = Join-Path $installed.InstallLocation 'Axes.exe'
$version = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe).FileVersion
$root = Join-Path $windows ('artifacts/recovery-tests/' + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($root) | Out-Null
$normal = Join-Path $root 'portable.json'
$local = Join-Path $root 'portable'
[IO.Directory]::CreateDirectory((Join-Path $local '.axes-sync/transfers')) | Out-Null
$database = Join-Path $local '.axes-sync/state.db'
$payload = Join-Path $local '.axes-sync/transfers/pending.upload'
[IO.File]::WriteAllText($database, 'retained baseline')
[IO.File]::WriteAllText($payload, 'unsent edit')
@{Connections = @(@{LocalFolder = $local; UseCloudFiles = $true})} | ConvertTo-Json -Depth 4 |
    Set-Content -LiteralPath $normal -Encoding utf8NoBOM

# Compile the real helper with its user-profile reads redirected to an isolated portable fixture.
$source = [IO.File]::ReadAllText((Join-Path $windows 'tools/Axes.UpgradeChecks/Program.cs'))
$literal = ConvertTo-Json -InputObject $normal -Compress
$source = $source.Replace('DesktopSettings.Filename', $literal).Replace('DesktopSettings.Load()', "DesktopSettings.Load($literal)")
$source = $source.Replace('@"Software\Microsoft\Windows\CurrentVersion\Uninstall\Axes_is1"',
    ('@"Software\AxesUpgradeSafety-' + [guid]::NewGuid().ToString('N') + '"'))
$probe = Join-Path $root 'guard'
[IO.Directory]::CreateDirectory($probe) | Out-Null
[IO.File]::WriteAllText((Join-Path $probe 'Program.cs'), $source, [Text.UTF8Encoding]::new($false))
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0-windows10.0.19041.0</TargetFramework></PropertyGroup>
  <ItemGroup><ProjectReference Include="$windows/src/Axes.Windows/Axes.Windows.csproj"/>
    <FrameworkReference Include="Microsoft.AspNetCore.App"/>
    <Compile Include="$windows/tests/Axes.Sync.Tests/WebDavServer.cs" Link="WebDavServer.cs"/>
  </ItemGroup>
</Project>
"@ | Set-Content -LiteralPath (Join-Path $probe 'guard.csproj') -Encoding utf8NoBOM
$result = dotnet run --project "$probe/guard.csproj" -- absent-old.exe absent-new.exe absent-cli.dll 2>&1
if (!$LASTEXITCODE -or ($result -join "`n") -notlike '*Portable Cloud Files connections exist*' -or
    !(Test-Path -LiteralPath $database) -or [IO.File]::ReadAllText($payload) -ne 'unsent edit') {
    throw 'Portable configuration was not protected before installation.'
}
Write-Output 'PASS: portable connections without an installer registration are rejected before any installation'

# The first invocation fails. Recovery must invoke the same installer again and restore the real current build.
$wrapper = Join-Path $root 'installer'
[IO.Directory]::CreateDirectory($wrapper) | Out-Null
$marker = ConvertTo-Json -InputObject (Join-Path $wrapper 'called') -Compress
$installerLiteral = ConvertTo-Json -InputObject $Installer -Compress
@"
using System.Diagnostics;
if (!File.Exists($marker)) { File.WriteAllText($marker, "first attempt"); return 23; }
var start = new ProcessStartInfo($installerLiteral) { UseShellExecute = false, CreateNoWindow = true };
foreach (var argument in args) start.ArgumentList.Add(argument);
using var process = Process.Start(start)!;
process.WaitForExit();
return process.ExitCode;
"@ | Set-Content -LiteralPath (Join-Path $wrapper 'Program.cs') -Encoding utf8NoBOM
@'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup>
</Project>
'@ | Set-Content -LiteralPath (Join-Path $wrapper 'failure.csproj') -Encoding utf8NoBOM
dotnet build "$wrapper/failure.csproj" -c Release *> (Join-Path $root 'wrapper-build.log')
if ($LASTEXITCODE) { throw 'Failed-installer fixture did not build.' }
Push-Location (Split-Path $windows -Parent)
try {
    $result = dotnet run --project windows/tools/Axes.UpgradeChecks -c Release -- $PreviousInstaller `
        "$wrapper/bin/Release/net10.0/failure.exe" $PreviousCli 2>&1
    $result | Set-Content -LiteralPath (Join-Path $root 'recovery.log') -Encoding utf8NoBOM
    if (!$LASTEXITCODE -or ($result -join "`n") -notlike '*restored the current installation*' -or
        [Diagnostics.FileVersionInfo]::GetVersionInfo($exe).FileVersion -ne $version) {
        throw "Failed upgrade did not restore the installed version. Logs: $root"
    }
} finally { Pop-Location }
Write-Output 'PASS: failing current installer restores the existing current installation before reporting failure'
