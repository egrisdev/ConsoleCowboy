using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using ConsoleCowboy.Core;

namespace ConsoleCowboy.Tests;

/// <summary>One copy per data folder: who is first, and what a later start hands over.</summary>
public sealed class SingleInstanceTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("consolecowboy-instance-").FullName;
    private readonly List<Copy> _copies = new();

    public void Dispose()
    {
        foreach (var copy in _copies) copy.Close();
        Directory.Delete(_folder, recursive: true);
    }

    /// <summary>A copy of the app: its own thread, because that is what a mutex belongs to.</summary>
    private sealed class Copy
    {
        private readonly BlockingCollection<Action> _work = new();
        private readonly Thread _thread;
        private readonly SingleInstance _instance;

        public Copy(string folder)
        {
            _instance = new SingleInstance(folder);
            _thread = new Thread(() =>
            {
                foreach (var action in _work.GetConsumingEnumerable()) action();
            }) { IsBackground = true };
            _thread.Start();
        }

        public ConcurrentQueue<StartCommand> Received { get; } = new();

        public StartResult Start(params StartCommand[] commands) => Start(TimeSpan.Zero, null, commands);

        public StartResult Start(TimeSpan patience, Action<int>? beforeHandingOver, params StartCommand[] commands) =>
            On(() => _instance.Start(commands, patience, beforeHandingOver));

        public void Listen(Func<CancellationToken, Task>? before = null) => _instance.Listen(async (commands, cancel) =>
        {
            if (before is not null) await before(cancel);
            foreach (var c in commands) Received.Enqueue(c);
        });

        public void Close()
        {
            if (_work.IsAddingCompleted) return;
            On(() => { _instance.Dispose(); return true; });
            Crash();
        }

        /// <summary>Ends the thread without letting go of the mutex, as a crash would.</summary>
        public void Crash()
        {
            _work.CompleteAdding();
            _thread.Join();
        }

        private T On<T>(Func<T> func)
        {
            var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _work.Add(() =>
            {
                try { done.SetResult(func()); }
                catch (Exception ex) { done.SetException(ex); }
            });
            return done.Task.GetAwaiter().GetResult();
        }
    }

    private Copy NewCopy(string? folder = null)
    {
        var copy = new Copy(folder ?? _folder);
        _copies.Add(copy);
        return copy;
    }

    private string PipeName()
    {
        using var probe = new SingleInstance(_folder);
        return probe.PipeName;
    }

    private static async Task<bool> SendRawAsync(string pipeName, byte[] bytes)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(5000);
        try
        {
            await pipe.WriteAsync(bytes);
            return await pipe.ReadAsync(new byte[1]) == 1;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static byte[] Frame(string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var message = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(message, body.Length);
        body.CopyTo(message, 4);
        return message;
    }

    [Fact]
    public void SecondStart_HandsItsCommandsToTheFirst()
    {
        var first = NewCopy();
        Assert.Equal(StartResult.First, first.Start());
        first.Listen();

        int firstId = 0;
        var commands = new[] { new StartCommand(StartAction.Connect, "core-sw-01"), new StartCommand(StartAction.Run, "Switches \"ü\"") };
        Assert.Equal(StartResult.HandedOver, NewCopy().Start(TimeSpan.FromSeconds(5), id => firstId = id, commands));

        Assert.Equal(commands, first.Received);
        Assert.Equal(Environment.ProcessId, firstId); // so that it may come to the foreground
        Assert.Equal(StartResult.HandedOver, NewCopy().Start(TimeSpan.FromSeconds(5), null)); // and the next one, with nothing to open
    }

    [Fact]
    public void AnotherFolder_IsAnotherInstance()
    {
        Assert.Equal(StartResult.First, NewCopy().Start());
        Assert.Equal(StartResult.First, NewCopy(Path.Combine(_folder, "other")).Start());
    }

    [Fact]
    public void OtherWaysToTheSameFolder_AreTheSameInstance()
    {
        Assert.Equal(StartResult.First, NewCopy().Start());
        Assert.Equal(StartResult.NoAnswer, NewCopy(_folder.ToUpperInvariant() + "\\").Start());
        Assert.Equal(StartResult.NoAnswer, NewCopy(Path.Combine(_folder, "x", "..")).Start());
    }

    [Fact]
    public void ResolveLinks_FollowsAJunction()
    {
        var target = Directory.CreateDirectory(Path.Combine(_folder, "target")).FullName;
        Directory.CreateDirectory(Path.Combine(target, "data"));
        var link = Path.Combine(_folder, "link");
        using (var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true })!)
            mklink.WaitForExit();

        Assert.Equal(Path.Combine(target, "data"), SingleInstance.ResolveLinks(Path.Combine(link, "data")));
        Assert.Equal(Path.Combine(target, "not", "there"), SingleInstance.ResolveLinks(Path.Combine(link, "not", "there")));
        Directory.Delete(link);
    }

    [Fact]
    public void FirstCopyThatDoesNotListen_GivesNoAnswer_AndTheSecondDoesNotTakeOver()
    {
        Assert.Equal(StartResult.First, NewCopy().Start()); // still starting, say
        Assert.Equal(StartResult.NoAnswer, NewCopy().Start(new StartCommand(StartAction.Connect, "a")));
    }

    [Fact]
    public void AfterTheFirstCloses_OrCrashes_TheNextIsFirst()
    {
        var first = NewCopy();
        Assert.Equal(StartResult.First, first.Start());
        first.Listen();
        first.Close();

        var second = NewCopy();
        var third = NewCopy();
        Assert.Equal(StartResult.First, second.Start());
        Assert.Equal(StartResult.NoAnswer, third.Start()); // has the mutex open, so the crash leaves it abandoned
        second.Crash();
        Assert.Equal(StartResult.First, third.Start());
        third.Listen();
        Assert.Equal(StartResult.HandedOver, NewCopy().Start(TimeSpan.FromSeconds(5), null));
    }

    [Fact]
    public async Task FirstCopyThatIsClosing_IsWaitedFor()
    {
        var first = NewCopy();
        Assert.Equal(StartResult.First, first.Start());
        var closing = Task.Run(async () =>
        {
            await Task.Delay(700);
            first.Close();
        });
        Assert.Equal(StartResult.First, NewCopy().Start(TimeSpan.FromSeconds(10), null));
        await closing;
    }

    [Fact]
    public void FirstCopyThatIsTooBusy_NeverActsOnWhatItDidNotAnswer()
    {
        var first = NewCopy();
        Assert.Equal(StartResult.First, first.Start());
        first.Listen(cancel => Task.Delay(Timeout.Infinite, cancel)); // its window hangs

        Assert.Equal(StartResult.NoAnswer, NewCopy().Start(new StartCommand(StartAction.Connect, "a")));
        Assert.Empty(first.Received);
    }

    [Fact]
    public async Task Nonsense_IsNotAnswered_AndDoesNotStopTheNextStart()
    {
        var first = NewCopy();
        Assert.Equal(StartResult.First, first.Start());
        first.Listen();
        var name = PipeName();

        Assert.False(await SendRawAsync(name, Frame("not json")));
        Assert.False(await SendRawAsync(name, Frame("null")));
        Assert.False(await SendRawAsync(name, Frame("{\"args\":1}")));
        Assert.False(await SendRawAsync(name, [0xFF, 0xFF, 0xFF, 0x7F])); // claims 2 GB
        Assert.False(await SendRawAsync(name, [0xFF, 0xFF, 0xFF, 0xFF])); // claims -1
        using (var gone = new NamedPipeClientStream(".", name, PipeDirection.InOut)) gone.Connect(5000); // leaves without a word
        using var silent = new NamedPipeClientStream(".", name, PipeDirection.InOut);
        silent.Connect(5000); // stays without a word

        Assert.Equal(StartResult.HandedOver, NewCopy().Start(TimeSpan.FromSeconds(10), null, new StartCommand(StartAction.Files, "a")));
        Assert.Equal(new StartCommand(StartAction.Files, "a"), Assert.Single(first.Received));
    }

    [Fact]
    public void ThePipe_IsThisUsersOnly()
    {
        var first = NewCopy();
        Assert.Equal(StartResult.First, first.Start());
        first.Listen();

        using var client = new NamedPipeClientStream(".", PipeName(), PipeDirection.InOut);
        client.Connect(5000);
        using var identity = WindowsIdentity.GetCurrent();
        var rules = client.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();
        Assert.NotEmpty(rules);
        Assert.All(rules, r => Assert.True(r.IdentityReference.Equals(identity.User) || r.IdentityReference.Equals(identity.Owner)));
    }

    [Fact]
    public void TheMutex_IsThisUsersOnly_AndHoldsInAllTheirSessions()
    {
        Assert.Equal(StartResult.First, NewCopy().Start());
        using var probe = new SingleInstance(_folder);
        using var mutex = MutexAcl.OpenExisting("Global\\" + probe.MutexName, MutexRights.ReadPermissions);
        using var identity = WindowsIdentity.GetCurrent();
        var rules = mutex.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<MutexAccessRule>()
            .Where(r => r.MutexRights != MutexRights.ReadPermissions).ToList(); // administrators may look
        Assert.NotEmpty(rules);
        Assert.All(rules, r => Assert.Equal(identity.User, r.IdentityReference));
    }

    [Fact]
    public void Parse_ReadsTheCommandLine()
    {
        Assert.Equal(new[]
        {
            new StartCommand(StartAction.Connect, "a"),
            new StartCommand(StartAction.Files, "--b"),
            new StartCommand(StartAction.Run, "c"),
            new StartCommand(StartAction.Connect, "d"),
        }, StartCommand.Parse(["--connect", "a", "x", "--FILES", "--b", "/run", "c", "-c", "d", "--connect"]));
    }

    [Fact]
    public void Unpack_LetsOnlyPlausibleCommandsThrough()
    {
        string Json(params string?[] args) => JsonSerializer.Serialize(args);
        IReadOnlyList<StartCommand> Unpack(string json) => StartCommand.Unpack(Encoding.UTF8.GetBytes(json));

        Assert.Equal(new StartCommand(StartAction.Connect, "ok"), Assert.Single(Unpack(Json(
            "--connect", "ok", "--connect", "", "--connect", null, "--files", "two\nlines", "--run", new string('x', 300), "--exec", "calc"))));
        Assert.Equal(50, Unpack(Json(Enumerable.Repeat(new[] { "--connect", "a" }, 500).SelectMany(x => x).ToArray())).Count);
        Assert.Throws<JsonException>(() => Unpack("null"));
        Assert.Throws<JsonException>(() => Unpack("[1]"));
    }
}
