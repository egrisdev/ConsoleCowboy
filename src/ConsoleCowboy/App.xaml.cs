using System.Windows;
using System.Windows.Threading;
using ConsoleCowboy.Core;
using ConsoleCowboy.Core.Credentials;
using ConsoleCowboy.Core.Ssh;
using ConsoleCowboy.Core.Storage;
using ConsoleCowboy.Services;

namespace ConsoleCowboy;

public partial class App : Application
{
    private SingleInstance? _instance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var commands = StartCommand.Parse(e.Args);
        var notes = new List<string>(); // for the log, once the app has started: a start that fails or is cancelled writes nothing
        MainWindow window;
        try
        {
            // Before anything reads or moves the data folder.
            _instance = new SingleInstance(AppPaths.DataDirectory);
            switch (_instance.Start(commands, TimeSpan.FromSeconds(5), ForegroundWindow.AllowFor))
            {
                case StartResult.HandedOver:
                    Shutdown(0);
                    return;
                case StartResult.NoAnswer:
                    Tell($"Console Cowboy is already running with this data folder, but didn't answer:\n{AppPaths.DataDirectory}\n\n" +
                         "It may be busy, showing a message or finishing a transfer before it closes, or be open in another Windows session or as administrator. " +
                         "Close it there, then start Console Cowboy again.", MessageBoxImage.Warning);
                    Shutdown(1);
                    return;
            }
            if (Prepare(notes) is not { } store)
            {
                Shutdown(1); // the user knows why, or chose to
                return;
            }
            window = new MainWindow();
            MainWindow = window;
            window.Show();

            // Passwords protected with a security key: ask for the key right away (one touch), not at the first connect.
            if (store.IsLocked)
                window.ContentRendered += async (_, _) => await SecurityKeyUi.EnsureUnlockedAsync(window);
        }
        catch (Exception ex)
        {
            var details = ex.ToString();
            Tell($"Console Cowboy could not start:\n{ex.Message}\n\nDetails (Ctrl+C copies them):\n{details[..Math.Min(details.Length, 1500)]}",
                MessageBoxImage.Error);
            // Without a window the process would stay behind unseen. Not Shutdown: that would run the closing of a half-made window.
            Environment.Exit(1);
            return;
        }

        AppServices.Started = true;
        foreach (var note in notes) Log.Info(note);
        SecurityKeyUi.StartWatchingWindowsLock();
        ListenForSecondStarts(_instance, window);
        Task.Run(RepairTaskbarPins);
        foreach (var command in commands) Open(window, command);
    }

    /// <summary>A pin made from the shortcut of an installer up to 1.8.1 shows a blank page once the app is upgraded.</summary>
    private static void RepairTaskbarPins()
    {
        try
        {
            var pinned = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Internet Explorer\Quick Launch\User Pinned");
            foreach (var lnk in PinnedShortcuts.DropDeadInstallerIcons(pinned, Environment.ProcessPath!))
                Log.Info($"Taskbar pin shows the app's icon again: {lnk}");
        }
        catch (Exception ex)
        {
            Log.Error("Could not check the taskbar pins", ex);
        }
    }

    /// <summary>Everything before the window: the data folder and the files in it. Null if the app can't or shouldn't go on.</summary>
    private ConnectionStore? Prepare(List<string> notes)
    {
        // Up to 1.6 this app was SimpleSSH: move its data folders first, before anything (even the log) uses them.
        var move = AppPaths.MoveFromOldName();
        if (move.Problem is not null)
        {
            Tell(move.Problem, MessageBoxImage.Error);
            return null;
        }
        if (move.Note is not null) notes.Add(move.Note);
        if (move.Copied is not null) Tell(move.Copied, MessageBoxImage.Information);

        // Escape hatch for remote desktop / broken GPU drivers (also makes PrintWindow screenshots work).
        if (AppPaths.Setting("SOFTWARE_RENDER") == "1")
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log.Error("Unhandled exception", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error("Unobserved task exception", args.Exception);
            args.SetObserved();
        };

        try
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
        }
        catch (Exception ex)
        {
            Tell($"Cannot create the data folder:\n{AppPaths.DataDirectory}\n\n{ex.Message}", MessageBoxImage.Error);
            return null;
        }
        if (AppPaths.DataDirOverride is not null)
        {
            // A folder chosen with CONSOLECOWBOY_DATA_DIR gets %APPDATA%'s privacy: only this user (and the system) can change it.
            try
            {
                if (PrivateFolder.Secure(AppPaths.DataDirectory)) notes.Add($"Data folder limited to this Windows user: {AppPaths.DataDirectory}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
            {
                // FAT/exFAT drives and some network shares have no permissions (or owner) to set.
                notes.Add($"Could not limit the data folder to this Windows user ({ex.Message}): {AppPaths.DataDirectory}");
            }
        }

        // Connections last: loading them may save (it encrypts plain-text passwords), and nothing after that may stop the start.
        KnownHostsStore knownHosts;
        try
        {
            knownHosts = new KnownHostsStore(AppPaths.KnownHostsFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Starting without it would treat every server as new, and the next one trusted would replace the file.
            Tell($"Cannot read the trusted host keys:\n{AppPaths.KnownHostsFile}\n\n{ex.Message}\n\n" +
                 "Close whatever is using the file, then start Console Cowboy again.", MessageBoxImage.Error);
            return null;
        }

        var store = new ConnectionStore(AppPaths.ConnectionsFile, new DpapiSecretProtector(), AppServices.KeySlotProtector)
        {
            ConfirmReload = ConfirmReload,
        };
        try
        {
            store.Load();
        }
        catch (ConnectionStoreException ex) when (!ex.FileIsBroken)
        {
            // Locked or not readable, but as good as ever: not to be moved aside.
            Tell($"{ex.Message}\n\nClose whatever is using the file, then start Console Cowboy again.", MessageBoxImage.Error);
            return null;
        }
        catch (ConnectionStoreException ex)
        {
            var answer = MessageBox.Show(
                $"{ex.Message}\n\nMove the broken file aside and start with an empty connection list?\n" +
                "(Choose No to exit and fix the file by hand.)",
                "Console Cowboy – cannot read connections", MessageBoxButton.YesNo, MessageBoxImage.Error);
            if (answer != MessageBoxResult.Yes) return null;
            try
            {
                var backup = store.QuarantineCorruptFile();
                Tell($"The old file was saved as:\n{backup}", MessageBoxImage.Information);
            }
            catch (Exception failed) when (failed is IOException or UnauthorizedAccessException)
            {
                Tell($"Could not move the broken file aside: {failed.Message}", MessageBoxImage.Error);
                return null;
            }
        }

        AppServices.Initialize(store, knownHosts);
        return store;
    }

    private static void Tell(string message, MessageBoxImage icon) =>
        MessageBox.Show(message, "Console Cowboy", MessageBoxButton.OK, icon);

    /// <summary>Saving would overwrite what another program (an old SimpleSSH, an editor) changed in the connections file.</summary>
    private static bool ConfirmReload()
    {
        const string text = "The connections file was changed outside Console Cowboy since it was loaded, by another program or by hand. " +
                            "Saving now would undo that.\n\n" +
                            "Yes = load the file again, then save your change in it\n" +
                            "No = don't save your change";
        return (UiPrompts.Owner is { IsVisible: true } owner
            ? MessageBox.Show(owner, text, "Console Cowboy – connections changed", MessageBoxButton.YesNo, MessageBoxImage.Warning)
            : MessageBox.Show(text, "Console Cowboy – connections changed", MessageBoxButton.YesNo, MessageBoxImage.Warning)) == MessageBoxResult.Yes;
    }

    // ---- What the command line asks for, from this start or a later one --------------------------

    /// <summary>A second start brings this window forward and opens here what it was asked to open.</summary>
    private void ListenForSecondStarts(SingleInstance instance, MainWindow window)
    {
        try
        {
            instance.Listen(async (commands, cancel) => await Dispatcher.InvokeAsync(() =>
            {
                // No answer: the other copy tries again, and starts by itself once this one is gone.
                if (ConsoleCowboy.MainWindow.IsExiting) throw new OperationCanceledException();
                ForegroundWindow.Show(window);
                // Later, because opening may ask something, and the other copy waits for an answer now.
                Dispatcher.BeginInvoke(() =>
                {
                    foreach (var command in commands) Open(window, command);
                });
            }, DispatcherPriority.Normal, cancel));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Another start can't reach this window; it will just say that Console Cowboy is running", ex);
        }
    }

    private static void Open(MainWindow window, StartCommand command)
    {
        var (action, target) = command;
        var all = AppServices.Connections.Connections;
        if (action == StartAction.Run)
        {
            var inTag = all.Where(c => c.Tags.Contains(target, StringComparer.OrdinalIgnoreCase)).ToList();
            if (inTag.Count > 0)
            {
                window.ShowRunCommand(inTag, target);
                return;
            }
        }
        var match = all.FirstOrDefault(c => string.Equals(c.Id.ToString(), target, StringComparison.OrdinalIgnoreCase))
                    ?? all.FirstOrDefault(c => string.Equals(c.Name, target, StringComparison.OrdinalIgnoreCase))
                    ?? all.FirstOrDefault(c => string.Equals(c.Host, target, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            MessageBox.Show(window, $"No saved connection{(action == StartAction.Run ? " or tag" : "")} named \"{target}\".", "Console Cowboy", MessageBoxButton.OK, MessageBoxImage.Warning);
        else if (action == StartAction.Files) window.OpenFiles(match);
        else if (action == StartAction.Run) window.ShowRunCommand(new[] { match }, match.DisplayName);
        else window.OpenConnection(match);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SecurityKeyUi.StopWatchingWindowsLock();
        ClipboardHelper.ClearSecret(); // its timer ends with the app
        AppServices.Connections?.Vault?.Lock(); // wipe the data key now rather than whenever memory is reused
        AppServices.SaveSettings();
        _instance?.Dispose(); // last: from here on another start may use the folder
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("Unhandled UI exception", e.Exception);
        MessageBox.Show($"An unexpected error occurred:\n\n{e.Exception.Message}\n\nDetails were written to:\n{AppPaths.LogFile}",
            "Console Cowboy", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
