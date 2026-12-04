using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using ConsoleCowboy.Core.Models;
using ConsoleCowboy.Core.Ssh;
using ConsoleCowboy.Services;
using ConsoleCowboy.Views;

namespace ConsoleCowboy.Controls;

/// <summary>One row in the file list.</summary>
public sealed class RemoteItem
{
    public RemoteItem(RemoteEntry entry) => Entry = entry;

    /// <summary>The ".." row at the top of the list: opens the parent folder. Never downloaded, renamed or deleted.</summary>
    public static RemoteItem ParentOf(string path) =>
        new(new RemoteEntry("..", SftpSession.Parent(path), true, false, 0, default, "")) { IsParent = true };

    public RemoteEntry Entry { get; }
    public bool IsParent { get; private init; }
    public string Name => Entry.Name;
    public bool IsDirectory => Entry.IsDirectory;
    public string SizeText => Entry.IsDirectory ? "" : FilesView.FormatSize(Entry.Size);
    public string ModifiedText => Entry.Modified == default ? "" : Entry.Modified.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);

    /// <summary>Screen readers and UI automation see the file name.</summary>
    public override string ToString() => Name;
}

/// <summary>
/// A "Files" tab: browse the server over SFTP, upload by dragging files in, download, rename, delete.
/// Devices without SFTP get a simple SCP send/fetch panel instead.
/// </summary>
public partial class FilesView : UserControl, ISessionView
{
    private readonly SessionLogin _login;
    private SshConnectOptions? _options;
    private SftpSession? _sftp;
    private CancellationTokenSource? _opCts;
    private string _path = "/";
    private string? _startDirectory;
    private bool _busy;
    private Task _running = Task.CompletedTask;
    private bool _scpMode;
    private bool _started;
    private bool _disposed;
    private SftpSession? _stopping; // closed, but maybe still cleaning up

    /// <param name="startDirectory">Folder to open first (e.g. the terminal's current folder); home if null or unreadable.</param>
    public FilesView(Connection connection, string? startDirectory = null)
    {
        InitializeComponent();
        Connection = connection;
        _startDirectory = startDirectory;
        _login = new SessionLogin(connection);
        Loaded += (_, _) =>
        {
            if (_started) return;
            _started = true;
            _ = ConnectAsync();
        };
        UpdateButtons();
    }

    public Connection Connection { get; }

    public string Kind => "Files";

    public SshEncryption? Encryption => State == SessionState.Connected ? _sftp?.Encryption : null;

    public SessionState State { get; private set; } = SessionState.Idle;

    /// <summary>SCP mode has no open connection between transfers, so it doesn't count as an active session.</summary>
    public bool IsActive => Transfer is not null || State == SessionState.Connecting || (State == SessionState.Connected && !_scpMode);

    /// <summary>What is being copied or deleted right now, e.g. "Uploading backup.iso": closing the view stops it. Null if nothing is.</summary>
    public string? Transfer { get; private set; }

    /// <summary>
    /// Done when nothing is running any more, the cleaning up after a cancelled transfer included. For a transfer it doesn't
    /// need the UI thread, so that can wait for it.
    /// </summary>
    public Task Stopped => Settled(_running);

    /// <summary>What the user must know about a transfer that closing this view stopped: where a file was left, say.</summary>
    public string? LeftBehind =>
        !_running.IsCompleted ? _stopping?.IfGivenUpNow()
        : _running.Exception?.InnerException is SshSessionException ex ? ex.Message
        : null;

    /// <summary>Shown beside a terminal, which is where the keyboard stays.</summary>
    public bool IsPanel { get; set; }

    public event EventHandler? StateChanged;

    // A file browser never closes itself.
    public event EventHandler? CloseRequested { add { } remove { } }

    public void Reconnect()
    {
        if (Transfer is { } transfer &&
            MessageBox.Show(Window.GetWindow(this)!, $"{Connection.DisplayName}: {transfer}\n\nReconnecting stops it. Reconnect anyway?",
                "Console Cowboy", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        _ = ConnectAsync();
    }

    public void FocusContent()
    {
        if (_scpMode) ScpPathBox.Focus();
        else List.Focus();
    }

    // ------------------------------------------------------------------ narrow layout

    /// <summary>Below this width (e.g. as a panel beside a terminal) only Name and Size show, and the buttons go under the path.</summary>
    private const double NarrowWidth = 640;
    private bool _narrow;

    private void View_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool narrow = e.NewSize.Width < NarrowWidth;
        if (narrow != _narrow)
        {
            _narrow = narrow;
            if (narrow)
            {
                Columns.Columns.Remove(ModifiedColumn);
                Columns.Columns.Remove(PermissionsColumn);
            }
            else
            {
                Columns.Columns.Add(ModifiedColumn);
                Columns.Columns.Add(PermissionsColumn);
                NameColumn.Width = 320;
            }
            DockPanel.SetDock(Actions, narrow ? Dock.Bottom : Dock.Right);
            Actions.Margin = narrow ? new Thickness(0, 6, 0, 0) : new Thickness(8, 0, 0, 0);
            Progress.Width = narrow ? 80 : 160;
        }
        // Name takes what Size and the scroll bar leave.
        if (narrow) NameColumn.Width = Math.Max(120, e.NewSize.Width - SizeColumn.ActualWidth - SystemParameters.VerticalScrollBarWidth - 14);
    }

    // ------------------------------------------------------------------ connection

    private async Task ConnectAsync()
    {
        if (_disposed || State == SessionState.Connecting) return;
        CancelOperation();
        DisposeSftp();
        _scpMode = false;
        ScpPanel.Visibility = Visibility.Collapsed;
        SetState(SessionState.Connecting);
        ShowOverlay($"Connecting to {Connection.Endpoint}…", "");
        SetStatus("");

        // What was running is cancelled but may still be cleaning up; until then the folder couldn't be listed.
        while (_busy) await Task.Delay(50);
        if (_disposed) return;

        SshConnectOptions? options;
        try
        {
            options = await _login.PrepareAsync(Window.GetWindow(this), includeTunnels: false);
        }
        catch (Exception ex)
        {
            if (!_disposed) Failed("Couldn't connect", SshConnector.DescribeError(ex));
            return;
        }
        if (_disposed) return;
        if (options is null)
        {
            Failed("Login cancelled", "");
            return;
        }

        try
        {
            var sftp = await _login.ConnectAsync(options, verifier => SftpSession.ConnectAsync(options, verifier));
            if (_disposed)
            {
                sftp.Dispose();
                return;
            }
            _options = options;
            _sftp = sftp;
            sftp.Disconnected += reason => Dispatcher.BeginInvoke(() =>
            {
                if (ReferenceEquals(_sftp, sftp)) Dropped(reason);
            });
            SetState(SessionState.Connected);
            HideOverlay();
            var start = _startDirectory;
            _startDirectory = null; // only for the first connect; a reconnect starts at home as before
            if (start is null || !await NavigateAsync(start))
            {
                await NavigateAsync(sftp.HomeDirectory);
                if (start is not null) SetStatus($"Couldn't open {start}; showing your home folder instead.", error: true);
            }
            // Not from a terminal or a text box someone is typing in: the next key would act on the files.
            if (IsVisible && !IsPanel && Keyboard.FocusedElement is not TextBox) FocusContent();
        }
        catch (SftpUnavailableException)
        {
            if (_disposed) return;
            _options = options;
            _scpMode = true;
            HideOverlay();
            ScpPanel.Visibility = Visibility.Visible;
            SetState(SessionState.Connected);
            SetStatus("SCP mode: this device has no SFTP.");
            UpdateButtons();
        }
        catch (Exception ex)
        {
            if (_disposed) return;
            Log.Info($"Files: connect to {Connection.Endpoint} failed: {ex.Message}");
            Failed("Couldn't connect", SshConnector.DescribeError(ex));
        }
    }

    private void Failed(string title, string detail)
    {
        SetState(SessionState.Disconnected);
        ShowOverlay(title, detail, retry: true);
        UpdateButtons();
    }

    private void Dropped(string reason)
    {
        if (_disposed || State != SessionState.Connected) return;
        CancelOperation();
        DisposeSftp();
        Failed("Disconnected", reason);
    }

    private void Retry_Click(object sender, RoutedEventArgs e) => _ = ConnectAsync();

    // ------------------------------------------------------------------ browsing

    private async Task<bool> NavigateAsync(string path, string? select = null)
    {
        if (_sftp is not { } sftp) return false;
        return await RunAsync("Loading…", async ct =>
        {
            var resolved = await sftp.ResolveDirectoryAsync(path, ct);
            var entries = await sftp.ListAsync(resolved, ct);
            _path = resolved;
            PathBox.Text = resolved;
            var items = entries.Select(e => new RemoteItem(e)).ToList();
            var rows = resolved == "/" ? items : items.Prepend(RemoteItem.ParentOf(resolved)).ToList();
            List.ItemsSource = rows;
            var toSelect = rows.FirstOrDefault(i => i.Name == select) ?? items.FirstOrDefault() ?? rows.FirstOrDefault();
            if (toSelect is not null)
            {
                List.SelectedItem = toSelect;
                List.ScrollIntoView(toSelect);
            }
            SetStatus(items.Count == 0 ? "This folder is empty. Drop files here to upload them." :
                $"{items.Count} item{(items.Count == 1 ? "" : "s")}");
        });
    }

    /// <summary>The selected files and folders, without the ".." row.</summary>
    private IReadOnlyList<RemoteItem> Selected => List.SelectedItems.OfType<RemoteItem>().Where(i => !i.IsParent).ToList();

    /// <summary>The one selected row, ".." included (for Open).</summary>
    private RemoteItem? SelectedRow => List.SelectedItems.Count == 1 ? List.SelectedItem as RemoteItem : null;

    private void Up_Click(object sender, RoutedEventArgs e) => GoUp();

    /// <summary>The mouse's back button goes up a folder.</summary>
    private void View_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.XButton1 || _scpMode || _busy || _sftp is null) return;
        GoUp();
        e.Handled = true;
    }

    private void GoUp()
    {
        if (_path == "/") return;
        var current = _path.TrimEnd('/');
        _ = NavigateAsync(SftpSession.Parent(_path), select: current[(current.LastIndexOf('/') + 1)..]);
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();

    private void Refresh(string? select = null) => _ = RefreshAsync(select);

    private Task RefreshAsync(string? select = null)
    {
        if (_scpMode) return Task.CompletedTask;
        if (_sftp is null) return ConnectAsync();
        return NavigateAsync(_path, select ?? (List.SelectedItem as RemoteItem)?.Name);
    }

    private void PathBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _ = NavigateAsync(PathBox.Text);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            PathBox.Text = _path;
            List.Focus();
            e.Handled = true;
        }
    }

    private void List_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(List, d) is ListViewItem { DataContext: RemoteItem item })
            Open(item);
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRow is { } item) Open(item);
    }

    private void Open(RemoteItem item)
    {
        if (item.IsParent) GoUp();
        else if (item.IsDirectory) _ = NavigateAsync(item.Entry.FullPath);
        else _ = DownloadAsync(new[] { item });
    }

    private void List_KeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter when SelectedRow is { } item:
                Open(item);
                break;
            case Key.Back:
            case Key.System when e.SystemKey == Key.Up && Keyboard.Modifiers == ModifierKeys.Alt: // Alt+Up, as in Explorer
                GoUp();
                break;
            case Key.Delete:
                Delete_Click(sender, e);
                break;
            case Key.F2:
                Rename_Click(sender, e);
                break;
            case Key.F5:
                Refresh();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void ListMenu_Opened(object sender, RoutedEventArgs e)
    {
        var sel = Selected;
        CtxUpload.IsEnabled = CtxNewFolder.IsEnabled = !_busy;
        CtxOpen.IsEnabled = !_busy && SelectedRow is not null;
        CtxRename.IsEnabled = !_busy && sel.Count == 1;
        CtxDownload.IsEnabled = CtxDelete.IsEnabled = !_busy && sel.Count > 0;
    }

    // ------------------------------------------------------------------ actions
    // Each does nothing while another runs, before it asks anything. The folder is the one shown when it started.

    private void Upload_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var dlg = new OpenFileDialog { Title = $"Upload to {_path}", Multiselect = true };
        if (dlg.ShowDialog(Window.GetWindow(this)) == true) _ = UploadAsync(dlg.FileNames);
    }

    private void List_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) && !_busy && State == SessionState.Connected ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void List_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0) _ = UploadAsync(files);
    }

    private async Task UploadAsync(IReadOnlyList<string> localPaths)
    {
        if (_busy || _sftp is not { } sftp) return;
        var target = _path;
        var label = localPaths.Count == 1 ? Path.GetFileName(localPaths[0]) : $"{localPaths.Count} items";
        var progress = ProgressReporter("Uploading");
        IReadOnlyList<string> leftOut = [];
        if (await RunAsync($"Uploading {label}…", async ct => leftOut = await sftp.UploadAsync(localPaths, target, progress, ct,
                AskReplace($"on {Connection.DisplayName}")).ConfigureAwait(false), transfer: true))
        {
            await RefreshAsync(select: Path.GetFileName(localPaths[0].TrimEnd('\\', '/')));
            SetStatus($"Uploaded {label} to {target}" + LeftOut(leftOut));
        }
    }

    /// <summary>Asks, once per transfer, about the files it would replace.</summary>
    private ReplacePrompt AskReplace(string where) => (existing, total) => UiPrompts.Run(() =>
    {
        if (_disposed) return ReplaceChoice.Cancel;
        const int shown = 10;
        bool one = existing.Count == 1;
        var text = (one ? "This file already exists " : $"These {existing.Count} files already exist ") + where + ":\n\n" +
                   string.Join("\n", existing.Take(shown)) + (existing.Count > shown ? $"\n…and {existing.Count - shown} more" : "") +
                   (one ? "\n\nReplace it?" : "\n\nReplace them?");
        var others = total - existing.Count;
        if (others > 0)
        {
            text += $"\n\nYes = replace\nNo = keep {(one ? "it" : "them")}, copy only the other {(others == 1 ? "one" : others)}\nCancel = copy nothing";
            return MessageBox.Show(Window.GetWindow(this)!, text, "Replace files", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) switch
            {
                MessageBoxResult.Yes => ReplaceChoice.Replace,
                MessageBoxResult.No => ReplaceChoice.Skip,
                _ => ReplaceChoice.Cancel,
            };
        }
        return MessageBox.Show(Window.GetWindow(this)!, text, "Replace files", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes
            ? ReplaceChoice.Replace
            : ReplaceChoice.Cancel;
    }, ReplaceChoice.Cancel, _opCts?.Token ?? default); // closing the app waits on the UI thread for this transfer to end

    private static string LeftOut(IReadOnlyList<string> items) =>
        items.Count == 0 ? "" : $". Left out {items.Count}: {string.Join(", ", items.Take(20))}{(items.Count > 20 ? ", …" : "")}";

    private void Download_Click(object sender, RoutedEventArgs e)
    {
        var sel = Selected;
        if (sel.Count > 0) _ = DownloadAsync(sel);
    }

    private async Task DownloadAsync(IReadOnlyList<RemoteItem> items)
    {
        if (_busy || _sftp is not { } sftp) return;
        var owner = Window.GetWindow(this);

        if (items is [{ IsDirectory: false } file])
        {
            var save = new SaveFileDialog
            {
                Title = "Download",
                FileName = SftpSession.SafeLocalName(file.Name),
                InitialDirectory = DownloadsFolder(),
                Filter = "All files (*.*)|*.*",
            };
            if (save.ShowDialog(owner) != true) return;
            if (await RunAsync($"Downloading {file.Name}…", ct => sftp.DownloadFileAsync(file.Entry, save.FileName, ProgressReporter("Downloading"), ct), transfer: true))
                SetStatus($"Downloaded {file.Name} to {save.FileName}");
            return;
        }

        var folder = new OpenFolderDialog { Title = "Download to folder", InitialDirectory = DownloadsFolder() };
        if (folder.ShowDialog(owner) != true) return;
        var label = items.Count == 1 ? items[0].Name : $"{items.Count} items";
        var progress = ProgressReporter("Downloading");
        IReadOnlyList<string> leftOut = [];
        if (await RunAsync($"Downloading {label}…", async ct => leftOut = await sftp.DownloadAsync(items.Select(i => i.Entry), folder.FolderName, progress, ct,
                AskReplace("on this computer")).ConfigureAwait(false), transfer: true))
            SetStatus($"Downloaded {label} to {folder.FolderName}" + LeftOut(leftOut));
    }

    private void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _sftp is not { } sftp) return;
        var parent = _path;
        var name = InputDialog.Ask(Window.GetWindow(this), "New folder", $"New folder in {parent}:", "New folder");
        if (name is null) return;
        if (!ValidName(name)) return;
        _ = Do();

        async Task Do()
        {
            if (await RunAsync($"Creating {name}…", ct => sftp.CreateDirectoryAsync(SftpSession.Combine(parent, name), ct)))
                Refresh(select: name);
        }
    }

    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _sftp is not { } sftp || Selected is not [var item]) return;
        var parent = _path;
        var name = InputDialog.Ask(Window.GetWindow(this), "Rename", $"New name for {item.Name}:", item.Name);
        if (name is null || name == item.Name || !ValidName(name)) return;
        _ = Do();

        async Task Do()
        {
            if (await RunAsync($"Renaming {item.Name}…", ct => sftp.RenameAsync(item.Entry.FullPath, SftpSession.Combine(parent, name), ct, item.Entry.IsSymbolicLink)))
                Refresh(select: name);
        }
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _sftp is not { } sftp) return;
        var items = Selected;
        if (items.Count == 0) return;
        var what = items.Count == 1 ? $"\"{items[0].Name}\"" : $"these {items.Count} items";
        var folders = items.Any(i => i.IsDirectory) ? "\n\nFolders are deleted with everything in them." : "";
        if (MessageBox.Show(Window.GetWindow(this), $"Delete {what} from {Connection.DisplayName}?{folders}\n\nThis can't be undone.",
                "Delete", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        _ = Do();

        async Task Do()
        {
            var ok = await RunAsync($"Deleting {(items.Count == 1 ? items[0].Name : $"{items.Count} items")}…", async ct =>
            {
                foreach (var item in items) await sftp.DeleteAsync(item.Entry, ct).ConfigureAwait(false);
            }, transfer: true);
            if (ok) Refresh();
        }
    }

    private bool ValidName(string name)
    {
        if (name.Contains('/') || name is "." or "..")
        {
            SetStatus("A name can't contain \"/\".", error: true);
            return false;
        }
        return true;
    }

    // ------------------------------------------------------------------ SCP fallback

    private void ScpSend_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var dlg = new OpenFileDialog { Title = "Send with SCP", Multiselect = true };
        if (dlg.ShowDialog(Window.GetWindow(this)) == true) _ = ScpSendAsync(dlg.FileNames);
    }

    private void ScpPanel_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0) _ = ScpSendAsync(files.Where(File.Exists).ToList());
    }

    private async Task ScpSendAsync(IReadOnlyList<string> files)
    {
        if (_busy || _options is not { } options || files.Count == 0) return;
        var remote = ScpPathBox.Text.Trim();
        if (files.Count > 1 && remote.Length > 0 && !remote.EndsWith('/') && !remote.EndsWith(':')) remote += "/";
        var label = files.Count == 1 ? Path.GetFileName(files[0]) : $"{files.Count} files";
        var progress = ProgressReporter("Sending");
        var ok = await RunAsync($"Sending {label}…", async ct =>
        {
            foreach (var f in files)
                await ScpTransfer.UploadAsync(options, HostKeyPrompt.CreateVerifier(_login.HostKeys), f, remote, progress, ct).ConfigureAwait(false);
        }, transfer: true);
        if (ok) SetStatus($"Sent {label}{(remote.Length > 0 ? " to " + remote : "")}.");
    }

    private void ScpFetch_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var remote = ScpPathBox.Text.Trim();
        if (remote.Length == 0 || remote.EndsWith('/'))
        {
            SetStatus("Enter the path of the file to fetch first.", error: true);
            ScpPathBox.Focus();
            return;
        }
        var name = remote[(Math.Max(remote.LastIndexOf('/'), remote.LastIndexOf(':')) + 1)..];
        var save = new SaveFileDialog { Title = "Fetch with SCP", FileName = SftpSession.SafeLocalName(name), InitialDirectory = DownloadsFolder() };
        if (save.ShowDialog(Window.GetWindow(this)) != true || _options is not { } options) return;
        _ = Do();

        async Task Do()
        {
            if (await RunAsync($"Fetching {name}…", ct => ScpTransfer.DownloadAsync(options, HostKeyPrompt.CreateVerifier(_login.HostKeys), remote, save.FileName, ProgressReporter("Fetching"), ct), transfer: true))
                SetStatus($"Fetched {name} to {save.FileName}");
        }
    }

    // ------------------------------------------------------------------ plumbing

    /// <summary>Runs one operation at a time, with status and Cancel. A transfer also gets a progress bar, and isn't stopped without asking.</summary>
    private async Task<bool> RunAsync(string busyText, Func<CancellationToken, Task> operation, bool transfer = false)
    {
        if (_busy || _disposed) return false;
        _busy = true;
        Transfer = transfer ? busyText.TrimEnd('…') : null;
        var cts = _opCts = new CancellationTokenSource();
        SetStatus(busyText);
        Progress.Value = 0;
        Progress.IsIndeterminate = true;
        Progress.Visibility = transfer ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.IsEnabled = true;
        CancelButton.Visibility = transfer ? Visibility.Visible : Visibility.Collapsed;
        if (!transfer) _ = OfferCancelAsync(cts);
        UpdateButtons();
        Mouse.OverrideCursor = transfer ? null : Cursors.AppStarting;
        try
        {
            _running = operation(cts.Token);
            await _running;
            return true;
        }
        catch (OperationCanceledException)
        {
            if (!_disposed) SetStatus("Cancelled.");
            if (_sftp is { IsConnected: false }) Dropped("The server stopped answering.");
        }
        catch (Exception ex)
        {
            var message = SshConnector.DescribeError(ex);
            if (_disposed)
            {
                Log.Info($"Files: {busyText} {Connection.Endpoint}: {message}");
                if (!MainWindow.IsExiting && LeftBehind is { } left && transfer) // when exiting, the window says it
                    MessageBox.Show($"{Connection.DisplayName}\n\n{left}", "Console Cowboy", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
            SetStatus(message, error: true);
            if (_sftp is { IsConnected: false }) Dropped(message);
            else if (State == SessionState.Disconnected) ShowOverlay("Disconnected", message, retry: true); // it may say where a file ended up
        }
        finally
        {
            Mouse.OverrideCursor = null;
            _busy = false;
            Transfer = null;
            cts.Dispose();
            _opCts = null;
            if (!_disposed)
            {
                Progress.Visibility = Visibility.Collapsed;
                CancelButton.Visibility = Visibility.Collapsed;
                UpdateButtons();
            }
        }
        return false;
    }

    /// <summary>Most folders open before anyone could press it.</summary>
    private async Task OfferCancelAsync(CancellationTokenSource operation)
    {
        await Task.Delay(1500);
        if (_busy && !_disposed && ReferenceEquals(_opCts, operation)) CancelButton.Visibility = Visibility.Visible;
    }

    private IProgress<TransferProgress> ProgressReporter(string verb) => new Progress<TransferProgress>(p =>
    {
        if (_disposed || !_busy || !CancelButton.IsEnabled) return;
        if (p.BytesTotal > 0)
        {
            Progress.IsIndeterminate = false;
            Progress.Value = 100.0 * p.BytesDone / p.BytesTotal;
            SetStatus($"{verb} {p.CurrentFile} – {FormatSize(p.BytesDone)} of {FormatSize(p.BytesTotal)}");
        }
        else
        {
            SetStatus($"{verb} {p.CurrentFile} – {FormatSize(p.BytesDone)}");
        }
    });

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        CancelButton.IsEnabled = false;
        SetStatus("Cancelling…");
        CancelOperation();
    }

    private void CancelOperation()
    {
        try { _opCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void UpdateButtons()
    {
        bool ready = State == SessionState.Connected && !_busy && !_scpMode && _sftp is not null;
        UpButton.IsEnabled = ready && _path != "/";
        PathBox.IsEnabled = ready;
        UploadButton.IsEnabled = NewFolderButton.IsEnabled = ready;
        DownloadButton.IsEnabled = DeleteButton.IsEnabled = ready;
        RefreshButton.IsEnabled = !_busy && !_scpMode;
        List.IsEnabled = !_scpMode && _sftp is not null;
        ScpSendButton.IsEnabled = ScpFetchButton.IsEnabled = _scpMode && !_busy;
        Toolbar.Visibility = _scpMode ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowOverlay(string title, string text, bool retry = false)
    {
        OverlayTitle.Text = title;
        OverlayText.Text = text;
        OverlayText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        RetryButton.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
        Overlay.Visibility = Visibility.Visible;
        List.Visibility = Visibility.Hidden;
    }

    private void HideOverlay()
    {
        Overlay.Visibility = Visibility.Collapsed;
        List.Visibility = Visibility.Visible;
    }

    private void SetStatus(string text, bool error = false)
    {
        StatusText.Text = text;
        StatusText.ToolTip = string.IsNullOrEmpty(text) ? null : text;
        StatusText.Foreground = error ? (Brush)FindResource("ErrorBrush") : new SolidColorBrush(Color.FromRgb(0x37, 0x41, 0x51));
    }

    private void SetState(SessionState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(this, EventArgs.Empty);
        UpdateButtons();
    }

    private static string DownloadsFolder()
    {
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        return Directory.Exists(downloads) ? downloads : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    }

    public static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return u == 0 ? $"{bytes} B" : $"{v:0.#} {units[u]}";
    }

    private void DisposeSftp()
    {
        var s = _sftp;
        _sftp = null;
        if (s is null) return;
        _stopping = s;
        var running = Stopped;
        Task.Run(async () =>
        {
            await running; // a cancelled upload still has its temporary file to remove
            s.Dispose();
        });
    }

    private static async Task Settled(Task task)
    {
        try { await task.ConfigureAwait(false); } catch { /* reported where it was started */ }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelOperation();
        DisposeSftp();
    }
}
