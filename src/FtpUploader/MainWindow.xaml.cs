using Microsoft.Data.Sqlite;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Windows.Input;
using System.ServiceProcess;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace FtpUploader;

public partial class MainWindow : Window
{
    void ShowUserGuide(object sender, ExecutedRoutedEventArgs e) { UserGuideTab.IsSelected = true; e.Handled = true; }
    readonly ConfigStore store;
    readonly ActivityLog log;
    Configuration config = new();
    readonly List<Action> profileReaders = [], connectionReaders = [];
    readonly ObservableCollection<ActivityLogEntry> activityRows = [];
    CancellationTokenSource? stop;
    Task? running;
    bool closing;
    bool startingStandalone, stoppingStandalone, serviceBusy;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(3) };
    public MainWindow(ConfigStore store, ActivityLog log)
    {
        this.store = store; this.log = log;
        InitializeComponent();
        ActivityGrid.ItemsSource = activityRows;
        DataPathText.Text = "Data: " + store.DirectoryPath + " • Stop the engine before changing configuration.";
        LoadConfiguration(); log.Written += OnLog;
        timer.Tick += (_, _) => UpdateStatus(); timer.Start(); Closing += OnClosing; UpdateStatus(); Guard(RefreshLogs);
    }
    void OnLog(string line) => Dispatcher.BeginInvoke(() =>
    {
        if (closing) return;
        var row = ActivityLogEntry.Parse(line); activityRows.Add(row);
        while (activityRows.Count > 1000) activityRows.RemoveAt(0);
        ActivityGrid.ScrollIntoView(row);
    });
    void Guard(Action action)
    {
        try { action(); }
        catch (Exception e) { MessageBox.Show(this, e.Message, ProductIdentity.DisplayName, MessageBoxButton.OK, MessageBoxImage.Error); }
    }
    async Task GuardAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception e) { MessageBox.Show(this, e.Message, ProductIdentity.DisplayName, MessageBoxButton.OK, MessageBoxImage.Error); }
    }
    void LoadConfiguration()
    {
        profileReaders.Clear(); connectionReaders.Clear(); config = store.Load();
        ProfileList.ItemsSource = config.Profiles; ConnectionList.ItemsSource = config.Connections;
        ProfileList.SelectedIndex = config.Profiles.Count > 0 ? 0 : -1;
        ConnectionList.SelectedIndex = config.Connections.Count > 0 ? 0 : -1;
        RenderProfile(); RenderConnection();
    }
    void ReadForms() { foreach (var read in profileReaders.Concat(connectionReaders)) read(); }
    void Save()
    {
        ReadForms(); store.Save(config); log.Write("Information", "Configuration saved.");
        ProfileList.Items.Refresh(); ConnectionList.Items.Refresh();
    }
    async void SaveClick(object sender, RoutedEventArgs e) => await GuardAsync(async () =>
    {
        ReadForms();
        foreach (var connection in config.Connections.Where(c => c.Protocol == TransferProtocol.Sftp && string.IsNullOrWhiteSpace(c.SshHostKey)))
            if (!await EnsureHostKey(connection)) return;
        Save();
    });
    void ReloadClick(object sender, RoutedEventArgs e) => Guard(LoadConfiguration);
    void AddProfileClick(object sender, RoutedEventArgs e) => Guard(() =>
    {
        ReadForms(); var p = new Profile { ConnectionId = config.Connections.FirstOrDefault()?.Id ?? "" };
        config.Profiles.Add(p); ProfileList.Items.Refresh(); ProfileList.SelectedItem = p;
    });
    void RemoveProfileClick(object sender, RoutedEventArgs e) => Guard(() =>
    {
        if (ProfileList.SelectedItem is Profile p) { profileReaders.Clear(); config.Profiles.Remove(p); ProfileList.Items.Refresh(); RenderProfile(); }
    });
    void AddConnectionClick(object sender, RoutedEventArgs e) => Guard(() =>
    {
        ReadForms(); var c = new Connection(); config.Connections.Add(c); ConnectionList.Items.Refresh(); ConnectionList.SelectedItem = c;
    });
    void RemoveConnectionClick(object sender, RoutedEventArgs e) => Guard(() =>
    {
        if (ConnectionList.SelectedItem is not Connection c) return;
        if (config.Profiles.Any(p => p.ConnectionId == c.Id)) throw new InvalidOperationException("This connection is used by a profile.");
        connectionReaders.Clear(); config.Connections.Remove(c); ConnectionList.Items.Refresh(); RenderConnection();
    });
    void ProfileSelectionChanged(object sender, SelectionChangedEventArgs e) => Guard(() => { foreach (var read in profileReaders) read(); RenderProfile(); });
    void ConnectionSelectionChanged(object sender, SelectionChangedEventArgs e) => Guard(() => { foreach (var read in connectionReaders) read(); RenderConnection(); });
    static void Field(Panel panel, List<Action> readers, object model, string property, string label, string? hint = null,
        Func<TextBox, Task>? browse = null)
    {
        var info = model.GetType().GetProperty(property)!;
        panel.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 9, 0, 4) });
        if (info.PropertyType == typeof(bool))
        {
            var control = new CheckBox { IsChecked = (bool)info.GetValue(model)! };
            panel.Children.Add(control); readers.Add(() => info.SetValue(model, control.IsChecked == true));
        }
        else if (info.PropertyType.IsEnum)
        {
            var control = new ComboBox { ItemsSource = Enum.GetValues(info.PropertyType), SelectedItem = info.GetValue(model) };
            panel.Children.Add(control); readers.Add(() => info.SetValue(model, control.SelectedItem));
        }
        else
        {
            var control = new TextBox { Text = info.GetValue(model)?.ToString() ?? "" };
            if (browse == null) panel.Children.Add(control);
            else
            {
                var row = new DockPanel();
                var button = new Button { Content = "Browse…", Margin = new Thickness(8, 0, 0, 0), ToolTip = "Browse " + label.ToLowerInvariant() };
                DockPanel.SetDock(button, Dock.Right); row.Children.Add(button); row.Children.Add(control);
                button.Click += async (_, _) => await browse(control);
                panel.Children.Add(row);
            }
            readers.Add(() =>
            {
                if (info.PropertyType == typeof(int))
                {
                    if (!int.TryParse(control.Text, out var n)) throw new InvalidOperationException($"{label} must be a whole number.");
                    info.SetValue(model, n);
                }
                else info.SetValue(model, control.Text.Trim());
            });
        }
        if (hint != null) panel.Children.Add(new TextBlock { Text = hint, TextWrapping = TextWrapping.Wrap, Foreground = System.Windows.Media.Brushes.SlateGray, Margin = new Thickness(0, 3, 0, 0) });
    }
    void FolderField(Profile profile, string property, string label, string hint, Func<bool> isRemote)
    {
        Field(ProfileForm, profileReaders, profile, property, label, hint, box => GuardAsync(async () =>
        {
            ReadForms();
            if (!isRemote())
            {
                var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Select " + label.ToLowerInvariant(), Multiselect = false };
                if (Directory.Exists(box.Text)) dialog.InitialDirectory = box.Text;
                if (dialog.ShowDialog(this) == true) box.Text = dialog.FolderName;
                return;
            }
            var connection = config.Connections.SingleOrDefault(c => c.Id == profile.ConnectionId)
                ?? throw new InvalidOperationException("Select a server connection before browsing remote folders.");
            if (!await EnsureHostKey(connection)) return;
            var browser = new RemoteFolderBrowser(connection, box.Text) { Owner = this };
            if (browser.ShowDialog() == true) box.Text = browser.SelectedPath;
        }));
    }
    void RenderProfile()
    {
        ProfileForm.Children.Clear(); profileReaders.Clear();
        if (ProfileList.SelectedItem is not Profile p) return;
        void F(string property, string label, string? hint = null) => Field(ProfileForm, profileReaders, p, property, label, hint);
        F("Name", "Profile name"); F("Enabled", "Enabled"); F("Direction", "Transfer direction");
        ProfileForm.Children.Add(new TextBlock { Text = "Server connection", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 9, 0, 4) });
        var connections = new ComboBox { ItemsSource = config.Connections.ToArray(), SelectedItem = config.Connections.FirstOrDefault(c => c.Id == p.ConnectionId) };
        ProfileForm.Children.Add(connections); profileReaders.Add(() => p.ConnectionId = (connections.SelectedItem as Connection)?.Id ?? "");
        FolderField(p, "LocalFolder", "Local folder", @"Use an absolute path or UNC share, e.g. \\server\share\inbox.", () => false);
        FolderField(p, "RemoteFolder", "Remote folder", "Browse folders on the selected server, or enter an absolute path such as /incoming.", () => true);
        F("Include", "Include filenames", "Separate patterns with semicolons, e.g. *.csv;*.xml. Default: *.");
        F("Exclude", "Exclude filenames", "Separate patterns with semicolons, e.g. *.tmp;~*.");
        F("Subfolders", "Process subfolders"); F("PreserveStructure", "Preserve subfolder structure", "Disable to flatten all files into the destination folder.");
        F("Readiness", "File readiness", "Stable checks size and modification time. Exclusive adds an exclusive local read check. Flag requires filename + suffix.");
        F("FlagSuffix", "Flag file suffix"); F("StableSeconds", "Stability interval (seconds)");
        F("PollSeconds", "Polling interval (seconds)", "Filesystem events also trigger local scans. Stability checks may run sooner.");
        F("Collision", "Existing destination file"); F("AfterSuccess", "Source after successful transfer");
        FolderField(p, "ArchiveFolder", "Source archive folder", "Local for uploads; remote for downloads. Must be outside the source tree.", () => p.Direction == Direction.Download);
        F("StrictRemoteHash", "Strict download content checks", "If the server has no SHA-256 support, download again to detect same-size, same-time content changes.");
        F("RetrySeconds", "Initial retry delay (seconds)"); F("FailureThreshold", "Attempts before Windows Event Log alert");
    }
    void RenderConnection()
    {
        ConnectionForm.Children.Clear(); connectionReaders.Clear();
        if (ConnectionList.SelectedItem is not Connection c) return;
        void F(string property, string label, string? hint = null) => Field(ConnectionForm, connectionReaders, c, property, label, hint);
        F("Name", "Connection name"); F("Protocol", "Protocol"); F("Host", "Hostname");
        F("Port", "Port", "Typical ports: FTP / explicit FTPS 21; implicit FTPS 990; SFTP 22."); F("Username", "Username");
        ConnectionForm.Children.Add(new TextBlock { Text = "Password (blank keeps saved password)", Margin = new Thickness(0, 9, 0, 4), FontWeight = FontWeights.SemiBold });
        var password = new PasswordBox { Padding = new Thickness(7, 5, 7, 5) }; ConnectionForm.Children.Add(password);
        connectionReaders.Add(() => { if (password.Password.Length > 0) { c.SetPassword(password.Password); password.Clear(); } });
        F("SshHostKey", "Accepted SSH host key fingerprint", "Test connection retrieves the server key and asks you to accept it. Save configuration to remember your choice.");
        F("TlsCertificate", "TLS certificate fingerprint (optional)", "Leave blank for standard certificate validation. Set a verified fingerprint for a private/self-signed certificate.");
    }
    async void StartClick(object sender, RoutedEventArgs e) => await GuardAsync(async () =>
    {
        if (startingStandalone || stoppingStandalone || serviceBusy || running is { IsCompleted: false }) return;
        startingStandalone = true; UpdateStatus();
        try
        {
            ReadForms(); if (!await EnsureEnabledHostKeys()) return;
            Save(); var lease = new EngineLease(store.DirectoryPath);
            stop = new CancellationTokenSource(); var token = stop.Token;
            running = Task.Run(async () => { using (lease) await new TransferEngine(store, log).RunAsync(token); });
            startingStandalone = false; UpdateStatus();
            try { await running; } catch (OperationCanceledException) { }
            finally { stop.Dispose(); stop = null; }
        }
        finally { startingStandalone = false; UpdateStatus(); }
    });
    async void StopClick(object sender, RoutedEventArgs e) => await GuardAsync(StopEngine);
    async Task StopEngine()
    {
        if (running is not { IsCompleted: false }) return;
        if (stoppingStandalone) { try { await running; } catch (OperationCanceledException) { } return; }
        stoppingStandalone = true; UpdateStatus();
        try { stop?.Cancel(); try { await running; } catch (OperationCanceledException) { } }
        finally { stoppingStandalone = false; UpdateStatus(); }
    }
    async void StartServiceClick(object sender, RoutedEventArgs e) => await GuardAsync(() => ServiceAction(true));
    async void StopServiceClick(object sender, RoutedEventArgs e) => await GuardAsync(() => ServiceAction(false));
    async Task ServiceAction(bool start)
    {
        if (serviceBusy || startingStandalone || stoppingStandalone || running is { IsCompleted: false }) return;
        serviceBusy = true; UpdateStatus();
        try
        {
            if (start) { ReadForms(); if (!await EnsureEnabledHostKeys()) return; Save(); }
            await Task.Run(() =>
            {
                using var controller = new ServiceController(ProductIdentity.RegisteredServiceName);
                if (start) { controller.Start(); controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30)); }
                else { controller.Stop(); controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(90)); }
            });
        }
        finally { serviceBusy = false; UpdateStatus(); }
    }
    void UpdateStatus()
    {
        ServiceControllerStatus? serviceStatus = null;
        var canStopService = false;
        try { using var c = new ServiceController(ProductIdentity.RegisteredServiceName); serviceStatus = c.Status; canStopService = c.CanStop; }
        catch { serviceStatus = null; }
        var standaloneRunning = running is { IsCompleted: false };
        bool engineInUse;
        try { engineInUse = EngineLease.IsRunning(store.DirectoryPath); }
        catch { engineInUse = true; }
        var controls = RunControlState.From(standaloneRunning, engineInUse, serviceStatus, canStopService, startingStandalone, stoppingStandalone, serviceBusy);
        RunStandaloneButton.IsEnabled = controls.RunStandalone; StopStandaloneButton.IsEnabled = controls.StopStandalone;
        StartServiceButton.IsEnabled = controls.StartService; StopServiceButton.IsEnabled = controls.StopService;
        ClearProfileRecordsButton.IsEnabled = ProfileList.SelectedItem is Profile { Direction: Direction.Upload }
            && !engineInUse && !standaloneRunning && !startingStandalone && !stoppingStandalone && !serviceBusy;
        ClearProfileRecordsButton.ToolTip = "Stop the engine, then clear only the selected upload profile's transfer records so its source files can be discovered again.";
        StartServiceButton.ToolTip = serviceStatus == null ? "Windows service is not installed or cannot be accessed." : "Start the Windows service.";
        StopServiceButton.ToolTip = serviceStatus == null ? "Windows service is not installed or cannot be accessed." : "Stop the Windows service.";
        StopStandaloneButton.ToolTip = standaloneRunning ? "Stop this window's standalone engine." : "No standalone engine is running in this window.";
        var engine = startingStandalone ? "starting" : stoppingStandalone ? "stopping" : engineInUse ? "running" : "stopped";
        StatusText.Text = $"Engine: {engine}  •  Windows service: {serviceStatus?.ToString() ?? "not installed or inaccessible"}";
    }
    async void TestConnectionClick(object sender, RoutedEventArgs e) => await GuardAsync(async () =>
    {
        ReadForms(); if (ConnectionList.SelectedItem is not Connection c) return;
        if (!await EnsureHostKey(c)) return;
        try { await Task.Run(() => { using var remote = new WinScpRemote(c); }); }
        catch (Exception error) { throw new InvalidOperationException(TransferEngine.SafeError(error, c)); }
        MessageBox.Show(this, "Connection successful.", ProductIdentity.DisplayName);
    });
    async void TestFoldersClick(object sender, RoutedEventArgs e) => await GuardAsync(async () =>
    {
        ReadForms(); if (ProfileList.SelectedItem is not Profile p) return;
        var c = config.Connections.Single(x => x.Id == p.ConnectionId);
        if (!await EnsureHostKey(c)) return;
        await Task.Run(() =>
        {
            if (!Directory.Exists(p.LocalFolder)) throw new DirectoryNotFoundException(p.LocalFolder);
            if (p.Direction == Direction.Upload) { using var files = Directory.EnumerateFiles(p.LocalFolder).GetEnumerator(); files.MoveNext(); }
            else
            {
                var probe = Path.Combine(p.LocalFolder, Guid.NewGuid() + ".ftp-uploader-part");
                try { File.WriteAllText(probe, "access test"); } finally { File.Delete(probe); }
            }
            try { using var remote = new WinScpRemote(c); _ = remote.List(p.RemoteFolder, false).Take(1).ToArray(); }
            catch (Exception error) { throw new InvalidOperationException(TransferEngine.SafeError(error, c)); }
        });
        MessageBox.Show(this, "Folder access succeeded under the current Windows user. The service account must have its own access.", ProductIdentity.DisplayName);
    });
    async Task<bool> EnsureEnabledHostKeys()
    {
        foreach (var c in config.Connections.Where(c => config.Profiles.Any(p => p.Enabled && p.ConnectionId == c.Id)))
            if (!await EnsureHostKey(c)) return false;
        return true;
    }
    async Task<bool> EnsureHostKey(Connection connection)
    {
        if (connection.Protocol != TransferProtocol.Sftp) return true;
        IsEnabled = false;
        try
        {
            var accepted = await HostKeyTrust.EnsureAsync(connection, (previous, fingerprint) =>
            {
                var changed = !string.IsNullOrWhiteSpace(previous);
                var message = $"Server: {connection.Host}:{connection.Port}\n\n" +
                    (changed ? $"The SSH host key has changed.\n\nPreviously accepted:\n{previous}\n\n" : "This server's SSH host key has not been accepted.\n\n") +
                    $"Presented SHA-256 fingerprint:\n{fingerprint}\n\nVerify this fingerprint with your server administrator. Accept this key and continue?\n\nSave configuration to remember the accepted key.";
                return MessageBox.Show(this, message, changed ? "SSH host key changed" : "Accept SSH host key",
                    MessageBoxButton.YesNo, changed ? MessageBoxImage.Warning : MessageBoxImage.Question,
                    MessageBoxResult.No) == MessageBoxResult.Yes;
            });
            if (ConnectionList.SelectedItem == connection) RenderConnection();
            return accepted;
        }
        catch (Exception error) { throw new InvalidOperationException(TransferEngine.SafeError(error, connection)); }
        finally { if (!closing) IsEnabled = true; }
    }
    void RetryClick(object sender, RoutedEventArgs e) => Guard(() => { using var state = new StateStore(store.DirectoryPath); state.RetryAll(); });
    void ClearProfileRecordsClick(object sender, RoutedEventArgs e) => Guard(() =>
    {
        if (ProfileList.SelectedItem is not Profile selected) return;
        var profile = store.Load().Profiles.SingleOrDefault(p => p.Id == selected.Id)
            ?? throw new InvalidOperationException("Save this profile before clearing its records.");
        if (profile.Direction != Direction.Upload) throw new InvalidOperationException("Only upload profiles can be reset.");
        if (EngineLease.IsRunning(store.DirectoryPath)) throw new InvalidOperationException("Stop the engine before clearing upload records.");
        var message = $"Clear all transfer records for upload profile '{profile.Name}'?\n\n" +
            "This also forgets pending transfers and unfinished cleanup for this profile. Local files, remote files, configuration, and other profiles' records are retained.\n\n" +
            $"On the next run, matching files still in the source folder can be uploaded again. Existing remote files follow this profile's collision policy: {profile.Collision}. " +
            "Use Overwrite or Rename if a destination file already exists. Archived or deleted source files must be restored to the monitored folder to upload again.";
        if (MessageBox.Show(this, message, "Clear upload records", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        using var state = new StateStore(store.DirectoryPath);
        var count = state.ClearUploadProfile(profile);
        log.Write("Information", $"Operator cleared {count} transfer records for upload profile {profile.Id}.", profile.Name);
        RefreshHistory();
        MessageBox.Show(this, $"Cleared {count} records. Start the engine to rediscover the profile's source files.", ProductIdentity.DisplayName);
    });
    void AbandonClick(object sender, RoutedEventArgs e) => Guard(() =>
    {
        if (ProfileList.SelectedItem is not Profile p) return;
        if (MessageBox.Show(this, "Abandon unfinished work for this profile? Source files are retained. Completed destination files and temporary files are left in place. That source revision stays ignored; changed files may queue again.", "Abandon pending work", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        using var lease = new EngineLease(store.DirectoryPath); using var state = new StateStore(store.DirectoryPath); state.Abandon(p.Id);
        log.Write("Information", "Unfinished work abandoned by operator.", p.Name);
    });
    void RefreshHistoryClick(object sender, RoutedEventArgs e) => Guard(RefreshHistory);
    void HistorySearchChanged(object sender, TextChangedEventArgs e) { if (HistoryGrid != null) Guard(RefreshHistory); }
    void RefreshHistory()
    {
        using var state = new StateStore(store.DirectoryPath);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(store.DirectoryPath, "state.db"), Mode = SqliteOpenMode.ReadOnly }.ToString());
        db.Open(); using var cmd = db.CreateCommand();
        var profiles = store.Load().Profiles;
        var profileName = "'Deleted profile'";
        if (profiles.Count > 0)
        {
            profileName = "CASE profile " + string.Join(" ", profiles.Select((p, i) => $"WHEN $profileId{i} THEN $profileName{i}")) + " ELSE 'Deleted profile' END";
            for (var i = 0; i < profiles.Count; i++)
            {
                cmd.Parameters.AddWithValue($"$profileId{i}", profiles[i].Id);
                cmd.Parameters.AddWithValue($"$profileName{i}", profiles[i].Name);
            }
        }
        cmd.CommandText = $"SELECT * FROM (SELECT updated AS Updated,{profileName} AS Profile,source AS Source,status AS Status,destination AS Destination,hash AS SHA256,attempts AS Attempts,error AS Error FROM jobs) WHERE Source LIKE $q OR Destination LIKE $q OR Status LIKE $q OR Error LIKE $q OR Profile LIKE $q ORDER BY Updated DESC LIMIT 500";
        cmd.Parameters.AddWithValue("$q", "%" + HistorySearch.Text + "%");
        using var reader = cmd.ExecuteReader(); var table = new DataTable(); table.Load(reader); HistoryGrid.ItemsSource = table.DefaultView;
    }
    void RefreshLogsClick(object sender, RoutedEventArgs e) => Guard(RefreshLogs);
    void RefreshLogs()
    {
        var folder = Path.Combine(store.DirectoryPath, "logs");
        var file = Directory.Exists(folder) ? Directory.GetFiles(folder, "activity-*.jsonl").OrderDescending().FirstOrDefault() : null;
        var rows = file == null ? [] : File.ReadLines(file).Where(line => !string.IsNullOrWhiteSpace(line)).TakeLast(1000).Select(ActivityLogEntry.Parse).ToArray();
        activityRows.Clear(); foreach (var row in rows) activityRows.Add(row);
        if (activityRows.Count > 0) ActivityGrid.ScrollIntoView(activityRows[^1]);
    }
    void OpenLogsClick(object sender, RoutedEventArgs e) => Guard(() =>
    {
        var path = Path.Combine(store.DirectoryPath, "logs"); Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
    });
    async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (closing) return; e.Cancel = true; IsEnabled = false; await GuardAsync(StopEngine);
        timer.Stop(); log.Written -= OnLog; closing = true; Application.Current.Shutdown();
    }
}
