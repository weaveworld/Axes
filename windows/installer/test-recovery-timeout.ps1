$ErrorActionPreference = 'Stop'
$windows = Split-Path $PSScriptRoot -Parent
$root = Join-Path $windows ('artifacts/timeout-tests/' + [guid]::NewGuid().ToString('N'))
$installer = Join-Path $root 'installer'
$probe = Join-Path $root 'probe'
[IO.Directory]::CreateDirectory($installer) | Out-Null
[IO.Directory]::CreateDirectory($probe) | Out-Null
$literal = ConvertTo-Json -InputObject $root -Compress
@"
using System.Diagnostics;
var root = $literal;
if (args.Contains("--child")) {
    File.WriteAllText(Path.Combine(root, "child.pid"), Environment.ProcessId.ToString());
    await Task.Delay(20000);
    return 0;
}
File.WriteAllText(Path.Combine(root, "root.pid"), Environment.ProcessId.ToString());
var mode = Environment.GetEnvironmentVariable("AXES_RECOVERY_TEST_MODE");
if (mode == "exit") return 23;
if (mode == "timeout") {
    using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--child") {
        UseShellExecute = false, CreateNoWindow = true
    })!;
    await Task.Delay(20000);
}
return 0;
"@ | Set-Content -LiteralPath "$installer/Program.cs" -Encoding utf8NoBOM
@'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup>
</Project>
'@ | Set-Content -LiteralPath "$installer/fixture.csproj" -Encoding utf8NoBOM

# Exercise the helper's real recovery block and wait function without using an actual installation.
$source = [IO.File]::ReadAllText((Join-Path $windows 'tools/Axes.UpgradeChecks/Program.cs')).Replace("`r`n", "`n")
$helperStart = $source.IndexOf('static async Task WaitForInstallerAsync(')
if ($helperStart -lt 0) { throw 'Installer wait function missing.' }
$main = $source.Substring(0, $helperStart)
$start = $main.LastIndexOf("    finally`n    {")
$end = $main.LastIndexOf("`n    }`n}")
if ($start -lt 0 -or $end -lt $start) { throw 'Recovery cleanup block missing.' }
$start = $main.IndexOf('{', $start) + 1
$body = $main.Substring($start, $end - $start)
$helper = $source.Substring($helperStart).Replace('TimeSpan.FromMinutes(3)', 'TimeSpan.FromSeconds(3)')
@"
using System.Diagnostics;
using Axes.Windows;
var root = $literal;
var installDirectory = root;
var startupSelected = false;
var restoreInstallation = true;
var installed = true;
var id = Guid.NewGuid();
var mode = Environment.GetEnvironmentVariable("AXES_RECOVERY_TEST_MODE");
WindowsCredentials.Save(id, "recovery-fixture", "temporary test credential");
try {
    Exception? failure = null;
    try {
$body
    } catch (Exception error) { failure = error; }
    if (mode == "timeout" && failure is not TimeoutException ||
        mode == "exit" && failure?.Message.StartsWith("Could not restore the current installation") != true ||
        mode == "success" && failure is not null)
        throw new Exception("Unexpected recovery outcome", failure);
    if (WindowsCredentials.Read(id) is not null) throw new Exception("Recovery leaked its temporary credential.");
    foreach (var name in new[] { "root.pid", "child.pid" }) {
        var path = Path.Combine(root, name);
        if (!File.Exists(path)) {
            if (mode == "timeout") throw new Exception("Stalled installer did not start its process tree.");
            continue;
        }
        try {
            using var process = Process.GetProcessById(int.Parse(File.ReadAllText(path)));
            if (!process.HasExited) {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                throw new Exception("Recovery left an installer process running.");
            }
        } catch (ArgumentException) { }
    }
    Console.WriteLine("PASS: " + mode + " recovery leaves no installer process or temporary credential");
} finally { WindowsCredentials.Delete(id); }
$helper
"@ | Set-Content -LiteralPath "$probe/Program.cs" -Encoding utf8NoBOM
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0-windows10.0.19041.0</TargetFramework></PropertyGroup>
  <ItemGroup><ProjectReference Include="$windows/src/Axes.Windows/Axes.Windows.csproj"/></ItemGroup>
</Project>
"@ | Set-Content -LiteralPath "$probe/probe.csproj" -Encoding utf8NoBOM
dotnet build "$installer/fixture.csproj" -c Release *> "$root/installer-build.log"
if ($LASTEXITCODE) { throw 'Installer fixture build failed.' }
$exe = Join-Path $installer 'bin/Release/net10.0/fixture.exe'
Copy-Item -LiteralPath $exe -Destination (Join-Path $root 'Axes.exe')
$previousMode = $env:AXES_RECOVERY_TEST_MODE
try {
    foreach ($mode in @('success', 'exit', 'timeout')) {
        [IO.File]::Delete((Join-Path $root 'root.pid'))
        [IO.File]::Delete((Join-Path $root 'child.pid'))
        $env:AXES_RECOVERY_TEST_MODE = $mode
        dotnet run --project "$probe/probe.csproj" -c Release -- unused $exe
        if ($LASTEXITCODE) { throw "Recovery $mode check failed. Artifacts: $root" }
    }
} finally { $env:AXES_RECOVERY_TEST_MODE = $previousMode }
