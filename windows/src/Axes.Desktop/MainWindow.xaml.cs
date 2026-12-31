using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Axes.Sync;
using Axes.Windows;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;
using System.Runtime.InteropServices;

namespace Axes.Desktop;

public partial class MainWindow : Window
{
    private readonly string filename;
    private DesktopSettings settings;
    private readonly TransferPolicy transfers;
    private readonly Dictionary<Guid, SyncSession> sessions = [];
    private readonly Forms.NotifyIcon tray;
    private readonly Dictionary<string, Drawing.Icon> icons = [];

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
    private readonly DispatcherTimer timer;
    private readonly EventWaitHandle shutdownSignal;
    private readonly RegisteredWaitHandle shutdownWait;
    private ConnectionProfile? selected;
    private bool exiting;
    private string? formError;

    public MainWindow(string filename)
    {
        InitializeComponent();
        this.filename = filename;
        settings = DesktopSettings.Load(filename);
        transfers = new TransferPolicy(settings.MaximumTransfers, settings.MinimumFreeBytes, settings.MaximumSnapshotBytes);
        using var iconStream = System.Windows.Application.GetResourceStream(
            new Uri("pack://application:,,,/Assets/axes-tray.ico")).Stream;
        var size = Forms.SystemInformation.SmallIconSize;
        icons["Ready"] = new Drawing.Icon(iconStream, size);
        foreach (var (state, color) in new[] { ("Checking", 0x426480), ("Syncing", 0x006EDC),
            ("Paused", 0x85530A), ("Error", 0xC82333) })
        {
            using var bitmap = new Drawing.Bitmap(size.Width, size.Height);
            using var graphics = Drawing.Graphics.FromImage(bitmap);
            graphics.DrawIcon(icons["Ready"], new Drawing.Rectangle(Drawing.Point.Empty, size));
            graphics.ScaleTransform(size.Width / 16f, size.Height / 16f);
            graphics.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var brush = new Drawing.SolidBrush(Drawing.Color.FromArgb(color | unchecked((int)0xFF000000)));
            graphics.FillEllipse(Drawing.Brushes.White, 5, 5, 11, 11);
            graphics.FillEllipse(brush, 6, 6, 10, 10);
            using var pen = new Drawing.Pen(Drawing.Color.White, 1.5f);
            switch (state)
            {
                case "Error":
                    graphics.DrawLine(pen, 11, 7.5f, 11, 11.5f);
                    graphics.FillEllipse(Drawing.Brushes.White, 10, 12.5f, 2, 2);
                    break;
                case "Paused":
                    graphics.DrawLine(pen, 9.5f, 8.5f, 9.5f, 13.5f);
                    graphics.DrawLine(pen, 12.5f, 8.5f, 12.5f, 13.5f);
                    break;
                case "Syncing":
                    graphics.DrawArc(pen, 8.25f, 8.25f, 5.5f, 5.5f, 15, 275);
                    graphics.FillPolygon(Drawing.Brushes.White,
                        new Drawing.PointF[] { new(11, 7), new(14.5f, 9.5f), new(10.5f, 10.5f) });
                    break;
                case "Checking":
                    graphics.DrawEllipse(pen, 8.5f, 8.5f, 4, 4);
                    graphics.DrawLine(pen, 12, 12, 14, 14);
                    break;
            }
            var handle = bitmap.GetHicon();
            try { icons[state] = (Drawing.Icon)Drawing.Icon.FromHandle(handle).Clone(); }
            finally { DestroyIcon(handle); }
        }
        tray = new Forms.NotifyIcon
        {
            Text = "Axes",
            Icon = icons["Ready"],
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
        tray.MouseClick += (_, e) =>
        {
            if (e.Button != Forms.MouseButtons.Left)
                return;
            if (IsVisible && WindowState != WindowState.Minimized)
                Hide();
            else
            {
                Show();
                if (WindowState == WindowState.Minimized)
                    WindowState = WindowState.Normal;
                Activate();
            }
        };
        Closing += (_, e) => { if (!exiting) { e.Cancel = true; Hide(); } };
        timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) => RefreshStatus();
        timer.Start();
        shutdownSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\Axes.Shutdown");
        shutdownWait = ThreadPool.RegisterWaitForSingleObject(shutdownSignal,
            (_, _) => Dispatcher.InvokeAsync(ExitAsync), null, Timeout.Infinite, executeOnlyOnce: true);
        foreach (var profile in settings.Connections.Where(p => p.Enabled))
            sessions.Add(profile.Id, new SyncSession(profile, settings.PollIntervalSeconds, transfers));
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
        VerifyUploads.IsChecked = true;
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
        VerifyUploads.IsChecked = profile.VerifyUploads;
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
            if (username.Length > 0 && Password.Password.Length == 0 && !selected!.CanReusePassword(url, username))
                throw new ArgumentException("Enter a password for this server and username.");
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
                VerifyUploads = VerifyUploads.IsChecked == true,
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
                sessions.Add(updated.Id, new SyncSession(updated, settings.PollIntervalSeconds, transfers));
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
            profile.DetachLocalFolder();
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

    private void ReviewDeletions(object sender, RoutedEventArgs e)
    {
        if (selected is null || !sessions.TryGetValue(selected.Id, out var session) || session.Status.Deletions is not { Length: > 0 } review)
            return;
        var local = review.Count(p => p.Side == "local");
        var message = $"Delete {local} local items and {review.Length - local} server items?\n\n" +
            string.Join("\n", review.Take(12).Select(p => $"{p.Side}: {p.Path}")) +
            (review.Length > 12 ? $"\n… and {review.Length - 12} more" : "") +
            "\n\nOther synchronization can continue while these deletions wait.";
        if (System.Windows.MessageBox.Show(this, message, "Review planned deletions", MessageBoxButton.YesNo,
            MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
            session.ApproveDeletions(review);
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
        var states = sessions.ToDictionary(p => p.Key, p => p.Value.Status);
        var errors = states.Values.Count(s => s.Error is not null);
        var pending = states.Values.Sum(s => s.Pending);
        var paused = sessions.Values.Count(s => s.Paused);
        var active = states.Values.FirstOrDefault(s => s.Transfer is not null);
        var checking = states.Values.Any(s => s.Phase == "Checking for changes");
        var badge = errors > 0 ? "Error" : active is not null ? "Syncing" :
            paused > 0 && paused == states.Count ? "Paused" : pending > 0 ? "Syncing" : checking ? "Checking" : "Ready";
        var description = active is not null ? active.Phase : states.Count == 0 ? "No active connections" :
            badge == "Ready" ? "Up to date" : badge == "Error" ? "Needs attention" : badge;
        var tip = $"Axes — {description} · {pending} pending · {paused} paused · {errors} errors";
        if (tray.Icon != icons[badge])
            tray.Icon = icons[badge];
        if (tray.Text != tip)
            tray.Text = tip;
        sessions.TryGetValue(selected.Id, out var session);
        var status = states.GetValueOrDefault(selected.Id);
        ReviewDeletionsButton.Visibility = status?.Deletions?.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var transfer = status?.Transfer;
        TransferPath.Visibility = TransferBar.Visibility = transfer is null ? Visibility.Collapsed : Visibility.Visible;
        if (transfer is null)
            TransferSize.Text = "";
        else
        {
            var bytes = transfer.Bytes;
            TransferPath.Text = transfer.Path;
            TransferBar.IsIndeterminate = transfer.Total is null;
            TransferBar.Value = transfer.Total is > 0 ? 100.0 * bytes / transfer.Total.Value : 0;
            TransferSize.Text = transfer.Total is { } total ?
                $"{FormatSize(bytes)} of {FormatSize(total)}   ·   {TransferBar.Value:0}%" : FormatSize(bytes);
        }
        if (status is { UploadBytesPerSecond: var speed } && (speed > 0 || transfer?.Action == "Uploading"))
            TransferSize.Text += (TransferSize.Text.Length == 0 ? "" : "   ·   ") +
                (speed >= 1048576 ? $"↑ {speed / 1048576:0} MB/s" : $"↑ {speed / 1024:0} KB/s");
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
        Phase.Text = session.Paused && transfer is null && status!.Phase != "Checking for changes" ?
            "Paused" : status!.Phase;
        var result = status!.Result;
        Details.Text = $"Last sync: {status.LastSync?.ToLocalTime().ToString("HH:mm:ss") ?? "—"}   ·   " +
            $"Pending: {status.Pending}\n" + (result is null ? "" :
            $"Uploaded {result.Uploaded}   Downloaded {result.Downloaded}   Deleted {result.Deleted}   " +
            $"Conflicts {result.Conflicts}");
        Issue.Text = formError ?? status.Error ?? "";
        Activity.Text = string.Join(Environment.NewLine, session.Messages.TakeLast(25));
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1048576 => $"{bytes / 1024d:0.#} KB",
        < 1073741824 => $"{bytes / 1048576d:0.#} MB",
        _ => $"{bytes / 1073741824d:0.##} GB"
    };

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
            tray.Dispose();
            foreach (var icon in icons.Values)
                icon.Dispose();
            shutdownWait.Unregister(null);
            shutdownSignal.Dispose();
            System.Windows.Application.Current.Shutdown();
        }
    }
}
