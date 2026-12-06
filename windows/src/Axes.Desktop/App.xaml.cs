using System.Diagnostics;
using System.IO;
using Axes.Windows;

namespace Axes.Desktop;

public partial class App : System.Windows.Application
{
    private Mutex? instance;
    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        base.OnStartup(e);
        var settingsIndex = Array.IndexOf(e.Args, "--settings");
        var settings = settingsIndex >= 0 ? Path.GetFullPath(e.Args[settingsIndex + 1]) : DesktopSettings.Filename;
        if (e.Args.Contains("--shutdown") || e.Args.Contains("--uninstall"))
        {
            using var current = Process.GetCurrentProcess();
            var running = Process.GetProcessesByName("Axes").Where(p => p.Id != current.Id &&
                p.SessionId == current.SessionId).ToArray();
            try
            {
                if (running.Length > 0)
                {
                    if (!EventWaitHandle.TryOpenExisting("Local\\Axes.Shutdown", out var signal))
                        throw new InvalidOperationException("Exit Axes from its tray menu before continuing.");
                    using (signal)
                        signal.Set();
                    foreach (var process in running)
                        if (!process.WaitForExit(30_000))
                            throw new TimeoutException("Axes did not finish shutting down within 30 seconds.");
                }
                if (e.Args.Contains("--uninstall"))
                    foreach (var profile in DesktopSettings.Load(settings).Connections.Where(p => p.UseCloudFiles))
                        profile.DetachLocalFolder();
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                Shutdown(1);
                return;
            }
            finally
            {
                foreach (var process in running)
                    process.Dispose();
            }
            Shutdown();
            return;
        }
        instance = new Mutex(true, "Local\\Axes", out var created);
        if (!created)
        {
            instance.Dispose();
            instance = null;
            System.Windows.MessageBox.Show("Axes is already running. Open it from the notification area.",
                "Axes");
            Shutdown();
            return;
        }
        MainWindow = new MainWindow(settings);
        if (!e.Args.Contains("--background"))
            MainWindow.Show();
    }

    protected override void OnExit(System.Windows.ExitEventArgs e)
    {
        if (instance is not null)
        {
            instance.ReleaseMutex();
            instance.Dispose();
        }
        base.OnExit(e);
    }
}
