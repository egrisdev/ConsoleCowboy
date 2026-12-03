using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ConsoleCowboy.Core.Credentials;
using ConsoleCowboy.Core.Ssh;

namespace ConsoleCowboy.Tests;

/// <summary>Starts tools/testserver/edge.js: an in-memory Unix-like server that plays the awkward cases.</summary>
public sealed class EdgeServer : IDisposable
{
    private readonly Process _process;

    public EdgeServer()
    {
        var script = Path.Combine(TestSshServer.FindRepoRoot(), "tools", "testserver", "edge.js");
        _process = Process.Start(new ProcessStartInfo("node", $"\"{script}\" 0")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("Could not start node.");
        var ready = new TaskCompletionSource();
        _process.OutputDataReceived += (_, e) =>
        {
            if (Regex.Match(e.Data ?? "", @"listening on 127\.0\.0\.1:(\d+)") is not { Success: true } m) return;
            Port = int.Parse(m.Groups[1].Value);
            ready.TrySetResult();
        };
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        if (!ready.Task.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Edge server did not start.");
    }

    public int Port { get; private set; }

    public void Dispose()
    {
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch { }
        _process.Dispose();
    }
}

/// <summary>Uploads, downloads and deletes when something goes wrong: nothing of the user's may get lost, and Cancel must work.</summary>
public sealed class TransferTests : IClassFixture<EdgeServer>, IDisposable
{
    private static readonly AcceptAnyHostKeyVerifier Any = new();
    private const int Big = 4 * 1024 * 1024;

    private readonly EdgeServer _server;
    private readonly string _work = Directory.CreateTempSubdirectory("consolecowboy-transfer-").FullName;

    public TransferTests(EdgeServer server) => _server = server;

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch { }
    }

    // ------------------------------------------------------------------ helpers

    private sealed record Node(string Path, string? Type = null, string? Mode = null, int? Uid = null, int? Gid = null,
        string? Text = null, string? Target = null, long? Size = null, int? Id = null);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private SshConnectOptions Options(string user) => new()
    {
        Host = "127.0.0.1",
        Port = _server.Port,
        Credential = new ResolvedCredential(user, "any", null, null),
        ConnectTimeout = TimeSpan.FromSeconds(30),
    };

    /// <summary>Sets up this user's file system and opens it over SFTP.</summary>
    private async Task<(SftpSession Sftp, string User)> OpenAsync(string flags, params Node[] files)
    {
        var user = $"{flags}-{Guid.NewGuid():N}";
        await SeedAsync(user, files);
        return (await SftpSession.ConnectAsync(Options(user), Any), user);
    }

    private async Task SeedAsync(string user, params Node[] files)
    {
        var json = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(files, Json)));
        var result = await SshCommandRunner.RunAsync(Options(user), Any, "seed " + json, TimeSpan.FromSeconds(20));
        Assert.True(result.Succeeded, result.CombinedOutput);
    }

    private async Task<Dictionary<string, Node>> DumpAsync(string user)
    {
        var result = await SshCommandRunner.RunAsync(Options(user), Any, "dump", TimeSpan.FromSeconds(20));
        return JsonSerializer.Deserialize<List<Node>>(result.Output, Json)!.ToDictionary(n => n.Path);
    }

    private string Local(string name, string text)
    {
        var path = Path.Combine(_work, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private string LocalBig(string name, int size = Big)
    {
        var path = Path.Combine(_work, name);
        File.WriteAllBytes(path, new byte[size]);
        return path;
    }

    /// <summary>Cancels once some of the data is on its way.</summary>
    private static (IProgress<TransferProgress>, CancellationTokenSource) CancelPartway()
    {
        var cts = new CancellationTokenSource();
        return (new Sync(p => { if (p.BytesDone > 300_000) cts.Cancel(); }), cts);
    }

    private sealed class Sync(Action<TransferProgress> report) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) => report(value);
    }

    private static async Task Within(double seconds, Task task, string what)
    {
        if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(seconds))) != task)
            Assert.Fail($"{what}: still running after {seconds} s");
    }

    private static RemoteEntry Folder(string path) => new(path[(path.LastIndexOf('/') + 1)..], path, true, false, 0, default, "");

    private string[] LocalFiles() =>
        Directory.GetFiles(_work, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(_work, f)).Order().ToArray();

    // ------------------------------------------------------------------ upload: the server's original survives

    [Theory]
    [InlineData("resolve+posix")]
    [InlineData("resolve")]          // no posix-rename
    [InlineData("resolve+locks")]    // open files can't be removed
    public async Task CancelledUpload_LeavesTheOriginal_AndNothingElse(string flags)
    {
        var (sftp, user) = await OpenAsync(flags, new Node("/app.conf", Text: "original"));
        using var _ = sftp;
        var (progress, cts) = CancelPartway();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sftp.UploadAsync([LocalBig("app.conf")], "/", progress, cts.Token));

        var files = await DumpAsync(user);
        Assert.Equal(["/", "/app.conf"], files.Keys.Order());
        Assert.Equal("original", files["/app.conf"].Text);
        Assert.Single(await sftp.ListAsync("/")); // and the session still works
    }

    [Fact]
    public async Task CancelledUpload_OfANewFile_LeavesNothing()
    {
        var (sftp, user) = await OpenAsync("resolve+posix+locks");
        using var _ = sftp;
        var (progress, cts) = CancelPartway();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sftp.UploadAsync([LocalBig("new.bin")], "/", progress, cts.Token));

        Assert.Equal(["/"], (await DumpAsync(user)).Keys);
    }

    [Fact]
    public async Task FailedUpload_LeavesTheOriginal_AndNothingElse()
    {
        var (sftp, user) = await OpenAsync("resolve+posix+full", new Node("/app.conf", Text: "original"));
        using var _ = sftp;

        await Assert.ThrowsAsync<SshSessionException>(() => sftp.UploadAsync([LocalBig("app.conf")], "/", null));

        var files = await DumpAsync(user);
        Assert.Equal(["/", "/app.conf"], files.Keys.Order());
        Assert.Equal("original", files["/app.conf"].Text);
    }

    [Fact]
    public async Task ConnectionCutDuringUpload_LeavesTheOriginal()
    {
        var (sftp, user) = await OpenAsync("resolve+posix+drop", new Node("/app.conf", Text: "original"));
        using var _ = sftp;

        await Assert.ThrowsAsync<SshSessionException>(() => sftp.UploadAsync([LocalBig("app.conf")], "/", null));

        Assert.Equal("original", (await DumpAsync(user))["/app.conf"].Text);
    }

    [Theory]
    [InlineData("resolve+posix")]
    [InlineData("resolve")]
    public async Task Upload_ReplacesTheWholeFile_AndKeepsItsPermissionsAndGroup(string flags)
    {
        var (sftp, user) = await OpenAsync(flags, new Node("/app.conf", Mode: "2640", Gid: 50, Text: "a long original text"));
        using var _ = sftp;
        var before = (await DumpAsync(user))["/app.conf"].Id;

        await sftp.UploadAsync([Local("app.conf", "new")], "/", null);

        var files = await DumpAsync(user);
        Assert.NotEqual(before, files["/app.conf"].Id); // a new file took its place, rather than the old one being rewritten
        Assert.Equal(["/", "/app.conf"], files.Keys.Order());
        Assert.Equal(("new", "2640", 1000, 50), (files["/app.conf"].Text, files["/app.conf"].Mode, files["/app.conf"].Uid, files["/app.conf"].Gid));
    }

    [Theory]
    [InlineData("resolve+posix")]
    [InlineData("posix")] // a server that doesn't say where links lead
    [InlineData("resolve")]
    public async Task Upload_OverALink_ReplacesWhatItPointsAt(string flags)
    {
        var (sftp, user) = await OpenAsync(flags,
            new Node("/etc/real.conf", Text: "original"), new Node("/app.conf", Type: "link", Target: "etc/real.conf"));
        using var _ = sftp;

        await sftp.UploadAsync([Local("app.conf", "new")], "/", null);

        var files = await DumpAsync(user);
        Assert.Equal(["/", "/app.conf", "/etc", "/etc/real.conf"], files.Keys.Order());
        Assert.Equal("link", files["/app.conf"].Type);
        Assert.Equal("new", files["/etc/real.conf"].Text);
    }

    [Fact]
    public async Task CancelledUpload_OverALink_LeavesBoth()
    {
        var (sftp, user) = await OpenAsync("posix",
            new Node("/etc/real.conf", Text: "original"), new Node("/app.conf", Type: "link", Target: "etc/real.conf"));
        using var _ = sftp;
        var (progress, cts) = CancelPartway();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sftp.UploadAsync([LocalBig("app.conf")], "/", progress, cts.Token));

        var files = await DumpAsync(user);
        Assert.Equal("link", files["/app.conf"].Type);
        Assert.Equal("original", files["/etc/real.conf"].Text);
        Assert.Equal(4, files.Count);
    }

    /// <summary>The folder is root's, only the file itself may be written: it's written in place, and put back if that stops.</summary>
    [Fact]
    public async Task Upload_IntoAFolderThatTakesNoNewFiles_WritesTheFileItself()
    {
        var (sftp, user) = await OpenAsync("resolve+posix", new Node("/etc", "dir", "755", 0, 0),
            new Node("/etc/app.conf", Mode: "666", Uid: 0, Gid: 0, Text: "a long original text"));
        using var _ = sftp;

        await sftp.UploadAsync([Local("app.conf", "new")], "/etc", null);
        var files = await DumpAsync(user);
        Assert.Equal(("new", "666", 0), (files["/etc/app.conf"].Text, files["/etc/app.conf"].Mode, files["/etc/app.conf"].Uid));

        var before = Directory.GetFiles(Path.GetTempPath(), "console-cowboy-*");
        var (progress, cts) = CancelPartway();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sftp.UploadAsync([LocalBig("app.conf")], "/etc", progress, cts.Token));

        files = await DumpAsync(user);
        Assert.Equal("new", files["/etc/app.conf"].Text);
        Assert.Equal(["/", "/etc", "/etc/app.conf"], files.Keys.Order());
        Assert.Empty(Directory.GetFiles(Path.GetTempPath(), "console-cowboy-*").Except(before));
    }

    /// <summary>Some devices close the connection right after the last byte: the copy is complete all the same.</summary>
    [Fact]
    public async Task Scp_ACopyThatEndsJustAfterTheConnectionDropped_Succeeded()
    {
        var copying = new TaskCompletionSource();
        var finish = ScpTransfer.FinishAsync(copying.Task, Task.FromException(new IOException("closed")), CancellationToken.None);
        await Task.Delay(100);
        copying.SetResult();
        await finish;
    }

    [Fact]
    public async Task Scp_ACopyThatDoesNotEndAfterADrop_Fails_OrIsCancelled()
    {
        var never = new TaskCompletionSource();
        var dropped = Task.FromException(new IOException("closed"));
        await Assert.ThrowsAsync<IOException>(() => ScpTransfer.FinishAsync(never.Task, dropped, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)));
        using var cts = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ScpTransfer.FinishAsync(never.Task, dropped, cts.Token));
    }

    [Fact]
    public async Task Upload_InPlace_OverAFileWithAVeryLongName()
    {
        var name = new string('n', 240) + ".conf";
        var (sftp, user) = await OpenAsync("resolve+posix", new Node("/etc", "dir", "755", 0, 0),
            new Node("/etc/" + name, Mode: "666", Uid: 0, Gid: 0, Text: "original"));
        using var _ = sftp;

        await sftp.UploadAsync([Local(name, "new")], "/etc", null);

        Assert.Equal("new", (await DumpAsync(user))["/etc/" + name].Text);
    }

    [Theory]
    [InlineData("drop")]      // the connection is lost
    [InlineData("mutewrite")] // the server goes silent, and the user cancels
    public async Task WritingTheFileItself_IfItCantBePutBack_SaysWhereTheOriginalIs(string flags)
    {
        var (sftp, _) = await OpenAsync("resolve+posix+" + flags, new Node("/etc", "dir", "755", 0, 0),
            new Node("/etc/app.conf", Mode: "666", Uid: 0, Gid: 0, Text: "original"));
        using var __ = sftp;
        sftp.CancelPatience = TimeSpan.FromSeconds(1);
        using var cts = new CancellationTokenSource(flags == "drop" ? 60_000 : 1500);

        var upload = sftp.UploadAsync([LocalBig("app.conf", 300_000)], "/etc", null, cts.Token);
        await Within(10, upload.ContinueWith(_ => { }), flags);

        var message = Assert.IsType<SshSessionException>(upload.Exception!.InnerException).Message;
        var kept = Regex.Match(message, @"computer: (.*app.conf)").Groups[1].Value;
        Assert.True(File.Exists(kept), message);
        Assert.Equal("original", File.ReadAllText(kept));
        File.Delete(kept);
    }

    /// <summary>Replacing it with a new file would hand another user's file to this login.</summary>
    [Fact]
    public async Task Upload_OverAnotherUsersFile_KeepsItsOwner()
    {
        var (sftp, user) = await OpenAsync("resolve+posix", new Node("/app.conf", Mode: "664", Uid: 0, Gid: 50, Text: "original"));
        using var _ = sftp;

        await sftp.UploadAsync([Local("app.conf", "new")], "/", null);

        var files = await DumpAsync(user);
        Assert.Equal(["/", "/app.conf"], files.Keys.Order());
        Assert.Equal(("new", 0, 50, "664"), (files["/app.conf"].Text, files["/app.conf"].Uid, files["/app.conf"].Gid, files["/app.conf"].Mode));
    }

    /// <summary>It isn't this login's to change; replacing it by renaming would get around that.</summary>
    [Fact]
    public async Task Upload_OverAFileThatMayNotBeWritten_IsRefused()
    {
        var (sftp, user) = await OpenAsync("resolve+posix", new Node("/app.conf", Mode: "644", Uid: 0, Gid: 0, Text: "original"));
        using var _ = sftp;

        await Assert.ThrowsAsync<SshSessionException>(() => sftp.UploadAsync([Local("app.conf", "new")], "/", null));

        var files = await DumpAsync(user);
        Assert.Equal(["/", "/app.conf"], files.Keys.Order());
        Assert.Equal("original", files["/app.conf"].Text);
    }

    /// <summary>A switch whose "files" are fixed slots takes no temporary file.</summary>
    [Fact]
    public async Task Upload_ToAServerWithFixedNames_StillWorks()
    {
        var (sftp, user) = await OpenAsync("fixednames", new Node("/cfg/startup-config", Text: "a long original text"));
        using var _ = sftp;

        await sftp.UploadAsync([Local("startup-config", "new")], "/cfg", null);

        Assert.Equal("new", (await DumpAsync(user))["/cfg/startup-config"].Text);
    }

    /// <summary>The file is written in place instead.</summary>
    [Theory]
    [InlineData("resolve+posix+badswap")]
    [InlineData("resolve+badswap")] // the original was already moved aside, and comes back
    public async Task Upload_ToAServerThatRefusesTheSwap_StillWorks(string flags)
    {
        var (sftp, user) = await OpenAsync(flags, new Node("/app.conf", Text: "a long original text"));
        using var _ = sftp;
        var before = (await DumpAsync(user))["/app.conf"].Id;

        await sftp.UploadAsync([Local("app.conf", "new")], "/", null);

        var files = await DumpAsync(user);
        Assert.Equal(before, files["/app.conf"].Id);
        Assert.Equal(["/", "/app.conf"], files.Keys.Order());
        Assert.Equal("new", files["/app.conf"].Text);
    }

    [Fact]
    public async Task WithoutPosixRename_ASwapThatCantBeUndone_SaysWhereBothVersionsAre()
    {
        var (sftp, user) = await OpenAsync("resolve+badswap+badrestore", new Node("/app.conf", Text: "original"));
        using var _ = sftp;

        var ex = await Assert.ThrowsAsync<SshSessionException>(() => sftp.UploadAsync([Local("app.conf", "new")], "/", null));

        var files = await DumpAsync(user);
        var old = files.Values.Single(f => f.Text == "original");
        var @new = files.Values.Single(f => f.Text == "new");
        Assert.Contains(old.Path, ex.Message);
        Assert.Contains(@new.Path, ex.Message);
    }

    [Fact]
    public async Task Upload_OverAFolderOrADevice_IsRefused()
    {
        var (sftp, user) = await OpenAsync("resolve+posix", new Node("/app", "dir"), new Node("/pipe", "fifo"));
        using var _ = sftp;

        await Within(10, Assert.ThrowsAsync<SshSessionException>(() => sftp.UploadAsync([Local("app", "x")], "/", null)), "over a folder");
        await Within(10, Assert.ThrowsAsync<SshSessionException>(() => sftp.UploadAsync([Local("pipe", "x")], "/", null)), "over a pipe");

        Assert.Equal(["/", "/app", "/pipe"], (await DumpAsync(user)).Keys.Order());
    }

    [Fact]
    public async Task Upload_OfManyFiles_LeavesNoTemporaryNames()
    {
        var (sftp, user) = await OpenAsync("resolve+posix", new Node("/tree/sub/3.txt", Text: "old"));
        using var _ = sftp;
        for (int i = 0; i < 12; i++) Local($@"tree\sub\{i}.txt", $"{i}");
        Local(@"tree\empty.txt", "");

        await sftp.UploadAsync([Path.Combine(_work, "tree")], "/", null);

        var files = await DumpAsync(user);
        Assert.Equal(12 + 1 + 3, files.Count);
        Assert.All(Enumerable.Range(0, 12), i => Assert.Equal($"{i}", files[$"/tree/sub/{i}.txt"].Text));
    }

    // ------------------------------------------------------------------ asking before replacing

    private sealed class Asked(ReplaceChoice answer)
    {
        public List<(string[] Existing, int Total)> Questions { get; } = new();

        public ReplaceChoice Ask(IReadOnlyList<string> existing, int total)
        {
            Questions.Add((existing.Order().ToArray(), total));
            return answer;
        }
    }

    [Theory]
    [InlineData(ReplaceChoice.Replace)]
    [InlineData(ReplaceChoice.Skip)]
    [InlineData(ReplaceChoice.Cancel)]
    public async Task Upload_AsksOnce_AboutAllFilesInTheWay(ReplaceChoice answer)
    {
        var (sftp, user) = await OpenAsync("resolve+posix", new Node("/one.txt", Text: "old 1"), new Node("/tree/two.txt", Text: "old 2"));
        using var _ = sftp;
        var asked = new Asked(answer);
        string[] upload = [Local("one.txt", "new 1"), Path.Combine(_work, "tree"), Local("three.txt", "new 3")];
        Local(@"tree\two.txt", "new 2");
        Local(@"tree\four.txt", "new 4");

        var run = sftp.UploadAsync(upload, "/", null, default, asked.Ask);
        if (answer == ReplaceChoice.Cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        else Assert.Equal(answer == ReplaceChoice.Skip ? 2 : 0, (await run).Count);

        var (existing, total) = Assert.Single(asked.Questions);
        Assert.Equal(["/one.txt", "/tree/two.txt"], existing);
        Assert.Equal(4, total);
        var files = await DumpAsync(user);
        Assert.Equal(answer == ReplaceChoice.Replace ? "new 1" : "old 1", files["/one.txt"].Text);
        Assert.Equal(answer == ReplaceChoice.Replace ? "new 2" : "old 2", files["/tree/two.txt"].Text);
        Assert.Equal(answer != ReplaceChoice.Cancel, files.ContainsKey("/three.txt") && files.ContainsKey("/tree/four.txt"));
    }

    [Fact]
    public async Task Upload_AsksNothing_WhenNothingIsInTheWay()
    {
        var (sftp, _) = await OpenAsync("resolve+posix", new Node("/other.txt", Text: "x"));
        using var __ = sftp;
        var asked = new Asked(ReplaceChoice.Cancel);
        Assert.Empty(await sftp.UploadAsync([Local("one.txt", "1")], "/", null, default, asked.Ask));
        Assert.Empty(asked.Questions);
    }

    /// <summary>The answer was about the files that were there then.</summary>
    [Fact]
    public async Task Upload_DoesntReplaceAFileThatTurnsUpAfterAsking()
    {
        var (sftp, user) = await OpenAsync("resolve+posix", new Node("/first.txt", Text: "old"));
        using var _ = sftp;

        await Assert.ThrowsAsync<SshSessionException>(() => sftp.UploadAsync([Local("first.txt", "1"), Local("second.txt", "2")], "/", null, default, (_, _) =>
        {
            SeedAsync(user, new Node("/second.txt", Text: "someone else's")).GetAwaiter().GetResult();
            return ReplaceChoice.Replace;
        }));

        var files = await DumpAsync(user);
        Assert.Equal("someone else's", files["/second.txt"].Text);
        Assert.Equal(["/", "/first.txt", "/second.txt"], files.Keys.Order());
    }

    [Theory]
    [InlineData(ReplaceChoice.Replace)]
    [InlineData(ReplaceChoice.Skip)]
    [InlineData(ReplaceChoice.Cancel)]
    public async Task Download_AsksOnce_AboutAllFilesInTheWay(ReplaceChoice answer)
    {
        var (sftp, _) = await OpenAsync("resolve", new Node("/d/one.txt", Text: "new 1"), new Node("/d/sub/two.txt", Text: "new 2"), new Node("/d/three.txt", Text: "new 3"));
        using var __ = sftp;
        var one = Local(@"d\ONE.txt", "old 1");
        var two = Local(@"d\sub\two.txt", "old 2");
        var asked = new Asked(answer);

        var run = sftp.DownloadAsync([Folder("/d")], _work, null, default, asked.Ask);
        if (answer == ReplaceChoice.Cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        else Assert.Equal(answer == ReplaceChoice.Skip ? 2 : 0, (await run).Count);

        var (existing, total) = Assert.Single(asked.Questions);
        Assert.Equal([Path.Combine(_work, "d", "one.txt"), two], existing);
        Assert.Equal(3, total);
        Assert.Equal(answer == ReplaceChoice.Replace ? "new 1" : "old 1", File.ReadAllText(one));
        Assert.Equal(answer == ReplaceChoice.Replace ? "new 2" : "old 2", File.ReadAllText(two));
        Assert.Equal(answer != ReplaceChoice.Cancel, File.Exists(Path.Combine(_work, "d", "three.txt")));
    }

    // ------------------------------------------------------------------ download

    [Fact]
    public async Task Download_LeavesOtherPartFilesAlone()
    {
        var (sftp, _) = await OpenAsync("resolve", new Node("/d/x", Text: "xyz"), new Node("/d/x.part", Text: "part"));
        using var __ = sftp;
        var mine = Local("x.part", "mine");

        await sftp.DownloadFileAsync(new RemoteEntry("x", "/d/x", false, false, 3, default, ""), Path.Combine(_work, "x"), null);
        Assert.Equal("mine", File.ReadAllText(mine));

        var into = Directory.CreateDirectory(Path.Combine(_work, "into")).FullName;
        await sftp.DownloadAsync([Folder("/d")], into, null);
        Assert.Equal("xyz", File.ReadAllText(Path.Combine(into, "d", "x")));
        Assert.Equal("part", File.ReadAllText(Path.Combine(into, "d", "x.part")));
    }

    [Fact]
    public async Task Download_KeepsFilesWhoseNamesOnlyDifferOnTheServer()
    {
        var (sftp, _) = await OpenAsync("resolve",
            new Node("/d/A.txt", Text: "upper"), new Node("/d/a.txt", Text: "lower"),
            new Node("/d/q?.txt", Text: "question"), new Node("/d/q*.txt", Text: "star"),
            new Node("/d/Logs/one", Text: "1"), new Node("/d/logs/two", Text: "2"));
        using var __ = sftp;

        await sftp.DownloadAsync([Folder("/d")], _work, null);

        Assert.Equal(["1", "2", "lower", "question", "star", "upper"],
            LocalFiles().Select(f => File.ReadAllText(Path.Combine(_work, f))).Order(StringComparer.Ordinal));
        Assert.True(File.Exists(Path.Combine(_work, "d", "a (2).txt")), string.Join(" | ", LocalFiles()));
    }

    [Theory]
    [InlineData("resolve")]
    [InlineData("posix")] // doesn't say where links lead
    public async Task Download_SkipsLinksThatArentFiles(string flags)
    {
        var (sftp, _) = await OpenAsync(flags,
            new Node("/d/a.txt", Text: "a"), new Node("/d/b-folder", "link", Target: "/other"), new Node("/d/c-nowhere", "link", Target: "gone"),
            new Node("/d/d-file", "link", Target: "a.txt"), new Node("/d/z.txt", Text: "z"), new Node("/other/o.txt", Text: "o"));
        using var __ = sftp;

        var leftOut = await sftp.DownloadAsync([Folder("/d")], _work, null);

        Assert.Equal(["/d/b-folder", "/d/c-nowhere"], leftOut.Select(l => l.Split(' ')[0]).Order());
        Assert.Equal([@"d\a.txt", @"d\d-file", @"d\z.txt"], LocalFiles());
        Assert.Equal("a", File.ReadAllText(Path.Combine(_work, "d", "d-file")));
    }

    [Fact]
    public async Task Download_SkipsPipes_InsteadOfWaitingForThem()
    {
        var (sftp, _) = await OpenAsync("resolve", new Node("/d/a.txt", Text: "a"), new Node("/d/pipe", "fifo"), new Node("/d/z.txt", Text: "z"));
        using var __ = sftp;

        await Within(15, sftp.DownloadAsync([Folder("/d")], _work, null), "download");

        Assert.Equal([@"d\a.txt", @"d\z.txt"], LocalFiles());
    }

    // ------------------------------------------------------------------ links

    [Theory]
    [InlineData("resolve")]
    [InlineData("posix")] // doesn't say where links lead
    public async Task DeletingAFolder_LeavesWhatItsLinksPointAt(string flags)
    {
        var (sftp, user) = await OpenAsync(flags, new Node("/etc/real.conf", Text: "precious"), new Node("/d/link", "link", Target: "/etc/real.conf"),
            new Node("/d/dir", "link", Target: "/etc"), new Node("/d/gone", "link", Target: "nowhere"), new Node("/d/file", Text: "x"));
        using var _ = sftp;

        await sftp.DeleteAsync(Folder("/d"));

        Assert.Equal(["/", "/etc", "/etc/real.conf"], (await DumpAsync(user)).Keys.Order());
    }

    [Theory]
    [InlineData("resolve")]
    [InlineData("posix")]
    public async Task DeletingOrRenamingALink_LeavesWhatItPointsAt(string flags)
    {
        var (sftp, user) = await OpenAsync(flags, new Node("/etc/real.conf", Text: "precious"),
            new Node("/one", "link", Target: "/etc/real.conf"), new Node("/two", "link", Target: "/etc"));
        using var _ = sftp;
        var links = (await sftp.ListAsync("/")).ToDictionary(e => e.Name);

        await sftp.DeleteAsync(links["two"]);
        await sftp.RenameAsync(links["one"].FullPath, "/renamed", isLink: links["one"].IsSymbolicLink);

        var files = await DumpAsync(user);
        Assert.Equal(["/", "/etc", "/etc/real.conf", "/renamed"], files.Keys.Order());
        Assert.Equal(("link", "/etc/real.conf"), (files["/renamed"].Type, files["/renamed"].Target));
        await Assert.ThrowsAsync<SshSessionException>(() => sftp.DeleteAsync(links["two"])); // it's gone
    }

    // ------------------------------------------------------------------ a server that nests folders without end

    [Fact]
    public async Task EndlessFolders_AreAnError_OnDownload()
    {
        var (sftp, _) = await OpenAsync("deep");
        using var __ = sftp;
        var ex = await Assert.ThrowsAsync<SshSessionException>(() => sftp.DownloadAsync([Folder("/d")], _work, null));
        Assert.Contains("deep", ex.Message);
    }

    [Fact]
    public async Task EndlessFolders_AreAnError_OnDelete()
    {
        var (sftp, _) = await OpenAsync("deep");
        using var __ = sftp;
        var ex = await Assert.ThrowsAsync<SshSessionException>(() => sftp.DeleteAsync(Folder("/d")));
        Assert.Contains("deep", ex.Message);
    }

    // ------------------------------------------------------------------ Cancel always comes back

    [Fact]
    public async Task Cancel_FreesAListing_TheServerNeverAnswers()
    {
        var (sftp, _) = await OpenAsync("resolve+mutelist");
        using var __ = sftp;
        using var cts = new CancellationTokenSource(500);
        var listing = sftp.ListAsync("/", cts.Token);
        await Within(5, listing.ContinueWith(_ => { }), "listing");
        Assert.True(listing.IsCanceled);
    }

    /// <summary>The worker is stuck waiting for an answer; the connection is given up so Cancel can come back.</summary>
    [Theory]
    [InlineData("mutewrite")]
    [InlineData("muteread")]
    public async Task Cancel_FreesATransfer_TheServerStoppedAnswering(string flags)
    {
        var (sftp, user) = await OpenAsync("resolve+posix+" + flags, new Node("/app.conf", Text: "original"));
        using var _ = sftp;
        sftp.CancelPatience = TimeSpan.FromSeconds(1);
        using var cts = new CancellationTokenSource(1000);
        var transfer = flags == "muteread"
            ? sftp.DownloadFileAsync(new RemoteEntry("app.conf", "/app.conf", false, false, 8, default, ""), Path.Combine(_work, "got"), null, cts.Token)
            : sftp.UploadAsync([LocalBig("app.conf", 300_000)], "/", null, cts.Token);

        await Within(6, transfer.ContinueWith(_ => { }), flags);

        Assert.True(transfer.IsCanceled, transfer.Exception?.ToString());
        Assert.False(sftp.IsConnected);
        Assert.Equal("original", (await DumpAsync(user))["/app.conf"].Text);
        for (int i = 0; i < 50 && LocalFiles().Any(f => f.EndsWith(".part")); i++) await Task.Delay(100);
        Assert.DoesNotContain(LocalFiles(), f => f.EndsWith(".part"));
    }

    [Fact]
    public async Task Cancel_KeepsAConnectionThatStillWorks()
    {
        var (sftp, _) = await OpenAsync("resolve+posix");
        using var __ = sftp;
        sftp.CancelPatience = TimeSpan.FromSeconds(1);
        var (progress, cts) = CancelPartway();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sftp.UploadAsync([LocalBig("new.bin")], "/", progress, cts.Token));
        Assert.True(sftp.IsConnected);
        Assert.Empty(await sftp.ListAsync("/"));
    }

    [Theory]
    [InlineData("scpmute")]
    [InlineData("scpdrop")]
    public async Task Scp_FromADeviceThatStops_CanBeCancelled_OrFailsByItself(string flags)
    {
        var user = $"{flags}+nosftp-x";
        var mine = Local("x.part", "mine");
        using var cts = new CancellationTokenSource();
        var fetch = ScpTransfer.DownloadAsync(Options(user), Any, "/x", Path.Combine(_work, "x"), null, cts.Token);
        var send = ScpTransfer.UploadAsync(Options(user), Any, LocalBig("big.bin", 20_000_000), "/x", null, cts.Token);
        var both = Task.WhenAll(fetch, send).ContinueWith(_ => { });
        if (flags == "scpmute")
        {
            await Task.Delay(1500);
            Assert.False(fetch.IsCompleted || send.IsCompleted, "still copying");
            cts.Cancel();
        }
        await Within(8, both, flags);

        if (flags == "scpmute")
        {
            Assert.True(fetch.IsCanceled && send.IsCanceled);
        }
        else
        {
            Assert.IsType<SshSessionException>(fetch.Exception!.InnerException);
            Assert.IsType<SshSessionException>(send.Exception!.InnerException);
        }
        Assert.Equal("mine", File.ReadAllText(mine));
        Assert.Equal(["big.bin", "x.part"], LocalFiles());
    }
}
