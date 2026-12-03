using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace ConsoleCowboy.Core;

public enum StartResult
{
    /// <summary>No other copy uses this data folder: go on.</summary>
    First,
    /// <summary>Another copy uses it and took over what this one was asked to open: exit.</summary>
    HandedOver,
    /// <summary>Another copy uses it but can't be reached (busy, starting, in another session): say so and exit.</summary>
    NoAnswer,
}

/// <summary>
/// Lets one copy of the app per Windows user work on a data folder: two would overwrite each other's settings, and the
/// second would work on a list of connections that the first is changing.
/// </summary>
/// <remarks>
/// A mutex says who was first. Windows lets go of it however that copy ends, a crash included. A named pipe brings the
/// commands of a later start to it. Both are open to this user only, and the pipe's client checks whose it is.
/// The mutex holds across the user's sessions on this PC; the pipe is the session's own, because a window in another
/// session can't be brought forward.
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class SingleInstance : IDisposable
{
    private const int MaxMessage = 64 * 1024;
    private static readonly TimeSpan ConnectTime = TimeSpan.FromMilliseconds(250);
    /// <summary>Longer than the other copy waits for its window, so that it never opens something after this one gave up.</summary>
    private static readonly TimeSpan AnswerTime = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ServeTime = TimeSpan.FromSeconds(3);

    private readonly CancellationTokenSource _stop = new();
    private Mutex? _mutex;
    private bool _owned;
    private NamedPipeServerStream? _pipe;

    internal string MutexName { get; }
    internal string PipeName { get; }

    public SingleInstance(string dataFolder)
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var me = Process.GetCurrentProcess();
        var key = $"{identity.User?.Value}|{ResolveLinks(dataFolder).ToUpperInvariant()}";
        MutexName = "ConsoleCowboy-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)), 0, 16);
        PipeName = $"{MutexName}-{me.SessionId}";
    }

    /// <summary>The folder a path leads to, so that two ways to it (a junction, a trailing backslash) count as one.</summary>
    internal static string ResolveLinks(string path)
    {
        path = Path.GetFullPath(path);
        var resolved = Path.GetPathRoot(path)!;
        foreach (var part in path[resolved.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            resolved = Path.Combine(resolved, part);
            try
            {
                if (Directory.ResolveLinkTarget(resolved, returnFinalTarget: true) is { } target) resolved = target.FullName;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Doesn't exist (yet), or can't be looked at: it stands for itself.
            }
        }
        return Path.TrimEndingDirectorySeparator(resolved);
    }

    /// <summary>
    /// Finds out whether this copy is the first one; if not, hands <paramref name="commands"/> to the one that is.
    /// Keeps trying for <paramref name="patience"/>, since the other copy may be just starting or just closing.
    /// Call it, and <see cref="Dispose"/>, on the same thread: a mutex belongs to a thread.
    /// </summary>
    /// <param name="beforeHandingOver">Gets the other copy's process id, to let it come to the foreground.</param>
    public StartResult Start(IReadOnlyList<StartCommand> commands, TimeSpan patience, Action<int>? beforeHandingOver = null)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            if (TryOwn()) return StartResult.First;
            if (HandOver(StartCommand.Pack(commands), beforeHandingOver)) return StartResult.HandedOver;
            if (waited.Elapsed >= patience) return StartResult.NoAnswer;
            Thread.Sleep(100);
        }
    }

    private bool TryOwn()
    {
        try
        {
            _mutex ??= new Mutex(initiallyOwned: false, MutexName, new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false });
            _owned = _mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            _owned = true; // the other copy crashed; the files are written whole, so there is nothing to repair
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or IOException)
        {
            // Someone holds the name who this process may not share it with (this user as administrator, say).
        }
        return _owned;
    }

    private bool HandOver(byte[] message, Action<int>? beforeHandingOver)
    {
        try
        {
            // Identification: whoever is at the other end learns who this is, but can't act as this user.
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            pipe.Connect(ConnectTime);
            if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var serverId)) beforeHandingOver?.Invoke((int)serverId);
            using var timeout = new CancellationTokenSource(AnswerTime);
            return Task.Run(async () =>
            {
                var length = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(length, message.Length);
                await pipe.WriteAsync(length, timeout.Token);
                await pipe.WriteAsync(message, timeout.Token);
                return await pipe.ReadAsync(length.AsMemory(0, 1), timeout.Token) == 1;
            }).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Takes the commands of later starts, until disposed. <paramref name="handle"/> runs on a background thread and must
    /// not act any more once its token is cancelled: the other copy then tells its user that this one didn't answer.
    /// </summary>
    /// <exception cref="IOException">Something else has the pipe's name.</exception>
    /// <exception cref="UnauthorizedAccessException">As above.</exception>
    public void Listen(Func<IReadOnlyList<StartCommand>, CancellationToken, Task> handle)
    {
        _pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, maxNumberOfServerInstances: 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
        var pipe = _pipe;
        _ = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    await pipe.WaitForConnectionAsync(_stop.Token);
                    await ServeAsync(pipe, handle, _stop.Token);
                }
                catch
                {
                    // Left early, took too long, sent nonsense: it gets no answer, and the next one its turn.
                    await Task.Delay(50);
                }
                try { pipe.Disconnect(); } catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
            }
        });
    }

    private static async Task ServeAsync(NamedPipeServerStream pipe, Func<IReadOnlyList<StartCommand>, CancellationToken, Task> handle, CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(ServeTime); // a client that hangs mustn't block the next one
        var lengthBytes = new byte[4];
        await pipe.ReadExactlyAsync(lengthBytes, timeout.Token);
        int length = BinaryPrimitives.ReadInt32LittleEndian(lengthBytes);
        if (length is < 0 or > MaxMessage) return;
        var message = new byte[length];
        await pipe.ReadExactlyAsync(message, timeout.Token);
        await handle(StartCommand.Unpack(message), timeout.Token);

        // Done, so it must be answered even if that took all the time there was.
        using var answer = CancellationTokenSource.CreateLinkedTokenSource(stop);
        answer.CancelAfter(TimeSpan.FromSeconds(1));
        await pipe.WriteAsync(new byte[] { 1 }, answer.Token);
        await pipe.ReadAtLeastAsync(lengthBytes, 1, throwOnEndOfStream: false, answer.Token); // until the client leaves, since disconnecting drops an unread answer
    }

    public void Dispose()
    {
        _stop.Cancel();
        _pipe?.Dispose();
        if (_owned)
        {
            _owned = false;
            _mutex!.ReleaseMutex();
        }
        _mutex?.Dispose();
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafeHandle pipe, out uint serverProcessId);
}
