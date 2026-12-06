using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Axes.Sync;
using Axes.Windows;
using Windows.Storage.Provider;
using Forms = System.Windows.Forms;

namespace Axes.Desktop;

public partial class MainWindow : Window
{
    private readonly string filename;
    private DesktopSettings settings;
    private readonly Dictionary<Guid, SyncSession> sessions = [];
    private readonly Forms.NotifyIcon tray;
    private readonly DispatcherTimer timer;
    private ConnectionProfile? selected;
    private bool exiting;
    private string? formError;

    public MainWindow(string filename)
    {
        InitializeComponent();
        this.filename = filename;
        settings = DesktopSettings.Load(filename);
        using var iconStream = System.Windows.Application.GetResourceStream(
            new Uri("pack://application:,,,/Assets/axes-tray.ico")).Stream;
        tray = new Forms.NotifyIcon
        {
            Text = "Axes",
            Icon = new System.Drawing.Icon(iconStream, Forms.SystemInformation.SmallIconSize),
            Visible = true
        };
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open Axes", null, (_, _) => { Show(); WindowState = WindowState.Normal; Activate(); });
        menu.Items.Add("Sync all servers", null, (_, _) =>
        {
            foreach (var session in sessions.Values)
                session.RequestSync();
        });
        menu.Items.Add("Exit", null, async (_, _) => await ExitAsync());
        ExitButton.Click += async (_, _) => await ExitAsync();
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => { Show(); WindowState = WindowState.Normal; Activate(); };
        Closing += (_, e) => { if (!exiting) { e.Cancel = true; Hide(); } };
        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => RefreshStatus();
        timer.Start();
        foreach (var profile in settings.Connections.Where(p => p.Enabled))
            sessions.Add(profile.Id, new SyncSession(profile, settings.PollIntervalSeconds));
        Servers.ItemsSource = settings.Connections;
        if (settings.Connections.Count > 0)
            Servers.SelectedIndex = 0;
        else
            AddServer(this, new RoutedEventArgs());
    }

    private void AddServer(object sender, RoutedEventArgs e)
    {
        selected = new ConnectionProfile();
        Servers.SelectedItem = null;
        ServerName.Text = "New server";
        ServerUrl.Text = "";
        Username.Text = "";
        Password.Clear();
        LocalFolder.Text = "";
        Exclusions.Text = "";
        ConnectionEnabled.IsChecked = true;
        formError = null;
        SettingsScroll.ScrollToTop();
        RefreshStatus();
    }

    private void SelectServer(object sender, SelectionChangedEventArgs e)
    {
        if (Servers.SelectedItem is not ConnectionProfile profile)
            return;
        selected = profile;
        ServerName.Text = profile.Name;
        ServerUrl.Text = profile.Url;
        Username.Text = profile.Username ?? "";
        Password.Clear();
        LocalFolder.Text = profile.LocalFolder;
        Exclusions.Text = string.Join(Environment.NewLine, profile.ExcludedPaths);
        formError = null;
        ConnectionEnabled.IsChecked = profile.Enabled;
        SettingsScroll.ScrollToTop();
        RefreshStatus();
    }

    private void BrowseFolder(object sender, RoutedEventArgs e)
    {
        using var picker = new Forms.FolderBrowserDialog { Description = "Choose the local synchronization folder" };
        if (Directory.Exists(LocalFolder.Text))
            picker.InitialDirectory = LocalFolder.Text;
        if (picker.ShowDialog() == Forms.DialogResult.OK)
            LocalFolder.Text = picker.SelectedPath;
    }

    private async void SaveServer(object sender, RoutedEventArgs e)
    {
        Guid? stagedCredential = null;
        try
        {
            IsEnabled = false;
            var url = new Uri(ServerUrl.Text.Trim());
            if (url.Scheme is not ("http" or "https") || url.UserInfo.Length != 0 ||
                url.Query.Length != 0 || url.Fragment.Length != 0)
                throw new ArgumentException(
                    "Enter an HTTP(S) WebDAV folder URL without a query or embedded credentials.");
            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(LocalFolder.Text.Trim()));
            var username = Username.Text.Trim();
            if (username.Length > 0 && url.Scheme != "https" && !url.IsLoopback)
                throw new ArgumentException("Password authentication requires an HTTPS WebDAV URL.");
            if (string.IsNullOrWhiteSpace(ServerName.Text))
                throw new ArgumentException("Enter a connection name.");
            foreach (var other in settings.Connections.Where(p => p.Id != selected!.Id))
            {
                var existing = Path.TrimEndingDirectorySeparator(Path.GetFullPath(other.LocalFolder));
                if (folder.Equals(existing, StringComparison.OrdinalIgnoreCase) ||
                    folder.StartsWith(existing + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                    existing.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Each server needs a separate, non-overlapping local folder.");
            }
            var updated = selected! with
            {
                Name = ServerName.Text.Trim(),
                Url = url.AbsoluteUri,
                LocalFolder = folder,
                Username = username.Length == 0 ? null : username,
                CredentialId = username.Length == 0 ? null : selected.CredentialId,
                UseCloudFiles = true,
                Enabled = ConnectionEnabled.IsChecked == true,
                ExcludedPaths = Exclusions.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries |
                    StringSplitOptions.TrimEntries)
            };
            var stateFilename = Path.Combine(folder, ".axes-sync", "state.db");
            if (File.Exists(stateFilename))
            {
                using var existingState = new SyncState(stateFilename,
                    url.AbsoluteUri.TrimEnd('/') + "/\n" + (updated.Username ?? ""), readOnly: true);
            }
            if (updated.Username is not null && Password.Password.Length > 0)
            {
                stagedCredential = Guid.NewGuid();
                WindowsCredentials.Save(stagedCredential.Value, updated.Username, Password.Password);
                updated = updated with { CredentialId = stagedCredential };
            }
            if (updated.Username is not null && WindowsCredentials.Read(updated.CredentialId ?? updated.Id) is null)
                throw new ArgumentException("Enter the password to save this connection.");
            var candidate = settings with { Connections = [.. settings.Connections] };
            var index = candidate.Connections.FindIndex(p => p.Id == updated.Id);
            if (index < 0)
                candidate.Connections.Add(updated);
            else
                candidate.Connections[index] = updated;
            candidate.Save(filename);
            stagedCredential = null;
            var oldCredential = selected.CredentialId ?? selected.Id;
            if (sessions.Remove(updated.Id, out var previous))
                await previous.DisposeAsync();
            settings = candidate;
            if (updated.Enabled)
                sessions.Add(updated.Id, new SyncSession(updated, settings.PollIntervalSeconds));
            Servers.ItemsSource = null;
            Servers.ItemsSource = settings.Connections;
            Servers.SelectedItem = updated;
            Password.Clear();
            Issue.Text = "";
            formError = null;
            if (updated.Username is null || oldCredential != (updated.CredentialId ?? updated.Id))
                WindowsCredentials.Delete(oldCredential);
        }
        catch (Exception error) { formError = Issue.Text = error.Message; }
        finally
        {
            if (stagedCredential is { } credential)
                try { WindowsCredentials.Delete(credential); }
                catch (Exception error) { formError = Issue.Text = error.Message; }
            IsEnabled = true;
        }
    }

    private async void RemoveConnection(object sender, RoutedEventArgs e)
    {
        if (selected is not { } profile || !settings.Connections.Any(p => p.Id == profile.Id))
            return;
        if (System.Windows.MessageBox.Show(this,
            $"Remove “{profile.Name}” from Axes?\n\n" +
            "Synchronization will stop and its Explorer entry will be removed.\n" +
            "Downloaded files and files on the server will be kept.\n" +
            "Online-only items will disappear locally and return when you reconnect.", "Remove connection",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        try
        {
            IsEnabled = false;
            if (sessions.Remove(profile.Id, out var session))
                await session.DisposeAsync();
            var stateDirectory = Path.Combine(profile.LocalFolder, ".axes-sync");
            using var folderLock = Directory.Exists(stateDirectory) ? new FileStream(
                Path.Combine(stateDirectory, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None) : null;
            if (File.Exists(Path.Combine(stateDirectory, "state.db")))
            {
                var recovery = Path.Combine(stateDirectory, "recovery", "removed-connection-" + Guid.NewGuid());
                Directory.CreateDirectory(recovery);
                // Unregistering removes online-only placeholders. Reconnecting must start with a fresh merge,
                // rather than propagating those missing placeholders as deletions. Retain the old queue and bytes.
                foreach (var name in new[] { "state.db", "state.db-wal", "state.db-shm" })
                    if (File.Exists(Path.Combine(stateDirectory, name)))
                        File.Move(Path.Combine(stateDirectory, name), Path.Combine(recovery, name));
                if (Directory.Exists(Path.Combine(stateDirectory, "transfers")))
                    Directory.Move(Path.Combine(stateDirectory, "transfers"), Path.Combine(recovery, "transfers"));
            }
            if (profile.UseCloudFiles)
            {
                var registrationId = "Axes!" + WindowsIdentity.GetCurrent().User!.Value + "!" + profile.Id;
                if (StorageProviderSyncRootManager.GetCurrentSyncRoots().Any(p => p.Id == registrationId))
                    StorageProviderSyncRootManager.Unregister(registrationId);
            }
            var candidate = settings with
            {
                Connections = settings.Connections.Where(p => p.Id != profile.Id).ToList()
            };
            candidate.Save(filename);
            settings = candidate;
            Servers.ItemsSource = null;
            Servers.ItemsSource = settings.Connections;
            if (settings.Connections.Count > 0)
                Servers.SelectedIndex = 0;
            else
                AddServer(this, new RoutedEventArgs());
            WindowsCredentials.Delete(profile.CredentialId ?? profile.Id);
        }
        catch (Exception error) { formError = Issue.Text = error.Message; }
        finally
        {
            IsEnabled = true;
            RefreshStatus();
        }
    }

    private void OpenFolder(object sender, RoutedEventArgs e)
    {
        if (selected is { } profile && Directory.Exists(profile.LocalFolder))
        {
            var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            start.ArgumentList.Add(profile.LocalFolder);
            Process.Start(start);
        }
    }

    private void SyncNow(object sender, RoutedEventArgs e)
    {
        if (selected is not null && sessions.TryGetValue(selected.Id, out var session))
            session.RequestSync();
    }

    private void PauseSync(object sender, RoutedEventArgs e)
    {
        if (selected is not null && sessions.TryGetValue(selected.Id, out var session))
        {
            session.Paused = !session.Paused;
            if (!session.Paused)
                session.RequestSync();
            RefreshStatus();
        }
    }

    private async void KeepLocal(object sender, RoutedEventArgs e)
    {
        if (selected is null || !sessions.TryGetValue(selected.Id, out var session) || session.Cloud is null)
            return;
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose a file to keep available locally",
            InitialDirectory = selected.LocalFolder
        };
        if (picker.ShowDialog(this) != true)
            return;
        try { await Task.Run(() => session.Cloud.KeepLocal(picker.FileName)); }
        catch (Exception error) { formError = Issue.Text = error.Message; }
    }

    private async void FreeSpace(object sender, RoutedEventArgs e)
    {
        if (selected is null || !sessions.TryGetValue(selected.Id, out var session) || session.Cloud is null)
            return;
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose a synchronized file to free local space",
            InitialDirectory = selected.LocalFolder
        };
        if (picker.ShowDialog(this) != true)
            return;
        try { await Task.Run(() => session.Cloud.FreeSpace(picker.FileName)); }
        catch (Exception error) { formError = Issue.Text = error.Message; }
    }

    private void RefreshStatus()
    {
        if (selected is null)
            return;
        RemoveConnectionButton.IsEnabled = settings.Connections.Any(p => p.Id == selected.Id);
        tray.Text = $"Axes — Connections: {sessions.Count}; errors: " +
            sessions.Values.Count(s => s.Status.Error is not null || s.Status.Result?.Failed > 0);
        sessions.TryGetValue(selected.Id, out var session);
        var status = session?.Status;
        SyncButton.IsEnabled = PauseButton.IsEnabled = session is not null && status?.Phase != "Cannot start";
        KeepLocalButton.IsEnabled = FreeSpaceButton.IsEnabled = session?.Cloud is not null &&
            status?.Phase is not ("Starting" or "Cannot start");
        OpenFolderButton.IsEnabled = Directory.Exists(selected.LocalFolder);
        PauseButton.Content = session?.Paused == true ? "Resume" : "Pause";
        if (session is null)
        {
            var saved = settings.Connections.Any(p => p.Id == selected.Id);
            Phase.Text = saved ? "Disconnected" : "New connection";
            Details.Text = saved ? "Enable synchronization and save to connect." :
                "Choose a WebDAV folder and a local folder, then save.";
            Issue.Text = formError ?? "";
            Activity.Text = "";
            return;
        }
        Phase.Text = session.Paused ? "Paused" : status!.Phase;
        var result = status!.Result;
        Details.Text = $"Last sync: {status.LastSync?.ToLocalTime().ToString("HH:mm:ss") ?? "—"}   ·   " +
            $"Pending: {status.Pending}\n" + (result is null ? "" :
            $"Uploaded {result.Uploaded}   Downloaded {result.Downloaded}   Deleted {result.Deleted}   " +
            $"Conflicts {result.Conflicts}");
        Issue.Text = formError ?? status.Error ?? "";
        Activity.Text = string.Join(Environment.NewLine, session.Messages.TakeLast(25));
    }

    private async Task ExitAsync()
    {
        if (exiting)
            return;
        exiting = true;
        timer.Stop();
        tray.Visible = false;
        try
        {
            foreach (var session in sessions.Values)
                await session.DisposeAsync();
        }
        finally
        {
            sessions.Clear();
            tray.Icon?.Dispose();
            tray.Dispose();
            System.Windows.Application.Current.Shutdown();
        }
    }
}
