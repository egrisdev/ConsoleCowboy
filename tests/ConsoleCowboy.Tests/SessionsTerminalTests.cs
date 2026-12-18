using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using ConsoleCowboy.Core.Credentials;
using ConsoleCowboy.Core.Ssh;

namespace ConsoleCowboy.Tests;

/// <summary>A terminal whose server doesn't read, or sends faster than the terminal draws.</summary>
[Collection("ssh")]
public sealed class SessionsTerminalTests
{
    private readonly TestSshServer _server;

    public SessionsTerminalTests(TestSshServer server) => _server = server;

    private SshConnectOptions Options(string user = "test") => new()
    {
        Host = "127.0.0.1",
        Port = _server.Port,
        Credential = new ResolvedCredential(user, "test", null, null),
        ConnectTimeout = TimeSpan.FromSeconds(10),
    };

    /// <summary>A session whose output is collected, optionally only once <see cref="Drawing"/> is set.</summary>
    private sealed class Terminal : IDisposable
    {
        private readonly StringBuilder _text = new();

        public Terminal()
        {
            Session.Output += s =>
            {
                Drawing.Wait();
                lock (_text) _text.Append(s);
            };
            Session.Disconnected += r =>
            {
                TextWhenDisconnected = Text;
                Disconnected.TrySetResult(r);
            };
        }

        public SshTerminalSession Session { get; } = new(new AcceptAnyHostKeyVerifier());
        public ManualResetEventSlim Drawing { get; } = new(true);
        public TaskCompletionSource<string> Disconnected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? TextWhenDisconnected { get; private set; }

        public string Text { get { lock (_text) return _text.ToString(); } }

        public async Task WaitForAsync(string needle, int seconds = 20)
        {
            var sw = Stopwatch.StartNew();
            while (!Text.Contains(needle, StringComparison.Ordinal))
            {
                if (sw.Elapsed.TotalSeconds > seconds) throw new TimeoutException($"No '{needle}' after {Text.Length} characters.");
                await Task.Delay(25);
            }
        }

        public void Dispose()
        {
            Drawing.Set();
            Session.Dispose();
        }
    }

    private async Task<Terminal> OpenAsync()
    {
        var t = new Terminal();
        await t.Session.ConnectAsync(Options(), 80, 24);
        await t.WaitForAsync("$ ");
        return t;
    }

    private static void AssertAllLines(string text, int lines)
    {
        int at = 0;
        for (int i = 1; i <= lines; i++)
        {
            var next = text.IndexOf($"line {i} ", at, StringComparison.Ordinal);
            Assert.True(next >= 0 && next - at < 200, $"line {i} is missing or out of order");
            at = next + 1;
        }
    }

    [Fact]
    public async Task Input_IsQueued_WhenTheServerIsntReading_AndArrivesInOrder()
    {
        using var t = await OpenAsync();
        t.Session.Write("sink 5000\r");
        await t.WaitForAsync("sinking");

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 800; i++)
        {
            var piece = Encoding.ASCII.GetBytes($"{i:D5}".PadRight(10_000, (char)('a' + i % 26))); // 8 MB in all: more than the server's window
            hash.AppendData(piece);
            t.Session.Write(piece);
        }
        t.Session.Write("\u0004");
        Assert.True(sw.Elapsed.TotalSeconds < 3, $"typing was held up for {sw.Elapsed.TotalSeconds:0.0} s");
        t.Session.Resize(100, 30); // must not be held up either
        Assert.True(sw.Elapsed.TotalSeconds < 3, $"resizing was held up for {sw.Elapsed.TotalSeconds:0.0} s");

        await t.WaitForAsync("sunk 8000000 " + Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), 30);
    }

    [Fact]
    public async Task Input_IsRefused_OnceTooMuchIsWaiting_UntilAllOfItWasSent()
    {
        using var t = await OpenAsync();
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        t.Session.InputResumed += () => resumed.TrySetResult();
        t.Session.Write("sink 3000\r");
        await t.WaitForAsync("sinking");

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var piece = new byte[1_000_000];
        long sent = 0;
        bool refused = false;
        for (int i = 0; i < 64 && !refused; i++)
        {
            Array.Fill(piece, (byte)('a' + i % 26));
            if (t.Session.Write(piece.ToArray()))
            {
                hash.AppendData(piece);
                sent += piece.Length;
            }
            else
            {
                refused = true;
            }
        }
        Assert.True(refused, "the queue has no limit");
        Assert.InRange(sent, 4_000_000, 2 * SshTerminalSession.MaxQueuedInput);
        Assert.False(t.Session.Write("x")); // it would fit, but what was typed just before it was lost

        await resumed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(t.Session.Write("\u0004"));
        await t.WaitForAsync($"sunk {sent} " + Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
    }

    [Fact]
    public async Task PasteThatCanNeverFit_IsRefused_WithoutStoppingInput()
    {
        using var t = await OpenAsync();
        Assert.False(t.Session.Write(new byte[SshTerminalSession.MaxQueuedInput + 1]));
        Assert.True(t.Session.Write("echo still-here\r"));
        await t.WaitForAsync("still-here\r\n");
    }

    [Fact]
    public async Task Output_HoldsTheServerBack_WhileItIsntDrawn_AndLosesNothing()
    {
        const int lines = 600_000; // 45 MB
        using var t = await OpenAsync();
        t.Drawing.Reset();
        t.Session.Write($"flood {lines}\r");
        await Task.Delay(3000);
        Assert.InRange(t.Session.UnreadBytes, 100_000, 4_000_000);

        t.Drawing.Set();
        await t.WaitForAsync($"line {lines} ", 60);
        AssertAllLines(t.Text, lines);
    }

    [Fact]
    public async Task Dispose_WhileOutputIsHeldBack_DoesntHang()
    {
        var t = await OpenAsync();
        t.Drawing.Reset();
        t.Session.Write("flood 200000\r");
        await Task.Delay(1500);
        var dispose = Task.Run(t.Session.Dispose);
        await dispose.WaitAsync(TimeSpan.FromSeconds(10));
        t.Drawing.Set();
        await Task.Delay(300);
        Assert.False(t.Disconnected.Task.IsCompleted);
    }

    [Theory]
    [InlineData("flood-exit")]
    [InlineData("flood-drop")]
    public async Task EverythingReceived_ComesBeforeTheDisconnect(string command)
    {
        const int lines = 100_000;
        using var t = await OpenAsync();
        t.Drawing.Reset();
        t.Session.Write($"{command} {lines}\r");
        await Task.Delay(1000);
        t.Drawing.Set();
        await t.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(30));
        AssertAllLines(t.TextWhenDisconnected!, lines);
        Assert.Contains(command == "flood-exit" ? "logout" : "dropped", t.TextWhenDisconnected);
        Assert.Equal(command == "flood-exit", t.Session.EndedCleanly);
    }

    [Fact]
    public async Task ServerLoad_IsReadOnTheTerminalsOwnConnection()
    {
        using var t = await OpenAsync();
        var first = await t.Session.RunAsync(HostLoad.Command, TimeSpan.FromSeconds(10));
        await Task.Delay(1500);
        var second = await t.Session.RunAsync(HostLoad.Command, TimeSpan.FromSeconds(10));
        Assert.True(HostLoad.TryParse(first, out var before), first);
        Assert.True(HostLoad.TryParse(second, out var now), second);
        Assert.Matches(@"^CPU \d+% · RAM [\d.]+ / [\d.]+ GB · Disk \d+% full$", HostLoad.Describe(before, now));
        Assert.Null(await t.Session.RunAsync("fail", TimeSpan.FromSeconds(10))); // a command that fails gives nothing
    }

    [Fact]
    public async Task FolderLookup_DoesntHoldUpItsCaller_AndKeepsItsTimeout()
    {
        using var session = new SshTerminalSession(new AcceptAnyHostKeyVerifier());
        await session.ConnectAsync(Options("stuck"), 80, 24);
        var sw = Stopwatch.StartNew();
        var lookup = session.RunAsync(ShellDirectory.ProbeCommand, TimeSpan.FromSeconds(1));
        Assert.True(sw.Elapsed.TotalSeconds < 0.5, $"the caller was held up for {sw.Elapsed.TotalSeconds:0.0} s");
        Assert.Null(await lookup);
        Assert.InRange(sw.Elapsed.TotalSeconds, 0.5, 4);
    }
}
