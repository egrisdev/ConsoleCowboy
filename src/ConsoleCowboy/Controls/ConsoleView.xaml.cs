using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using ConsoleCowboy.Core.Bmc;
using ConsoleCowboy.Core.Credentials;
using ConsoleCowboy.Core.Models;
using ConsoleCowboy.Core.Ssh;
using ConsoleCowboy.Services;

namespace ConsoleCowboy.Controls;

/// <summary>
/// One server console tab: logs in to an HPE iLO or Dell iDRAC with the saved password and shows its HTML5 remote
/// console straight away (no web UI, no "launch console" link), in a browser inside the tab.
/// Web app connections (vSphere, ESXi, Proxmox…) use the same tab: signed in by Console Cowboy (Proxmox), or with the
/// login form filled in and sent once.
/// </summary>
public partial class ConsoleView : UserControl, ISessionView
{
    private readonly SessionLogin _login;
    private readonly bool _web;
    /// <summary>The login to fill in on the page, if any (once per connect).</summary>
    private LoginFill? _fill;
    /// <summary>The address of this connect. Every check of pages and certificates is against this one.</summary>
    private ConsoleTarget? _target;
    private ServerConsoleClient? _client;
    /// <summary>The address the browser was last opened on, and the files of it that Console Cowboy fetches itself.</summary>
    private ConsoleTarget? _opened;
    private string? _filter;
    private readonly List<Window> _popups = new();
    private CancellationTokenSource? _connectCts;
    private bool _webReady;
    private Task<bool>? _webInit;
    private bool _disposed;
    private bool _navigating;
    /// <summary>Private profile numbers of the open console tabs (console-1, console-2…): each tab gets one no other open tab uses.</summary>
    private static readonly HashSet<int> ProfilesInUse = new();
    private int _profile;
    private readonly Stopwatch _clock = new();
    /// <summary>The certificate waiting for "Trust and connect", and whose it is.</summary>
    private (BmcCertificateException Certificate, ConsoleTarget Target)? _pendingCertificate;

    public ConsoleView(Connection connection)
    {
        InitializeComponent();
        Connection = connection;
        _web = connection.IsWeb;
        _login = new SessionLogin(connection);
        ShowMessage($"Connecting to {connection.Endpoint}…", "", connecting: true);

        // Connect right away, also for tabs opened in the background.
        Dispatcher.BeginInvoke(() =>
        {
            if (!_disposed && State == SessionState.Idle) _ = ConnectAsync();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    public Connection Connection { get; }

    public string Kind => _web ? "Web" : "Console";

    /// <summary>"the console", or "the page" for a web app (in messages).</summary>
    private string Thing => _web ? "the page" : "the console";

    public SessionState State { get; private set; } = SessionState.Idle;

    public bool IsActive => State is SessionState.Connecting or SessionState.Connected;

    public event EventHandler? StateChanged;

    public event EventHandler? CloseRequested;

    /// <summary>
    /// The store's current copy of the connection, which the saved login also comes from: after a reload from disk this
    /// tab's own copy is out of date.
    /// </summary>
    private Connection Saved => AppServices.Connections.Find(Connection.Id) ?? Connection;

    private string Endpoint => _target?.Endpoint ?? Connection.Endpoint;

    // ------------------------------------------------------------------ connect

    public async Task ConnectAsync()
    {
        if (_disposed || State is SessionState.Connecting) return;
        SetState(SessionState.Connecting);
        _pendingCertificate = null;
        _fill = null;
        _clock.Restart();
        var target = ConsoleTarget.Of(Saved);
        if (_target is not null && _target != target) _login.ForgetPrompted(); // it was typed for the old host
        _target = target;
        ShowMessage($"Connecting to {Endpoint}…", "", connecting: true);

        ResolvedCredential? credential;
        try
        {
            credential = await _login.ResolveCredentialAsync(Window.GetWindow(this));
        }
        catch (Exception ex)
        {
            Fail("Couldn't connect", ex.Message);
            return;
        }
        if (_disposed) return;
        if (credential is null)
        {
            Fail("Not connected", "Login cancelled.");
            return;
        }
        if (ConsoleTarget.Of(Saved) != target)
        {
            // The login may be the new host's.
            Fail("Not connected", "The connection was edited meanwhile.");
            return;
        }

        _connectCts?.Dispose();
        var cts = _connectCts = new CancellationTokenSource();
        // A client per connect: it belongs to one address, and its only connection may be stuck.
        var previous = _client;
        var client = _client = new ServerConsoleClient(target.Host, target.Port, fingerprint => IsTrusted(target, fingerprint));
        // A reconnect replaces the earlier session (controllers allow only a few).
        if (previous is not null) await Task.WhenAny(CloseAsync(previous), Task.Delay(TimeSpan.FromSeconds(3)));
        bool Over() => _disposed || !ReferenceEquals(client, _client); // closed, or connecting again after the browser crashed
        if (Over()) return;

        // The browser starts while Console Cowboy signs in.
        var browser = EnsureWebViewAsync();
        ConsoleLaunch launch;
        try
        {
            ShowMessage($"Signing in to {Endpoint}…", "", connecting: true);
            launch = _web
                ? await client.PrepareWebAppAsync(credential.Username, credential.Password ?? "", cts.Token)
                : await client.PrepareAsync(credential.Username, credential.Password ?? "", cts.Token);
        }
        catch (BmcCertificateException ex)
        {
            if (!Over()) AskToTrust(ex, target);
            return;
        }
        catch (BmcException ex)
        {
            if (Over()) return;
            Log.Info($"Console {Endpoint}: {ex.Failure}: {ex.Message}");
            if (ex.Failure == BmcFailure.BadLogin)
            {
                _login.ForgetPrompted();
                Fail("Couldn't log in", ex.Message + " Check the username and password (Edit the connection), then connect again.");
            }
            else
            {
                Fail("Couldn't connect", ex.Message);
            }
            return;
        }
        catch (OperationCanceledException)
        {
            if (!Over()) Fail("Not connected", "Connection cancelled.");
            return;
        }
        catch (Exception ex)
        {
            Log.Error($"Console {Endpoint} failed", ex);
            if (!Over()) Fail("Couldn't connect", ex.Message);
            return;
        }
        if (Over()) return;
        if (!await browser || (!Over() && State != SessionState.Connecting))
        {
            _ = client.SignOutAsync(); // the browser couldn't start, or stopped (its message is showing): don't hold an iLO session
            return;
        }
        if (Over()) return;

        Log.Info($"{Kind} {Endpoint}: {launch.Product}, {(launch.WebPageOnly ? "web page" : launch.FillLogin ? "filling in its login" : _web ? "signed in" : "console")}" +
                 (launch.Notice is null ? "" : $" ({launch.Notice})"));
        // A filled-in form may still be refused (the page says so), so only a sign-in Console Cowboy saw succeed counts.
        // Nor may a login typed for this address be remembered for another one.
        if (!launch.WebPageOnly && !launch.FillLogin && ConsoleTarget.Of(Saved) == target) _login.MarkSucceeded();
        ShowNotice(launch.Notice);
        try
        {
            await ForgetPreviousAsync(target);
            if (Over()) return;
            Open(launch, target);
            _fill = launch.FillLogin ? new LoginFill(credential.Username, credential.Password ?? "") : null;
        }
        catch (Exception ex)
        {
            Log.Error($"Opening {Thing} of {Endpoint} failed", ex);
            if (!Over()) Fail($"Couldn't open {Thing}", ex.Message);
        }
    }

    /// <summary>Ends the client's session (an iLO has only a few) and lets go of it. Never throws.</summary>
    private static async Task CloseAsync(ServerConsoleClient client)
    {
        await client.SignOutAsync();
        client.Dispose();
    }

    /// <summary>
    /// Nothing of the server this tab showed before its connection was edited may reach the next one. Cookies and allowed
    /// certificates ignore the port, so two tunnels on localhost would share them.
    /// </summary>
    private async Task ForgetPreviousAsync(ConsoleTarget target)
    {
        if (_opened is null || _opened == target) return;
        ClosePopups();
        var core = WebView.CoreWebView2;
        core.CookieManager.DeleteAllCookies();
        await core.ClearServerCertificateErrorActionsAsync();
    }

    private void Open(ConsoleLaunch launch, ConsoleTarget target)
    {
        var core = WebView.CoreWebView2;
        _opened = target;
        // A controller page's own files come from the kept copies when the controller says they haven't changed (much faster).
        var filter = launch.Kind == BmcKind.Other ? null : target.BaseUri.AbsoluteUri + "*";
        if (filter != _filter)
        {
            if (_filter is not null) core.RemoveWebResourceRequestedFilter(_filter, CoreWebView2WebResourceContext.All);
            if (filter is not null) core.AddWebResourceRequestedFilter(filter, CoreWebView2WebResourceContext.All);
            _filter = filter;
        }
        foreach (var (name, value) in launch.Cookies)
        {
            var cookie = core.CookieManager.CreateCookie(name, value, launch.Url.Host, "/");
            cookie.IsSecure = true;
            core.CookieManager.AddOrUpdateCookie(cookie);
        }
        ShowMessage(_web ? $"Opening {Endpoint}…" : launch.WebPageOnly ? $"Opening {launch.Product}…" : $"Opening the {launch.Product} console…", "", connecting: true);
        _navigating = true;
        core.Navigate(launch.Url.AbsoluteUri);
    }

    private static bool IsTrusted(ConsoleTarget target, string fingerprint) =>
        AppServices.KnownHosts.Check(target.Host, target.Port, ServerConsoleClient.CertificateKeyType, fingerprint).Status == HostKeyStatus.Trusted;

    private void AskToTrust(BmcCertificateException cert, ConsoleTarget target)
    {
        _pendingCertificate = (cert, target);
        var check = AppServices.KnownHosts.Check(target.Host, target.Port, ServerConsoleClient.CertificateKeyType, cert.Fingerprint);
        SetState(SessionState.Disconnected);
        var changed = check.Status == HostKeyStatus.Changed;
        ShowMessage(
            changed ? $"{target.Endpoint} has a different certificate" : $"First connection to {target.Endpoint}",
            changed
                ? "Its certificate isn't the one you trusted before. That's expected after a firmware update, a reinstall or a new certificate; " +
                  "if none of those happened, someone may be in between. Trust the new one only if you expected the change."
                : "Its certificate isn't signed by an authority Windows knows, which is normal for iLO, iDRAC, ESXi and Proxmox. " +
                  "Console Cowboy will remember it and warn you if it ever changes.");
        // Some iLO 4 certificates carry a broken expiry date (shown as 1901): leave out dates that can't be right.
        FingerprintText.Text = $"{cert.Subject}\nSHA256:{cert.Fingerprint}" + (cert.NotAfter.Year >= 2000 ? $"\nValid until {cert.NotAfter:d}" : "");
        FingerprintText.Visibility = Visibility.Visible;
        TrustButton.Content = changed ? "Trust the new certificate" : "Trust and connect";
        TrustButton.Visibility = Visibility.Visible;
        ConnectButton.Visibility = Visibility.Collapsed;
        CancelButton.Visibility = Visibility.Collapsed;
        TrustButton.Focus();
    }

    private void Trust_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingCertificate is not var (cert, target)) return;
        _pendingCertificate = null;
        AppServices.KnownHosts.Trust(target.Host, target.Port, ServerConsoleClient.CertificateKeyType, cert.Fingerprint);
        Log.Info($"Console {target.Endpoint}: trusted certificate SHA256:{cert.Fingerprint}");
        _ = ConnectAsync();
    }

    // ------------------------------------------------------------------ browser

    /// <summary>Starts the browser once (again after a failed start); true when it's ready.</summary>
    private Task<bool> EnsureWebViewAsync()
    {
        if (_webInit is null || (_webInit.IsCompleted && !_webInit.Result)) _webInit = InitWebViewAsync();
        return _webInit;
    }

    private async Task<bool> InitWebViewAsync()
    {
        if (_webReady) return true;
        var view = WebView;
        CoreWebView2 core;
        try
        {
            var env = await AppServices.GetWebViewEnvironmentAsync();
            if (_disposed) return false;
            // A private (InPrivate) profile that no other open console uses: the session cookies and the console address
            // (which holds the session key) stay in memory and are gone when the tab closes, and two consoles never share
            // cookies (cookies ignore the port, so two iLOs through tunnels on localhost:8443 and :8444 would otherwise
            // mix). Numbers are reused, so there are never more profile folders than consoles open at once.
            if (_profile == 0)
            {
                _profile = 1;
                while (ProfilesInUse.Contains(_profile)) _profile++;
                ProfilesInUse.Add(_profile);
            }
            await view.EnsureCoreWebView2Async(env, BrowserOptions(env));
            core = view.CoreWebView2;
        }
        catch (WebView2RuntimeNotFoundException)
        {
            Fail($"Couldn't open {Thing}", "The Microsoft Edge WebView2 Runtime is required but was not found. " +
                 "Install it from https://go.microsoft.com/fwlink/p/?LinkId=2124703 and restart Console Cowboy.");
            return false;
        }
        catch (Exception ex)
        {
            if (_disposed || !ReferenceEquals(view, WebView)) return false;
            Log.Error("WebView2 initialisation failed (console)", ex);
            Fail($"Couldn't open {Thing}", ex.Message);
            return false;
        }
        if (_disposed || !ReferenceEquals(view, WebView)) return false;

        Guard(core);
        core.NavigationCompleted += OnNavigationCompleted;
        if (_web)
        {
            core.DOMContentLoaded += OnDomContentLoaded;
            core.WebMessageReceived += OnWebMessageReceived;
        }
        else
        {
            core.WebResourceRequested += OnWebResourceRequested;
        }
        // (Never log page titles or addresses: the first title is the address, which holds the session key.)
        core.WindowCloseRequested += (_, _) => CloseRequested?.Invoke(this, EventArgs.Empty);
        core.ProcessFailed += (_, e) =>
        {
            Log.Error($"WebView2 process failed (console): {e.ProcessFailedKind} ({e.Reason})", null);
            if (_disposed || !ReferenceEquals(view, WebView)) return;
            if (e.ProcessFailedKind is not (CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)) return;
            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited) Dispatcher.BeginInvoke(() => ReplaceWebView(view)); // not inside its own event
            Fail(_web ? "The page stopped" : "The console stopped", $"The browser inside this tab stopped. Connect again to reopen {Thing}.");
        };
        _webReady = true;
        return true;
    }

    private CoreWebView2ControllerOptions BrowserOptions(CoreWebView2Environment env)
    {
        var options = env.CreateCoreWebView2ControllerOptions();
        options.ProfileName = $"console-{_profile}";
        options.IsInPrivateModeEnabled = true;
        return options;
    }

    /// <summary>The settings and checks for everything that shows the controller: this tab, and its pop-ups.</summary>
    private void Guard(CoreWebView2 core)
    {
        var settings = core.Settings;
        settings.AreBrowserAcceleratorKeysEnabled = false; // F5, Ctrl+F… belong to the server, not the page
        settings.IsStatusBarEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        core.ServerCertificateErrorDetected += OnCertificateError;
        core.NavigationStarting += OnNavigationStarting;
        core.NewWindowRequested += OnNewWindowRequested;
    }

    /// <summary>A control whose browser process is gone stays dead: the next connect needs a new one.</summary>
    private void ReplaceWebView(WebView2 dead)
    {
        if (_disposed || !ReferenceEquals(dead, WebView)) return;
        ClosePopups();
        Root.Children.Remove(dead);
        WebView = new WebView2 { Visibility = Visibility.Hidden };
        Root.Children.Insert(0, WebView);
        _webReady = false;
        _webInit = null;
        _opened = null;
        _filter = null;
        try { dead.Dispose(); }
        catch (Exception ex) { Log.Error("Disposing a crashed console browser failed", ex); }
    }

    /// <summary>Each page of the web app, until the login has been filled in: fill it in if the page asks for it.</summary>
    private async void OnDomContentLoaded(object? sender, CoreWebView2DOMContentLoadedEventArgs e)
    {
        if (_disposed || sender is not CoreWebView2 core || _fill?.Script() is not { } script) return;
        try
        {
            if (_target?.IsLoginOrigin(core.Source) == true) await core.ExecuteScriptAsync(script);
        }
        catch (Exception ex)
        {
            Log.Info($"Web {Endpoint}: couldn't fill in the login: {ex.Message}");
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_target?.IsLoginOrigin(e.Source) != true) return;
        string? message;
        try { message = e.TryGetWebMessageAsString(); }
        catch (ArgumentException) { return; }
        if (_fill?.OnMessage(message) == true) Log.Info($"Web {Endpoint}: filled in the login");
    }

    private bool IsConsolePage(string? address) => _target?.IsPage(address) == true;

    /// <summary>The tab only ever shows the controller: a page can't send it to another site.</summary>
    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (IsConsolePage(e.Uri)) return;
        e.Cancel = true;
        Log.Info($"Console {Endpoint}: blocked a page from opening another site");
    }

    /// <summary>
    /// The controller's own pop-ups (help, virtual media…) may open, in a window with the same checks as this tab (the
    /// browser's own pop-up window has none); anything else is blocked.
    /// </summary>
    private async void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (_disposed || sender is not CoreWebView2 opener || !IsConsolePage(e.Uri) || e.Uri == "about:blank")
        {
            Log.Info($"Console {Endpoint}: blocked a pop-up to another site");
            return;
        }
        var deferral = e.GetDeferral();
        var view = new WebView2();
        var size = e.WindowFeatures.HasSize ? (e.WindowFeatures.Width, e.WindowFeatures.Height) : (1024u, 768u);
        var popup = new Window
        {
            Title = $"{Connection.DisplayName} – Console Cowboy",
            Width = Math.Clamp(size.Item1, 300u, 4000u),
            Height = Math.Clamp(size.Item2, 200u, 3000u),
            Content = view,
        };
        popup.Closed += (_, _) =>
        {
            _popups.Remove(popup);
            view.Dispose();
        };
        _popups.Add(popup);
        try
        {
            popup.Show(); // the browser needs its window
            await view.EnsureCoreWebView2Async(opener.Environment, BrowserOptions(opener.Environment));
            if (!_popups.Contains(popup)) return; // closed meanwhile, or the tab was
            var core = view.CoreWebView2;
            Guard(core);
            core.WindowCloseRequested += (_, _) => popup.Close();
            e.NewWindow = core;
        }
        catch (Exception ex)
        {
            Log.Error($"Console {Endpoint}: opening a pop-up failed", ex);
            popup.Close();
        }
        finally
        {
            try { deferral.Complete(); }
            catch (Exception ex) { Log.Info($"Console {Endpoint}: pop-up given up: {ex.Message}"); }
        }
    }

    private void ClosePopups()
    {
        foreach (var popup in _popups.ToList()) popup.Close();
    }

    private async void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (_disposed || _client is not { } client || e.Request.Method != "GET" ||
            !Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var url) || !ConsoleFileCache.IsStaticFile(url)) return;
        var deferral = e.GetDeferral();
        try
        {
            var file = await Task.Run(() => client.GetPageFileAsync(url, AppServices.ConsoleFiles));
            if (file is not null && !_disposed && sender is CoreWebView2 core)
            {
                e.Response = core.Environment.CreateWebResourceResponse(
                    new MemoryStream(file.Body, writable: false), 200, "OK", file.Headers);
            }
        }
        catch (Exception ex)
        {
            Log.Info($"Console {Endpoint}: page file from the controller: {ex.Message}");
        }
        finally
        {
            deferral.Complete(); // without a response the browser fetches the file itself
        }
    }

    /// <summary>The page uses the same certificate Console Cowboy checked (and the user trusted) while signing in.</summary>
    private void OnCertificateError(object? sender, CoreWebView2ServerCertificateErrorDetectedEventArgs e)
    {
        try
        {
            using var cert = e.ServerCertificate.ToX509Certificate2();
            var fingerprint = ServerConsoleClient.Fingerprint(cert);
            if (_target is { } target && target.IsSameHost(e.RequestUri) && IsTrusted(target, fingerprint))
            {
                e.Action = CoreWebView2ServerCertificateErrorAction.AlwaysAllow;
                return;
            }
            Log.Info($"Console {Endpoint}: refused certificate SHA256:{fingerprint} ({e.ErrorStatus})");
        }
        catch (Exception ex)
        {
            Log.Error("Console certificate check failed", ex);
        }
        e.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_disposed || !_navigating) return;
        _navigating = false;
        if (!e.IsSuccess)
        {
            Log.Info($"Console {Endpoint}: page didn't open ({e.WebErrorStatus}, HTTP {e.HttpStatusCode})");
            Fail($"Couldn't open {Thing}", e.WebErrorStatus switch
            {
                CoreWebView2WebErrorStatus.CertificateCommonNameIsIncorrect or CoreWebView2WebErrorStatus.CertificateExpired or
                    CoreWebView2WebErrorStatus.ClientCertificateContainsErrors or CoreWebView2WebErrorStatus.CertificateRevoked or
                    CoreWebView2WebErrorStatus.CertificateIsInvalid =>
                    "The page came with a certificate Console Cowboy hadn't checked. Connect again to see it.",
                CoreWebView2WebErrorStatus.Timeout or CoreWebView2WebErrorStatus.ConnectionAborted or CoreWebView2WebErrorStatus.ConnectionReset or
                    CoreWebView2WebErrorStatus.Disconnected or CoreWebView2WebErrorStatus.CannotConnect or CoreWebView2WebErrorStatus.HostNameNotResolved =>
                    $"{Endpoint} stopped answering.",
                _ => $"The page didn't load ({e.WebErrorStatus}).",
            });
            return;
        }
        Log.Info($"Console {Endpoint}: open after {_clock.Elapsed.TotalSeconds:0.0} s");
        Overlay.Visibility = Visibility.Collapsed;
        WebView.Visibility = Visibility.Visible;
        SetState(SessionState.Connected);
        if (IsVisible) FocusContent();
    }

    // ------------------------------------------------------------------ UI

    private void ShowMessage(string title, string text, bool connecting = false)
    {
        WebView.Visibility = Visibility.Hidden;
        Overlay.Visibility = Visibility.Visible;
        OverlayTitle.Text = title;
        OverlayText.Text = text;
        OverlayText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        FingerprintText.Visibility = Visibility.Collapsed;
        TrustButton.Visibility = Visibility.Collapsed;
        CancelButton.Visibility = connecting ? Visibility.Visible : Visibility.Collapsed;
        ConnectButton.Visibility = connecting ? Visibility.Collapsed : Visibility.Visible;
        BrowserButton.Visibility = connecting ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowNotice(string? text)
    {
        NoticeText.Text = text ?? "";
        NoticeBar.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void DismissNotice_Click(object sender, RoutedEventArgs e) => NoticeBar.Visibility = Visibility.Collapsed;

    private void Fail(string title, string text)
    {
        if (_disposed) return;
        _navigating = false;
        SetState(SessionState.Disconnected);
        ShowMessage(title, text);
    }

    private void SetState(SessionState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void FocusContent()
    {
        if (_disposed) return;
        if (State == SessionState.Connected) WebView.Focus();
        else if (TrustButton.IsVisible) TrustButton.Focus();
        else if (ConnectButton.IsVisible) ConnectButton.Focus();
    }

    /// <summary>Signs in again and reopens the console (a fresh session).</summary>
    public void Reconnect()
    {
        if (_disposed || State == SessionState.Connecting) return;
        try { WebView.CoreWebView2?.Navigate("about:blank"); } // its getter throws once the browser is gone
        catch (Exception ex) { Log.Info($"Console blank page: {ex.Message}"); }
        SetState(SessionState.Disconnected);
        _ = ConnectAsync();
    }

    private void Connect_Click(object sender, RoutedEventArgs e) => Reconnect();

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (State != SessionState.Connecting) return;
        _connectCts?.Cancel();
        if (_navigating)
        {
            try { WebView.CoreWebView2?.Stop(); } catch { /* ignore */ }
            Fail("Not connected", "Connection cancelled.");
        }
    }

    private void Browser_Click(object sender, RoutedEventArgs e)
    {
        var url = ConsoleTarget.Of(Saved).BaseUri.AbsoluteUri;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error($"Could not open {url}", ex); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _fill = null;
        _connectCts?.Cancel();
        var client = _client;
        _client = null;
        if (client is not null) _ = CloseAsync(client);
        ClosePopups();
        try { WebView.Dispose(); }
        catch (Exception ex) { Log.Error("Disposing the console browser failed", ex); }
        if (_profile > 0) ProfilesInUse.Remove(_profile);
    }
}
