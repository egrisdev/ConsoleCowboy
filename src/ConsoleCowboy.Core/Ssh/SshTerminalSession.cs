using System.Net.Sockets;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace ConsoleCowboy.Core.Ssh;

/// <summary>
/// One interactive SSH shell. Output is decoded as UTF-8 (split multi-byte sequences are handled)
/// and raised on a background thread via <see cref="Output"/>. Tunnels in the options are opened with it.
/// Nothing here waits for the server on the caller's thread, except <see cref="Dispose"/>.
/// </summary>
public sealed class SshTerminalSession : IDisposable
{
    private readonly IHostKeyVerifier _hostKeyVerifier;
    private SshConnection<SshClient>? _connection;
    private ShellStream? _shell;
    private volatile string? _failure;
    private volatile bool _readEnded;
    private readonly AutoResetEvent _outputRead = new(false);
    private int _disconnectRaised;
    private int _disposed;
    private bool _started;

    public SshTerminalSession(IHostKeyVerifier hostKeyVerifier)
    {
        _hostKeyVerifier = hostKeyVerifier ?? throw new ArgumentNullException(nameof(hostKeyVerifier));
    }

    /// <summary>Input that may wait for a server that isn't reading (bytes).</summary>
    public const int MaxQueuedInput = 16 * 1024 * 1024;

    /// <summary>Output SSH.NET may hold unread before the connection stops receiving.</summary>
    private const int MaxUnreadOutput = 1024 * 1024;

    private readonly Queue<byte[]> _input = new();
    private long _inputBytes;
    private bool _inputFull;
    private bool _inputEnded;
    private (uint Columns, uint Rows)? _newSize;
    private bool _resizing;

    /// <summary>Decoded terminal output (background thread). A handler that waits holds the server back.</summary>
    public event Action<string>? Output;

    /// <summary>Raised when input is taken again after <see cref="Write(string)"/> refused some (background thread).</summary>
    public event Action? InputResumed;

    /// <summary>Raised once when the remote side closes or the connection drops (background thread), after all output that
    /// was received. Not raised when the session is disposed locally.</summary>
    public event Action<string>? Disconnected;

    /// <summary>True when the remote side ended the shell normally (e.g. the user typed <c>exit</c>), as opposed to an error or dropped connection.</summary>
    public bool EndedCleanly { get; private set; }

    /// <summary>One line per tunnel after connecting, e.g. "Tunnel open: local 127.0.0.1:8080 → db:5432".</summary>
    public IReadOnlyList<string> TunnelStatus { get; private set; } = Array.Empty<string>();

    /// <summary>What was agreed on with the server. Null until connected.</summary>
    public SshEncryption? Encryption { get; private set; }

    public bool IsConnected => _shell is not null && _connection?.Client.IsConnected == true && _disconnectRaised == 0 && _disposed == 0;

    public async Task ConnectAsync(SshConnectOptions options, uint columns, uint rows, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (_started) throw new InvalidOperationException("A session can only be connected once.");
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        _started = true;

        var connection = await SshConnector.ConnectAsync(options, _hostKeyVerifier, info => new SshClient(info),
            client => client.ErrorOccurred += (_, e) =>
            {
                // Errors during the handshake surface as the ConnectAsync exception instead, and a shell that already
                // ended isn't ended by this one.
                if (_shell is { CanWrite: true } shell) Fail(shell, SshConnector.DescribeError(e.Exception ?? new Exception("Unknown error.")));
            },
            cancellationToken).ConfigureAwait(false);
        _connection = connection;
        Encryption = SshEncryption.Of(connection.Client.ConnectionInfo);

        ShellStream shell; // the field is cleared if the session is disposed meanwhile
        try
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            _shell = shell = await Task.Run(
                () => connection.Client.CreateShellStream(options.TerminalType, Math.Max(columns, 1), Math.Max(rows, 1), 0, 0, 64 * 1024),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Teardown();
            throw new SshSessionException(SshConnector.DescribeError(ex), ex);
        }

        shell.DataReceived += (_, _) => HoldBackServer(shell);
        new Thread(() => ReadLoop(shell)) { IsBackground = true, Name = $"ssh-read {options.Host}" }.Start();
        new Thread(() => WriteLoop(shell)) { IsBackground = true, Name = $"ssh-write {options.Host}" }.Start();

        // Once output is being read: while it's held back, the server's answers to these aren't received either.
        TunnelStatus = StartTunnels(connection.Client, options.Tunnels);
    }

    /// <summary>Opens each tunnel; a tunnel that can't open (port in use, refused by server) is reported, not fatal.</summary>
    private static List<string> StartTunnels(SshClient client, IReadOnlyList<TunnelSpec> tunnels)
    {
        var status = new List<string>();
        foreach (var t in tunnels)
        {
            ForwardedPort port = t.Kind switch
            {
                TunnelKind.Local => new ForwardedPortLocal(t.BindHost, (uint)t.BindPort, t.Host, (uint)t.Port),
                TunnelKind.Remote => new ForwardedPortRemote(t.BindHost, (uint)t.BindPort, t.Host, (uint)t.Port),
                _ => new ForwardedPortDynamic(t.BindHost, (uint)t.BindPort),
            };
            try
            {
                client.AddForwardedPort(port);
                port.Start();
                status.Add($"Tunnel open: {t.Describe()}");
            }
            catch (Exception ex)
            {
                try { client.RemoveForwardedPort(port); } catch { /* ignore */ }
                try { port.Dispose(); } catch { /* ignore */ }
                status.Add($"Tunnel failed: {t.Describe()}: {SshConnector.DescribeError(ex)}");
            }
        }
        return status;
    }

    /// <summary>
    /// Asks the server which folder this session's shell is in (see <see cref="ShellDirectory.ProbeCommand"/>), on
    /// this same connection so it finds this tab's shell. Null when the server can't tell (not Linux, timeout).
    /// </summary>
    public async Task<string?> QueryCurrentDirectoryAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var client = _connection?.Client;
        if (client is null || !IsConnected) return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            // SSH.NET opens the channel on the calling thread, and waits for the server there whatever the token says.
            return await Task.Run(() => ProbeDirectoryAsync(client, cts.Token), cts.Token).WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static async Task<string?> ProbeDirectoryAsync(SshClient client, CancellationToken cancellationToken)
    {
        try
        {
            using var cmd = client.CreateCommand(ShellDirectory.ProbeCommand);
            await cmd.ExecuteAsync(cancellationToken).ConfigureAwait(false);
            return cmd.ExitStatus == 0 && ShellDirectory.TryParseProbe(cmd.Result, out var path) ? path : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Sends input, after everything written before it. Never waits. False when it was refused: see <see cref="Write(byte[])"/>.</summary>
    public bool Write(string text) => string.IsNullOrEmpty(text) || Write(Encoding.UTF8.GetBytes(text));

    /// <summary>
    /// Sends input, after everything written before it. Never waits. False when the server isn't reading and too much is
    /// already waiting for it: then this and everything after it is refused, until all that waits was sent (a command
    /// line must not arrive with a piece missing).
    /// </summary>
    public bool Write(byte[] data)
    {
        if (_shell is null || data.Length == 0 || _disconnectRaised != 0 || _disposed != 0) return true;
        lock (_input)
        {
            if (_inputEnded) return true;
            if (_inputFull) return false;
            if (_inputBytes + data.Length > MaxQueuedInput)
            {
                _inputFull = _inputBytes > 0;
                return false;
            }
            _input.Enqueue(data);
            _inputBytes += data.Length;
            Monitor.Pulse(_input);
            return true;
        }
    }

    /// <summary>Sends the queued input. If the server takes none for the connect timeout, the session ends.</summary>
    private void WriteLoop(ShellStream shell)
    {
        while (true)
        {
            byte[] data;
            lock (_input)
            {
                while (_input.Count == 0 && !_inputEnded) Monitor.Wait(_input);
                if (_inputEnded) return;
                data = _input.Dequeue();
            }
            try
            {
                shell.Write(data, 0, data.Length);
                shell.Flush();
            }
            catch (Exception ex)
            {
                if (ex is not ObjectDisposedException) Fail(shell, SshConnector.DescribeError(ex));
                return;
            }
            bool resumed;
            lock (_input)
            {
                _inputBytes -= data.Length;
                resumed = _inputFull && _inputBytes == 0;
                if (resumed) _inputFull = false;
            }
            if (resumed)
            {
                try { InputResumed?.Invoke(); } catch { /* never let a UI handler kill the write loop */ }
            }
        }
    }

    private void EndInput()
    {
        lock (_input)
        {
            _inputEnded = true;
            _input.Clear();
            Monitor.Pulse(_input);
        }
    }

    /// <summary>Tells the server the terminal's size (off the caller's thread: sending can wait for the network). The last size wins.</summary>
    public void Resize(uint columns, uint rows)
    {
        var shell = _shell;
        if (shell is null || columns == 0 || rows == 0 || !IsConnected) return;
        lock (_input)
        {
            _newSize = (columns, rows);
            if (_resizing) return;
            _resizing = true;
        }
        Task.Run(() =>
        {
            while (true)
            {
                (uint Columns, uint Rows) size;
                lock (_input)
                {
                    if (_newSize is not { } next)
                    {
                        _resizing = false;
                        return;
                    }
                    size = next;
                    _newSize = null;
                }
                try
                {
                    shell.ChangeWindowSize(size.Columns, size.Rows, 0, 0);
                }
                catch (Exception ex) when (ex is ObjectDisposedException or SshException or IOException or SocketException or InvalidOperationException)
                {
                    // The read loop will report the disconnect.
                }
            }
        });
    }

    /// <summary>
    /// Runs on SSH.NET's receiving thread after each piece of output. SSH.NET lets the server send more whether or not its
    /// output was read, and would keep it all in memory; so while the reader is behind, receive nothing (tunnels of this
    /// session wait too).
    /// </summary>
    private void HoldBackServer(ShellStream shell)
    {
        while (!_readEnded && _disposed == 0 && shell.Length > MaxUnreadOutput) _outputRead.WaitOne(TimeSpan.FromSeconds(1));
    }

    internal long UnreadBytes => _shell?.Length ?? 0;

    /// <summary>The connection is gone: the read loop passes on what was received and then reports it.</summary>
    private void Fail(ShellStream shell, string reason)
    {
        _failure ??= reason;
        Task.Run(() =>
        {
            try { shell.Dispose(); } catch { /* ignore */ }
        });
    }

    private void ReadLoop(ShellStream shell)
    {
        var buffer = new byte[32 * 1024];
        var decoder = new UTF8Encoding(false, false).GetDecoder();
        var chars = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];

        while (true)
        {
            int read;
            try
            {
                read = shell.Read(buffer, 0, buffer.Length);
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                _failure ??= SshConnector.DescribeError(ex);
                break;
            }

            if (read <= 0) break;
            _outputRead.Set();

            int count = decoder.GetChars(buffer, 0, read, chars, 0, flush: false);
            if (count > 0)
            {
                try { Output?.Invoke(new string(chars, 0, count)); }
                catch { /* never let a UI handler kill the read loop */ }
            }
        }

        _readEnded = true;
        _outputRead.Set();
        EndInput();
        EndedCleanly = _failure is null;
        RaiseDisconnected(_failure ?? "Connection closed by remote host.");
    }

    private void RaiseDisconnected(string reason)
    {
        if (_disposed != 0) return;
        if (Interlocked.Exchange(ref _disconnectRaised, 1) != 0) return;
        try { Disconnected?.Invoke(reason); } catch { /* ignore */ }
    }

    /// <summary>Kept for callers of the old API.</summary>
    public static string DescribeError(Exception ex) => SshConnector.DescribeError(ex);

    private void Teardown()
    {
        var shell = Interlocked.Exchange(ref _shell, null);
        var connection = Interlocked.Exchange(ref _connection, null);
        try { shell?.Dispose(); } catch { /* ignore */ }
        if (connection is not null)
        {
            foreach (var port in connection.Client.ForwardedPorts.ToList())
            {
                try { port.Stop(); } catch { /* ignore */ }
                try { port.Dispose(); } catch { /* ignore */ }
            }
            connection.Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _outputRead.Set(); // or the receiving thread, which closing the connection waits for, may still be held
        EndInput();
        Teardown();
    }
}
