using System.IO;

namespace Axes.Desktop;

public partial class App : System.Windows.Application
{
    private Mutex? instance;
    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        base.OnStartup(e);
        instance = new Mutex(true, "Local\\Axes", out var created);
        if (!created)
        {
            System.Windows.MessageBox.Show("Axes is already running. Open it from the notification area.",
                "Axes");
            Shutdown();
            return;
        }
        var settings = e.Args.Length == 2 && e.Args[0] == "--settings" ?
            Path.GetFullPath(e.Args[1]) : Axes.Windows.DesktopSettings.Filename;
        MainWindow = new MainWindow(settings);
        MainWindow.Show();
    }

    protected override void OnExit(System.Windows.ExitEventArgs e)
    {
        instance?.Dispose();
        base.OnExit(e);
    }
}
