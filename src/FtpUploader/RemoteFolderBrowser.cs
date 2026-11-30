using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FtpUploader;

public sealed class RemoteFolderBrowser : Window
{
    readonly Connection connection;
    readonly TextBox path = new() { Padding = new Thickness(7), VerticalContentAlignment = VerticalAlignment.Center };
    readonly ListBox folders = new() { DisplayMemberPath = nameof(RemoteFolder.Name) };
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
    readonly Button up = MakeButton("Up"), go = MakeButton("Go"), select = MakeButton("Select folder"), create = MakeButton("New folder…");
    string? current;
    bool loading, closed;
    public string SelectedPath { get; private set; } = "";

    public RemoteFolderBrowser(Connection connection, string initialPath)
    {
        this.connection = connection;
        Title = $"Browse remote folders — {connection.Host}:{connection.Port}";
        Width = 680; Height = 500; MinWidth = 480; MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = new FontFamily("Segoe UI"); FontSize = 13;
        var layout = new DockPanel { Margin = new Thickness(16) }; Content = layout;
        var navigation = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(up, Dock.Left); navigation.Children.Add(up);
        DockPanel.SetDock(go, Dock.Right); navigation.Children.Add(go); navigation.Children.Add(path);
        DockPanel.SetDock(navigation, Dock.Top); layout.Children.Add(navigation);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = MakeButton("Cancel"); cancel.IsCancel = true;
        buttons.Children.Add(create); buttons.Children.Add(select); buttons.Children.Add(cancel);
        DockPanel.SetDock(buttons, Dock.Bottom); layout.Children.Add(buttons);
        DockPanel.SetDock(status, Dock.Bottom); layout.Children.Add(status); layout.Children.Add(folders);
        path.Text = string.IsNullOrWhiteSpace(initialPath) ? "/" : initialPath;
        go.Click += async (_, _) => await Navigate(path.Text);
        up.Click += async (_, _) => { if (current != null) await Navigate(ParentFolder(current)); };
        path.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await Navigate(path.Text); } };
        path.TextChanged += (_, _) => UpdateButtons();
        folders.MouseDoubleClick += async (_, _) => { if (folders.SelectedItem is RemoteFolder f) await Navigate(f.Path); };
        folders.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter && folders.SelectedItem is RemoteFolder f) { e.Handled = true; await Navigate(f.Path); }
        };
        select.Click += (_, _) =>
        {
            if (select.IsEnabled) { SelectedPath = (folders.SelectedItem as RemoteFolder)?.Path ?? current!; DialogResult = true; }
        };
        create.Click += async (_, _) => await CreateFolder();
        Loaded += async (_, _) => await Navigate(path.Text);
        Closed += (_, _) => closed = true;
        UpdateButtons();
    }
    static Button MakeButton(string text) => new() { Content = text, Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 8, 0) };
    static string ParentFolder(string value)
    {
        var trimmed = value.TrimEnd('/'); var index = trimmed.LastIndexOf('/');
        return index <= 0 ? "/" : trimmed[..index];
    }
    void UpdateButtons()
    {
        up.IsEnabled = !loading && current != null && current != "/";
        go.IsEnabled = !loading; path.IsEnabled = !loading; folders.IsEnabled = !loading;
        select.IsEnabled = !loading && current != null && path.Text.Trim().TrimEnd('/') == current.TrimEnd('/');
        create.IsEnabled = select.IsEnabled;
    }
    async Task CreateFolder()
    {
        if (loading || closed || current == null) return;
        var parent = current;
        var prompt = new Window
        {
            Title = "Create remote folder", Owner = this, Width = 460, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var content = new StackPanel { Margin = new Thickness(16) }; prompt.Content = content;
        content.Children.Add(new TextBlock { Text = "Create in: " + parent, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        content.Children.Add(new TextBlock { Text = "Folder name", Margin = new Thickness(0, 0, 0, 4) });
        var name = new TextBox { Padding = new Thickness(7), Margin = new Thickness(0, 0, 0, 8) }; content.Children.Add(name);
        var error = new TextBlock { Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap }; content.Children.Add(error);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var confirm = MakeButton("Create"); confirm.IsDefault = true;
        var cancel = MakeButton("Cancel"); cancel.IsCancel = true;
        actions.Children.Add(confirm); actions.Children.Add(cancel); content.Children.Add(actions);
        confirm.Click += (_, _) =>
        {
            try { _ = Paths.RemoteChild(parent, name.Text.Trim()); prompt.DialogResult = true; }
            catch (ArgumentException exception) { error.Text = exception.Message; }
        };
        prompt.Loaded += (_, _) => name.Focus();
        if (prompt.ShowDialog() != true) return;
        var folderName = name.Text.Trim();
        loading = true; status.Foreground = Brushes.SlateGray; status.Text = "Creating folder…"; UpdateButtons();
        try
        {
            var created = await Task.Run(() =>
            {
                using var remote = new WinScpRemote(connection);
                return remote.CreateFolder(parent, folderName);
            });
            if (closed) return;
            // Keep the confirmed new folder selected without another network request.
            folders.ItemsSource = (folders.ItemsSource as IEnumerable<RemoteFolder> ?? []).Append(created)
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            folders.SelectedItem = created; folders.ScrollIntoView(created);
            status.Text = $"Created {created.Name}. Choose Select folder to use it, or double-click to open it.";
        }
        catch (Exception exception)
        {
            if (!closed) { status.Foreground = Brushes.Firebrick; status.Text = TransferEngine.SafeError(exception, connection); }
        }
        finally { loading = false; if (!closed) UpdateButtons(); }
    }
    async Task Navigate(string requested)
    {
        if (loading || closed) return;
        loading = true; status.Foreground = Brushes.SlateGray; status.Text = "Loading folders…"; UpdateButtons();
        try
        {
            requested = requested.Trim(); Paths.ValidateRemote(requested);
            requested = requested.TrimEnd('/'); if (requested.Length == 0) requested = "/";
            var items = await Task.Run(() => { using var remote = new WinScpRemote(connection); return remote.ListFolders(requested); });
            if (closed) return;
            current = requested; path.Text = current; folders.ItemsSource = items;
            status.Text = items.Count == 0 ? "No subfolders. Select folder chooses the current folder." : "Double-click a folder to open it. Select folder chooses the highlighted folder or the current folder.";
        }
        catch (Exception error)
        {
            if (!closed)
            {
                status.Foreground = Brushes.Firebrick; status.Text = TransferEngine.SafeError(error, connection);
                // Preserve the last successfully loaded directory after a failed navigation.
                if (current != null) path.Text = current;
            }
        }
        finally { loading = false; if (!closed) UpdateButtons(); }
    }
}
