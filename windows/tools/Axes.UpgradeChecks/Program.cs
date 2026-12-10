using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Axes.Sync;
using Axes.Sync.Tests;
using Axes.Windows;
using Microsoft.Win32;

if (args.Length != 3)
    throw new ArgumentException("Supply previous installer, current installer and previous CLI DLL.");
if (Process.GetProcessesByName("Axes").Length != 0)
    throw new InvalidOperationException("Exit Axes before running the upgrade check.");
var root = Path.GetFullPath(Path.Combine("artifacts", "upgrade-checks", Guid.NewGuid().ToString("N")));
Directory.CreateDirectory(root);
var settings = Path.Combine(root, "settings.json");
var cliSettings = Path.Combine(root, "cli.json");
var local = Path.Combine(root, "local");
Directory.CreateDirectory(local);
var stateDirectory = Path.Combine(local, ".axes-sync");
const string registration = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Axes_is1";
const string startupKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
using var existing = Registry.CurrentUser.OpenSubKey(registration);
var installed = existing is not null;
var installDirectory = existing?.GetValue("InstallLocation") as string ?? Path.Combine(root, "app");
using var startup = Registry.CurrentUser.OpenSubKey(startupKey);
var startupSelected = startup?.GetValue("Axes") is string;
var normalBefore = File.Exists(DesktopSettings.Filename) ? File.ReadAllBytes(DesktopSettings.Filename) : null;
if (!installed && DesktopSettings.Load().Connections.Any(p => p.UseCloudFiles))
    throw new InvalidOperationException("Portable Cloud Files connections exist. Run this check in an isolated Windows profile.");
var restoreInstallation = false;
var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
var id = Guid.NewGuid();
Process? running = null;
await using var server = new WebDavServer();
await server.StartAsync();
server.RequiredAuthorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("upgrade:" + secret));
server.Files["cached.txt"] = new ServerFile("offline content");
var profile = new ConnectionProfile { Id = id, Name = "Upgrade connection", Url = server.Root.AbsoluteUri,
    Username = "upgrade", CredentialId = id, LocalFolder = local, Enabled = false, UseCloudFiles = false };
new DesktopSettings { PollIntervalSeconds = 37, Connections = [profile] }.Save(settings);
File.WriteAllText(cliSettings, JsonSerializer.Serialize(new { Connections = new[] { new {
    profile.Name, profile.Url, profile.Username, profile.LocalFolder, PasswordEnvironmentVariable = "AXES_UPGRADE_PASSWORD" } } }));
WindowsCredentials.Save(id, "upgrade", secret);
try
{
    for (var pass = 0; pass < 2; pass++)
    {
        if (pass == 1)
        {
            File.WriteAllText(Path.Combine(local, "pending.txt"), "unsent edit");
            server.FailPut = true;
        }
        var cli = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { Path.GetFullPath(args[2]), "sync", cliSettings }) cli.ArgumentList.Add(argument);
        cli.Environment["AXES_UPGRADE_PASSWORD"] = secret;
        using var process = Process.Start(cli)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        await Task.WhenAll(output, error);
        if (process.ExitCode != pass) throw new Exception("Previous CLI did not create the expected durable upload.");
    }
    string payload;
    using (var state = new SyncState(Path.Combine(stateDirectory, "state.db"), profile.Url + "\nupgrade", true))
        payload = state.ReadPending()["pending.txt"].Payload!;
    var before = Directory.GetFiles(stateDirectory, "*", SearchOption.AllDirectories)
        .Append(settings).Append(Path.Combine(local, "cached.txt")).Append(Path.Combine(local, "pending.txt"))
        .ToDictionary(p => p, p => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))));
    var exe = Path.Combine(installDirectory, "Axes.exe");
    for (var pass = 0; pass < 2; pass++)
    {
        var setup = new ProcessStartInfo(Path.GetFullPath(args[pass])) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART",
            "/LOG=" + Path.Combine(root, pass + ".log") }) setup.ArgumentList.Add(argument);
        if (pass == 0)
        {
            // Even a partially failed installation may have replaced the current program files.
            restoreInstallation = installed;
            setup.ArgumentList.Add("/DIR=" + installDirectory);
            setup.ArgumentList.Add(startupSelected ? "/TASKS=startup" : "/TASKS=");
        }
        using var process = Process.Start(setup)!;
        await WaitForInstallerAsync(process);
        if (process.ExitCode != 0) throw new Exception("Installer failed.");
        if (pass == 1)
        {
            if (!running!.WaitForExit(5000)) throw new Exception("Upgrade did not stop the old app.");
            running.Dispose(); running = null;
            if (FileVersionInfo.GetVersionInfo(exe).FileVersion !=
                FileVersionInfo.GetVersionInfo(typeof(DesktopSettings).Assembly.Location).FileVersion)
                throw new Exception("Installer did not update the existing program directory.");
            using var updatedStartup = Registry.CurrentUser.OpenSubKey(startupKey);
            if ((updatedStartup?.GetValue("Axes") is string) != startupSelected)
                throw new Exception("Upgrade reset the startup preference.");
            restoreInstallation = false;
        }
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "--background", "--settings", settings }) start.ArgumentList.Add(argument);
        running = Process.Start(start)!;
        if (!running.WaitForInputIdle(10000)) throw new Exception("Installed app did not start.");
    }
    foreach (var (path, hash) in before)
        if (!File.Exists(path) || Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) != hash)
            throw new Exception("Upgrade modified retained data: " + Path.GetRelativePath(root, path));
    if (JsonSerializer.Serialize(DesktopSettings.Load(settings).Connections.Single()) != JsonSerializer.Serialize(profile) ||
        WindowsCredentials.Read(id) != secret ||
        File.ReadAllText(payload) != "unsent edit") throw new Exception("Upgrade lost configuration or credentials.");
    if (normalBefore is not null && !normalBefore.SequenceEqual(File.ReadAllBytes(DesktopSettings.Filename)))
        throw new Exception("Upgrade modified the normal desktop settings.");
    Console.WriteLine("PASS: older installation upgraded in place, retaining settings, credentials, startup choice and sync queue");
    using (var shutdown = Process.Start(new ProcessStartInfo(exe, "--shutdown") { UseShellExecute = false, CreateNoWindow = true })!)
        await shutdown.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(40));
    running!.Dispose(); running = null;
    server.FailPut = false;
    new DesktopSettings { PollIntervalSeconds = 37, Connections = [profile with { Enabled = true }] }.Save(settings);
    var resume = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
    foreach (var argument in new[] { "--background", "--settings", settings }) resume.ArgumentList.Add(argument);
    running = Process.Start(resume)!;
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
    while (server.Files.GetValueOrDefault("pending.txt")?.Content != "unsent edit")
        await Task.Delay(100, timeout.Token);
    // The PUT precedes committing the baseline. Allow the application to finish its pass before shutdown.
    await Task.Delay(1000);
    using (var shutdown = Process.Start(new ProcessStartInfo(exe, "--shutdown") { UseShellExecute = false, CreateNoWindow = true })!)
        await shutdown.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(40));
    using (var state = new SyncState(Path.Combine(stateDirectory, "state.db"), profile.Url + "\nupgrade", true))
        if (state.ReadPending().Count != 0) throw new Exception("Installed update did not finish the pending upload.");
    Console.WriteLine("PASS: installed update resumed the old pending upload using its retained credentials");
    Console.WriteLine("Upgrade logs: " + root);
}
finally
{
    try
    {
        if (running is not null)
        {
            using var shutdown = Process.Start(new ProcessStartInfo(Path.Combine(installDirectory, "Axes.exe"), "--shutdown")
                { UseShellExecute = false, CreateNoWindow = true });
            if (shutdown is not null) await shutdown.WaitForExitAsync();
            running.Dispose();
        }
    }
    finally
    {
        try
        {
            if (restoreInstallation)
            {
                var recovery = new ProcessStartInfo(Path.GetFullPath(args[1])) { UseShellExecute = false, CreateNoWindow = true };
                foreach (var argument in new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART",
                    "/DIR=" + installDirectory, startupSelected ? "/TASKS=startup" : "/TASKS=",
                    "/LOG=" + Path.Combine(root, "restore.log") }) recovery.ArgumentList.Add(argument);
                using var process = Process.Start(recovery)!;
                await WaitForInstallerAsync(process);
                if (process.ExitCode != 0 || FileVersionInfo.GetVersionInfo(Path.Combine(installDirectory, "Axes.exe")).FileVersion !=
                    FileVersionInfo.GetVersionInfo(typeof(DesktopSettings).Assembly.Location).FileVersion)
                    throw new Exception("Could not restore the current installation. Run the current installer before using Axes.");
                Console.WriteLine("PASS: restored the current installation after the failed upgrade check");
            }
        }
        finally { WindowsCredentials.Delete(id); }
        if (!installed && File.Exists(Path.Combine(installDirectory, "unins000.exe")))
        {
            using var remove = Process.Start(new ProcessStartInfo(Path.Combine(installDirectory, "unins000.exe"),
                "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART") { UseShellExecute = false, CreateNoWindow = true })!;
            await remove.WaitForExitAsync();
        }
    }
}

static async Task WaitForInstallerAsync(Process process)
{
    try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(3)); }
    catch (TimeoutException)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (process.HasExited) { }
        await process.WaitForExitAsync();
        throw;
    }
}
