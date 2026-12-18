using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using ConsoleCowboy.Core.Models;
using ConsoleCowboy.Core.Ssh;
using ConsoleCowboy.Services;

namespace ConsoleCowboy.Controls;

/// <summary>
/// One terminal tab: an xterm.js page in WebView2 wired to an <see cref="SshTerminalSession"/>.
/// </summary>
public partial class TerminalView : UserControl, ISessionView
{
    private const string VirtualHost = "consolecowboy.example";

    private const string AnsiReset = "\x1b[0m";
    private const string AnsiInfo = "\x1b[36m";
    private const string AnsiError = "\x1b[91m";
    private const string AnsiMuted = "\x1b[90m";
    private const string AnsiPrompt = "\x1b[93m";

    /// <summary>
    /// Undoes terminal modes a remote program may have left on when the connection dropped (tmux, vim, htop...):
    /// alternate screen, scroll region, origin mode, hidden cursor, mouse and focus reporting, bracketed paste,
    /// application cursor/keypad keys. Without it, the next session's shell gets stray <c>ESC[O</c>/<c>ESC[I</c>
    /// on focus changes and our status lines land on top of the old screen. Ends with the cursor on a fresh line
    /// and everything below it cleared.
    /// </summary>
    private const string TerminalModeReset =
        "\x1b[?1049l\x1b[?47l\x1b[?1047l" +                   // back to the normal screen
        "\x1b[r\x1b[?6l\x1b[?7h\x1b[?25h\x1b[0m" +           // scroll region, origin, autowrap, cursor, colours
        "\x1b[?9l\x1b[?1000l\x1b[?1002l\x1b[?1003l\x1b[?1005l\x1b[?1006l\x1b[?1015l" + // mouse reporting
        "\x1b[?1004l\x1b[?2004l\x1b[?1l\x1b>" +              // focus reporting, bracketed paste, app keys
        "\x1b(B\x1b)B\x0f" +                                  // ASCII charsets
        "\r\n\x1b[J";

    /// <summary>Characters per message to the page: small enough to keep typing smooth during a flood.</summary>
    private const int ChunkSize = 256 * 1024;

    /// <summary>The same for a page that isn't visible: the browser lets it draw only about once a second.</summary>
    private const int HiddenChunkSize = 1024 * 1024;

    /// <summary>Crashes in a row, without drawing anything in between, before the page isn't restarted any more.</summary>
    private const int MaxPageFailures = 3;

    private readonly TerminalOutput _output = new();
    private readonly SessionLogin _login;
    private int _pumpScheduled;
    private bool _pageHidden;
    private int _pageFailures;
    private bool _inputRefused;

    private SshTerminalSession? _session;
    private CancellationTokenSource? _connectCts;
    private bool _webInitStarted;
    private bool _webReady;
    private bool _disposed;
    private uint _cols = 80;
    private uint _rows = 24;

    public TerminalView(Connection connection)
    {
        InitializeComponent();
        Connection = connection;
        _login = new SessionLogin(connection);
        WebView.DefaultBackgroundColor = PageBackground;
        Loaded += OnLoaded;

        // Connect right away, even if this tab starts in the background (e.g. "Open all in tag"):
        // the terminal page only loads once the tab is shown, and output is buffered until then.
        Dispatcher.BeginInvoke(() =>
        {
            if (!_disposed && State == SessionState.Idle) _ = ConnectAsync();
        }, DispatcherPriority.Loaded);
    }

    private static readonly System.Drawing.Color PageBackground = System.Drawing.Color.FromArgb(0x1E, 0x1E, 0x1E);

    public Connection Connection { get; }

    private ShellLocation? _location;
    private bool _hasOsc7;
    private string? _shellHost;
    private string? _loginUser;
    private string? _endpoint;
    private string? _resumeFolder; // where the shell was when the connection dropped
    private string? _resumeEndpoint;

    /// <summary>
    /// The shell's current folder, as reported by its prompt (window title or OSC 7), for opening the file browser
    /// there. Null when the shell doesn't report it.
    /// </summary>
    public string? CurrentDirectory =>
        _location is null ? null : ShellDirectory.ForLogin(_location, _loginUser ?? Connection.Username);

    /// <summary>
    /// The shell's current folder: from its prompt when it reports one, otherwise asked from the server (Linux).
    /// Null when neither works; the file browser then opens the home folder.
    /// </summary>
    public async Task<string?> GetCurrentDirectoryAsync()
    {
        if (CurrentDirectory is { } here) return here;
        if (_session is not { } session) return null;
        var output = await session.RunAsync(ShellDirectory.ProbeCommand, TimeSpan.FromSeconds(4));
        var path = ShellDirectory.TryParseProbe(output, out var found) ? found : null;
        Log.Info(path is null
            ? $"Current folder of {Connection.DisplayName}: the prompt doesn't report it and the server couldn't tell."
            : $"Current folder of {Connection.DisplayName}: asked the server ({path}).");
        return path;
    }

    private HostLoadSample? _lastLoad;
    private long _lastLoadAt;
    private int _loadFailures; // in a row; the server isn't asked again after a few

    /// <summary>
    /// The server's CPU, memory and disk use, e.g. "CPU 12% · RAM 3.1 / 15.6 GB · Disk 58% full" (Linux).
    /// The CPU is how busy it was since the last call. Null when it can't be read.
    /// </summary>
    public async Task<string?> ReadServerLoadAsync()
    {
        if (_session is not { } session || State != SessionState.Connected || _loadFailures >= 3) return null;
        var output = await session.RunAsync(HostLoad.Command, TimeSpan.FromSeconds(5));
        if (!ReferenceEquals(session, _session)) return null;
        if (!HostLoad.TryParse(output, out var sample))
        {
            if (++_loadFailures == 3) Log.Info($"Server load of {Connection.DisplayName}: not available (not Linux?), no longer asked.");
            return null;
        }
        _loadFailures = 0;
        // A reading from before the tab was last hidden would average the CPU over all that time.
        var recent = Environment.TickCount64 - _lastLoadAt < 10_000 ? _lastLoad : null;
        var text = HostLoad.Describe(recent, sample);
        (_lastLoad, _lastLoadAt) = (sample, Environment.TickCount64);
        return text;
    }

    private void OnTitle(string title)
    {
        // OSC 7 is exact; once the shell sends it, titles (which programs like vim also set) are ignored.
        if (_hasOsc7 || !ShellDirectory.TryParseTitle(title, out var location)) return;
        // The first prompt names this server; a different name means an ssh to another box from inside the terminal,
        // whose folders the file browser can't see.
        _shellHost ??= location.Host;
        if (string.Equals(location.Host, _shellHost, StringComparison.OrdinalIgnoreCase)) _location = location;
    }

    private void OnOsc7(string data)
    {
        if (!ShellDirectory.TryParseOsc7(data, out var location)) return;
        _hasOsc7 = true;
        _location = location;
    }

    public string Kind => "";

    public SshEncryption? Encryption => State == SessionState.Connected ? _session?.Encryption : null;

    public void FocusContent() => FocusTerminal();

    public SessionState State { get; private set; } = SessionState.Idle;

    public event EventHandler? StateChanged;

    /// <summary>Raised when the session ended normally and the tab should close itself.</summary>
    public event EventHandler? CloseRequested;

    public bool IsActive => State is SessionState.Connecting or SessionState.Connected;

    // ------------------------------------------------------------------ WebView setup

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_webInitStarted) return;
        _webInitStarted = true;
        await InitializeWebViewAsync();
    }

    private async Task InitializeWebViewAsync()
    {
        var view = WebView;
        CoreWebView2 core;
        try
        {
            var env = await AppServices.GetWebViewEnvironmentAsync();
            if (_disposed || !ReferenceEquals(view, WebView)) return;
            await view.EnsureCoreWebView2Async(env);
            core = view.CoreWebView2;
        }
        catch (WebView2RuntimeNotFoundException)
        {
            ShowOverlay("The Microsoft Edge WebView2 Runtime is required but was not found.\n" +
                        "Install it from https://go.microsoft.com/fwlink/p/?LinkId=2124703 and restart Console Cowboy.");
            return;
        }
        catch (Exception ex)
        {
            if (_disposed || !ReferenceEquals(view, WebView)) return;
            Log.Error("WebView2 initialisation failed", ex);
            ShowOverlay($"Could not start the terminal view:\n{ex.Message}");
            return;
        }
        if (_disposed || !ReferenceEquals(view, WebView)) return;

        _ = AppServices.ClearSharedHistoryOnceAsync(core);
        var settings = core.Settings;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.IsPinchZoomEnabled = false;
        settings.IsSwipeNavigationEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsWebMessageEnabled = true;
#if DEBUG
        settings.AreDevToolsEnabled = true;
#else
        settings.AreDevToolsEnabled = false;
#endif

        var wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        core.SetVirtualHostNameToFolderMapping(VirtualHost, wwwroot, CoreWebView2HostResourceAccessKind.DenyCors);
        core.WebMessageReceived += OnWebMessageReceived;
        core.NavigationStarting += (_, args) =>
        {
            if (!args.Uri.StartsWith($"https://{VirtualHost}/", StringComparison.OrdinalIgnoreCase)) args.Cancel = true;
        };
        core.NewWindowRequested += (_, args) => args.Handled = true;
        core.ProcessFailed += (_, args) =>
        {
            if (ReferenceEquals(view, WebView)) OnProcessFailed(args);
        };

        var s = AppServices.Settings;
        core.Navigate($"https://{VirtualHost}/terminal.html?fontSize={s.TerminalFontSize}&fontFamily={Uri.EscapeDataString(s.TerminalFontFamily)}" +
                      $"&copyOnSelect={(Connection.CopiesOnSelect ? 1 : 0)}");
    }

    /// <summary>Passes per-connection terminal options to the page again (after the connection was edited).</summary>
    public void ApplyConnectionOptions()
    {
        if (_webReady) Post(new { type = "options", copyOnSelect = Connection.CopiesOnSelect });
    }

    private void OnProcessFailed(CoreWebView2ProcessFailedEventArgs e)
    {
        Log.Error($"WebView2 process failed: {e.ProcessFailedKind} ({e.Reason})", null);
        if (_disposed) return;
        // WebView2 restarts its other processes (GPU, audio…) by itself, and the page keeps its contents.
        if (e.ProcessFailedKind is not (CoreWebView2ProcessFailedKind.BrowserProcessExited or
            CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)) return;
        // Without its browser the control is of no use any more; nor when a page that was just reloaded still hangs.
        var replace = e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited || !_webReady;
        LosePage();
        Dispatcher.BeginInvoke(() => RestartPage(replace)); // not inside the control's own event
    }

    private void LosePage()
    {
        _webReady = false;
        _output.PageLost(); // what it hadn't drawn yet goes to the next page
    }

    private void RestartPage(bool replaceControl)
    {
        if (_disposed) return;
        if (++_pageFailures > MaxPageFailures)
        {
            ShowOverlay("The terminal view keeps crashing. Reconnect to try again, or close this tab.");
            return;
        }
        _output.AddNow($"{AnsiError}[terminal view restarted]{AnsiReset}\r\n");
        if (!replaceControl)
        {
            try
            {
                WebView.CoreWebView2.Reload();
                return;
            }
            catch (Exception ex)
            {
                Log.Error("Reload after process failure failed", ex);
            }
        }
        ReplaceWebView();
    }

    private void ReplaceWebView()
    {
        LosePage();
        var old = WebView;
        Root.Children.Remove(old);
        WebView = new WebView2 { DefaultBackgroundColor = PageBackground };
        Root.Children.Insert(0, WebView);
        try { old.Dispose(); }
        catch (Exception ex) { Log.Error("Disposing a crashed terminal view failed", ex); }
        _webInitStarted = IsLoaded;
        if (_webInitStarted) _ = InitializeWebViewAsync();
    }

    private void ShowOverlay(string text)
    {
        OverlayText.Text = text;
        OverlayText.Visibility = Visibility.Visible;
        WebView.Visibility = Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ page -> host

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_disposed) return;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var typeProp)) return;

            switch (typeProp.GetString())
            {
                case "ready":
                    OnPageReady(GetUInt(root, "cols"), GetUInt(root, "rows"));
                    break;
                case "drawn":
                    _output.Drawn(root.GetProperty("id").GetInt64());
                    _pageHidden = root.GetProperty("hidden").GetBoolean();
                    _pageFailures = 0;
                    SchedulePump();
                    break;
                case "input":
                    HandleInput(root.GetProperty("data").GetString() ?? "");
                    break;
                case "binary":
                    if (State == SessionState.Connected) Send(Encoding.Latin1.GetBytes(root.GetProperty("data").GetString() ?? ""));
                    break;
                case "resize":
                    _cols = Math.Max(1, GetUInt(root, "cols"));
                    _rows = Math.Max(1, GetUInt(root, "rows"));
                    _session?.Resize(_cols, _rows);
                    break;
                case "copy":
                    ClipboardHelper.SetText(root.GetProperty("text").GetString() ?? "");
                    break;
                case "paste":
                    var text = Core.Ssh.PasteText.Clean(ClipboardHelper.GetText()); // no hidden escape sequences
                    if (!string.IsNullOrEmpty(text)) Post(new { type = "paste", text });
                    break;
                case "title":
                    OnTitle(root.GetProperty("title").GetString() ?? "");
                    break;
                case "cwd":
                    OnOsc7(root.GetProperty("data").GetString() ?? "");
                    break;
                case "openLink":
                    OpenLink(root.GetProperty("uri").GetString());
                    break;
                case "fontSize":
                    var size = (int)GetUInt(root, "size");
                    if (size is >= 6 and <= 40) AppServices.Settings.TerminalFontSize = size;
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Error("Bad message from terminal page", ex);
        }
    }

    /// <summary>A Ctrl+clicked link, in the default browser. Only web addresses: the server picks the text.</summary>
    private static void OpenLink(string? uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
            return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Info($"Couldn't open {u.AbsoluteUri}: {ex.Message}"); }
    }

    private static uint GetUInt(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) && i > 0 ? (uint)i : 0;

    private void OnPageReady(uint cols, uint rows)
    {
        if (cols > 0) _cols = cols;
        if (rows > 0) _rows = rows;
        _webReady = true;
        OverlayText.Visibility = Visibility.Collapsed;
        WebView.Visibility = Visibility.Visible;

        _output.PageReady();
        SchedulePump();

        if (State == SessionState.Idle) _ = ConnectAsync();
        else _session?.Resize(_cols, _rows);

        if (IsVisible) FocusTerminal();
    }

    private void HandleInput(string data)
    {
        switch (State)
        {
            case SessionState.Connected:
                Send(Encoding.UTF8.GetBytes(data));
                break;
            case SessionState.Disconnected when data.Contains('\r'):
                _ = ConnectAsync();
                break;
        }
    }

    private void Send(byte[] data)
    {
        if (data.Length > SshTerminalSession.MaxQueuedInput)
        {
            AppendPending("\r\n");
            WriteLine(AnsiError, $"[That is more than {SshTerminalSession.MaxQueuedInput >> 20} MB at once. None of it was sent.]");
            return;
        }
        if (_session is null || _session.Write(data) || _inputRefused) return;
        _inputRefused = true; // say it once, not for every key
        AppendPending("\r\n");
        WriteLine(AnsiError, "[The server isn't reading, and too much input is already waiting for it. What you type or paste now is not sent.]");
    }

    private void OnInputResumed(SshTerminalSession session)
    {
        if (_disposed || !ReferenceEquals(session, _session) || !_inputRefused) return;
        _inputRefused = false;
        AppendPending("\r\n");
        WriteLine(AnsiInfo, "[The server is reading again. What you type is sent.]");
    }

    // ------------------------------------------------------------------ host -> page

    private bool Post(object message)
    {
        if (_disposed) return false;
        try
        {
            if (WebView.CoreWebView2 is not { } core) return false; // throws once the browser is gone
            core.PostWebMessageAsJson(JsonSerializer.Serialize(message));
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("PostWebMessage failed", ex);
            return false;
        }
    }

    private void AppendPending(string text)
    {
        _output.AddNow(text);
        SchedulePump();
    }

    private void WriteLine(string color, string text) => AppendPending($"{color}{text}{AnsiReset}\r\n");

    /// <summary>Any thread. Below input, so that a flood of output never keeps the window from reacting.</summary>
    private void SchedulePump()
    {
        if (Interlocked.Exchange(ref _pumpScheduled, 1) == 0) Dispatcher.BeginInvoke(Pump, DispatcherPriority.Background);
    }

    private void Pump()
    {
        Interlocked.Exchange(ref _pumpScheduled, 0);
        if (_disposed || !_output.TryTake(_pageHidden ? HiddenChunkSize : ChunkSize, out var id, out var chunk)) return;
        if (!Post(new { type = "output", id, data = chunk })) LosePage();
    }

    public void FocusTerminal()
    {
        if (_disposed) return;
        WebView.Focus();
        Post(new { type = "focus" });
    }

    public void ClearScreen() => Post(new { type = "clear" });

    // ------------------------------------------------------------------ SSH lifecycle

    public void Reconnect()
    {
        if (_disposed || State == SessionState.Connecting) return;
        if (_pageFailures > MaxPageFailures)
        {
            _pageFailures = 0;
            ReplaceWebView();
        }
        if (State == SessionState.Connected)
        {
            DisposeSession();
            AppendPending(TerminalModeReset);
            WriteLine(AnsiMuted, "[session closed – reconnecting]");
            SetState(SessionState.Disconnected);
        }
        _ = ConnectAsync();
    }

    public async Task ConnectAsync()
    {
        if (_disposed || State is SessionState.Connecting or SessionState.Connected) return;
        DisposeSession();
        SetState(SessionState.Connecting);
        _location = null; // a new shell starts in its home folder
        _shellHost = null;
        _hasOsc7 = false;
        _inputRefused = false;
        _lastLoad = null;
        _loadFailures = 0;

        var c = AppServices.Connections.Find(Connection.Id) ?? Connection; // as the login has it, also after a reload from disk
        if (_endpoint is not null && _endpoint != c.Endpoint) _login.ForgetPrompted(); // it was typed for the old host
        _endpoint = c.Endpoint;
        WriteLine(AnsiInfo, $"Connecting to {c.Endpoint}{(string.IsNullOrWhiteSpace(c.Proxy) ? "" : " via proxy")}…");

        SshConnectOptions? options;
        try
        {
            options = await _login.PrepareAsync(Window.GetWindow(this), includeTunnels: true);
        }
        catch (Exception ex)
        {
            if (!_disposed) Fail(SshConnector.DescribeError(ex));
            return;
        }
        if (_disposed) return;
        if (options is not null) _loginUser = options.Credential.Username;
        if (options is null)
        {
            WriteLine(AnsiMuted, "Login cancelled.");
            SetState(SessionState.Disconnected);
            WriteLine(AnsiPrompt, "Press Enter to reconnect.");
            return;
        }

        SshTerminalSession session;
        try
        {
            session = await _login.ConnectAsync(options, async verifier =>
            {
                var s = new SshTerminalSession(verifier);
                var cts = new CancellationTokenSource();
                s.Output += text =>
                {
                    if (_output.Add(text, cts.Token)) SchedulePump(); // waits while the page is behind
                };
                s.InputResumed += () => Dispatcher.BeginInvoke(() => OnInputResumed(s));
                s.Disconnected += reason => Dispatcher.BeginInvoke(() => OnSessionDisconnected(s, reason), DispatcherPriority.Normal);
                _session = s;
                _connectCts = cts;
                try
                {
                    await s.ConnectAsync(options, _cols, _rows, cts.Token);
                    return s;
                }
                catch
                {
                    if (_disposed || !ReferenceEquals(_session, s)) throw new OperationCanceledException();
                    DisposeSession();
                    throw;
                }
            }, notice => WriteLine(AnsiMuted, notice));
        }
        catch (OperationCanceledException)
        {
            return; // tab closed or reconnect started meanwhile
        }
        catch (Exception ex)
        {
            if (_disposed) return;
            Log.Info($"Connect to {c.Endpoint} failed: {ex.Message}");
            Fail(SshConnector.DescribeError(ex));
            return;
        }

        if (_disposed || !ReferenceEquals(_session, session))
        {
            session.Dispose();
            return;
        }
        foreach (var line in session.TunnelStatus)
            WriteLine(line.StartsWith("Tunnel failed", StringComparison.Ordinal) ? AnsiError : AnsiMuted, line);
        SetState(SessionState.Connected);
        if (_webReady) session.Resize(_cols, _rows); // the page may have reported its real size while we were connecting
        if (IsVisible) FocusTerminal();

        // After a dropped connection, go back to the folder the shell was in.
        if (_resumeFolder is { } folder && _resumeEndpoint == _endpoint && CdCommand(folder) is { } cd)
            session.Write(cd);
        _resumeFolder = null;
    }

    /// <summary>" cd ~/'my dir'" + Enter; the leading space keeps it out of most shells' history.</summary>
    private static string? CdCommand(string path)
    {
        if (path is "~" or "~/" || path.Any(char.IsControl)) return null;
        var prefix = path.StartsWith("~/", StringComparison.Ordinal) ? "~/" : "";
        var rest = path[prefix.Length..];
        var quoted = rest.Length == 0 ? "" : "'" + rest.Replace("'", "'\\''") + "'";
        return $" cd {prefix}{quoted}\r"; // paths start with / or ~, never "-"
    }

    private void Fail(string message)
    {
        WriteLine(AnsiError, message);
        SetState(SessionState.Disconnected);
        WriteLine(AnsiPrompt, "Press Enter to reconnect.");
    }

    private void OnSessionDisconnected(SshTerminalSession session, string reason)
    {
        if (_disposed || !ReferenceEquals(session, _session)) return;
        if (session.EndedCleanly && State == SessionState.Connected && AppServices.Settings.CloseTabOnExit)
        {
            DisposeSession();
            SetState(SessionState.Disconnected);
            CloseRequested?.Invoke(this, EventArgs.Empty);
            return;
        }
        AppendPending(TerminalModeReset);
        WriteLine(session.EndedCleanly ? AnsiInfo : AnsiError, reason);
        if (_location is { } last)
        {
            WriteLine(AnsiMuted, $"Last folder: {last.Path}");
            _resumeFolder = last.Path;
            _resumeEndpoint = _endpoint;
        }
        DisposeSession();
        SetState(SessionState.Disconnected);
        WriteLine(AnsiPrompt, "Press Enter to reconnect, or close the tab.");
    }

    private void SetState(SessionState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void DisposeSession()
    {
        _connectCts?.Cancel(); // also lets go of a session whose output is waiting to be drawn
        _connectCts = null;

        var session = _session;
        _session = null;
        if (session is null) return;
        // Disconnect can block briefly on the network; keep the UI responsive.
        Task.Run(session.Dispose);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DisposeSession();
        try { WebView.Dispose(); } catch { /* ignore */ }
    }
}
