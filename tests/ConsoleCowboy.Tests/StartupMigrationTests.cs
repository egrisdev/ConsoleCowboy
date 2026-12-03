using ConsoleCowboy.Core;
using ConsoleCowboy.Core.Models;
using ConsoleCowboy.Core.Storage;

namespace ConsoleCowboy.Tests;

/// <summary>Moving SimpleSSH's folders when the first try failed, or while SimpleSSH may still be writing to them.</summary>
public sealed class StartupMigrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "consolecowboy-migration-" + Guid.NewGuid().ToString("N"));
    private string Old => Path.Combine(_dir, "SimpleSSH");
    private string New => Path.Combine(_dir, "ConsoleCowboy");
    private string OldConnections => Path.Combine(Old, "connections.json");
    private string NewConnections => Path.Combine(New, "connections.json");

    public StartupMigrationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_dir, recursive: true);
        }
        catch { }
    }

    private void MakeOldData(string name = "old-server")
    {
        new ConnectionStore(OldConnections).Add(new Connection { Name = name, Host = "10.0.0.1" });
        SettingsStore.Save(Path.Combine(Old, "settings.json"), new AppSettings { LockWhenWindowsLocks = true });
    }

    private static List<string> Names(string file)
    {
        var store = new ConnectionStore(file);
        store.Load();
        return store.Connections.Select(c => c.Name).ToList();
    }

    [Fact]
    public void FailedMove_IsRetried_AfterTheFailedStartLeftSettingsAndLogs()
    {
        MakeOldData();
        using (new FileStream(OldConnections, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Contains("Could not move or copy", AppPaths.MoveFolder(Old, New, copyIfLocked: true));
        // What 1.7.0's first builds left behind when a start failed.
        SettingsStore.Save(Path.Combine(New, "settings.json"), new AppSettings());
        Directory.CreateDirectory(Path.Combine(New, "logs"));
        File.WriteAllText(Path.Combine(New, "logs", "consolecowboy.log"), "log");

        Assert.Contains("Moved", AppPaths.MoveFolder(Old, New, copyIfLocked: true));

        Assert.Equal(new[] { "old-server" }, Names(NewConnections));
        Assert.True(SettingsStore.Load(Path.Combine(New, "settings.json")).LockWhenWindowsLocks);
        Assert.Equal(new[] { New }, Directory.GetDirectories(_dir));
    }

    [Fact]
    public void RetryThatFailsAgain_LeavesBothFoldersAsTheyWere_AndCanBeRetried()
    {
        MakeOldData();
        SettingsStore.Save(Path.Combine(New, "settings.json"), new AppSettings { SidebarWidth = 333 });
        using (new FileStream(OldConnections, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Contains("Could not move or copy", AppPaths.MoveFolder(Old, New, copyIfLocked: true));

        Assert.Equal(333, SettingsStore.Load(Path.Combine(New, "settings.json")).SidebarWidth);
        Assert.False(File.Exists(NewConnections));
        Assert.Contains("Moved", AppPaths.MoveFolder(Old, New, copyIfLocked: true));
        Assert.Equal(new[] { "old-server" }, Names(NewConnections));
    }

    [Theory]
    [InlineData("connections.json")]
    [InlineData("known_hosts.json")]
    [InlineData("connections.json.corrupt-20260101-000000")]
    public void NewFolderWithDataOfItsOwn_IsNeverReplaced(string file)
    {
        MakeOldData();
        SettingsStore.Save(Path.Combine(New, "settings.json"), new AppSettings());
        File.WriteAllText(Path.Combine(New, file), "{}");

        Assert.Null(AppPaths.MoveFolder(Old, New, copyIfLocked: true));

        Assert.Equal("{}", File.ReadAllText(Path.Combine(New, file)));
        Assert.Equal(new[] { "old-server" }, Names(OldConnections));
    }

    [Fact]
    public void ReadOnlyFileLeftByAFailedCopy_DoesNotBlockTheNextCopy()
    {
        MakeOldData();
        File.WriteAllText(Path.Combine(Old, "a.json"), "1");
        File.SetAttributes(Path.Combine(Old, "a.json"), FileAttributes.ReadOnly);
        Directory.CreateDirectory(New + ".moving");
        File.WriteAllText(Path.Combine(New + ".moving", "a.json"), "half a copy");
        File.SetAttributes(Path.Combine(New + ".moving", "a.json"), FileAttributes.ReadOnly);

        using (new FileStream(OldConnections, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Contains("Copied", AppPaths.MoveFolder(Old, New, copyIfLocked: true));

        Assert.Equal("1", File.ReadAllText(Path.Combine(New, "a.json")));
        Assert.False(Directory.Exists(New + ".moving"));
    }

    // ---- the whole step, as the app runs it ----------------------------------------------------

    private string Local => Path.Combine(_dir, "local");
    private string OldCache => Path.Combine(Local, "SimpleSSH");
    private string NewCache => Path.Combine(Local, "ConsoleCowboy");

    private AppPaths.OldNameMove Start(bool oldAppRunning = false) => AppPaths.MoveFromOldName(_dir, Local, () => oldAppRunning);

    private void MakeOldCache()
    {
        Directory.CreateDirectory(Path.Combine(OldCache, "WebView2"));
        File.WriteAllText(Path.Combine(OldCache, "WebView2", "Cookies"), "secret");
    }

    [Fact]
    public void WhileSimpleSshRuns_NothingMoves_AndTheNextStartMovesWhatItSavedLast()
    {
        MakeOldData();
        MakeOldCache();

        Assert.Contains("SimpleSSH is still running", Start(oldAppRunning: true).Problem);
        Assert.False(Directory.Exists(New));
        Assert.False(Directory.Exists(NewCache));

        var old = new ConnectionStore(OldConnections);
        old.Load();
        old.Add(new Connection { Name = "added-in-old", Host = "h" });
        var move = Start();
        Assert.Null(move.Problem);
        Assert.Null(move.Copied);
        Assert.Equal(new[] { "old-server", "added-in-old" }, Names(NewConnections));
        Assert.True(File.Exists(Path.Combine(NewCache, "WebView2", "Cookies")));
    }

    [Fact]
    public void WhileSimpleSshRuns_WithNothingLeftToMove_TheAppStarts()
    {
        new ConnectionStore(NewConnections).Add(new Connection { Name = "new-server", Host = "h" });
        MakeOldData();
        MakeOldCache();

        Assert.Null(Start(oldAppRunning: true).Problem);

        Assert.Equal(new[] { "new-server" }, Names(NewConnections));
        Assert.True(File.Exists(Path.Combine(OldCache, "WebView2", "Cookies"))); // SimpleSSH may be using it
    }

    [Fact]
    public void FailedStart_WritesNothing_AndTheNextOneSucceeds()
    {
        MakeOldData();
        using (new FileStream(OldConnections, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Contains("couldn't be moved", Start().Problem);
        Assert.Equal(new[] { Old }, Directory.GetDirectories(_dir));

        var move = Start();
        Assert.Null(move.Problem);
        Assert.Contains("Moved", move.Note);
        Assert.Equal(new[] { "old-server" }, Names(NewConnections));
    }

    [Fact]
    public void CopiedInsteadOfMoved_TellsTheUser_Once()
    {
        MakeOldData();
        using (new FileStream(OldConnections, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Contains("the old folder is still there", Start().Copied);

        Assert.Equal(new AppPaths.OldNameMove(), Start());
        Assert.Equal(new[] { "old-server" }, Names(NewConnections));
    }

    [Fact]
    public void OldBrowserProfile_LockedAtFirst_MovesNextTime()
    {
        MakeOldCache();
        using (new FileStream(Path.Combine(OldCache, "WebView2", "Cookies"), FileMode.Open, FileAccess.Read, FileShare.Read)) Start();
        Directory.CreateDirectory(Path.Combine(NewCache, "logs")); // the run that followed wrote its log

        Start();

        Assert.False(Directory.Exists(OldCache));
        Assert.True(File.Exists(Path.Combine(NewCache, "WebView2", "Cookies")));
    }

    [Fact]
    public void OldBrowserProfile_IsDeleted_OnceTheNewOneIsInUse()
    {
        MakeOldCache();
        Directory.CreateDirectory(Path.Combine(NewCache, "WebView2"));
        File.WriteAllText(Path.Combine(NewCache, "WebView2", "Cookies"), "new");

        Start();

        Assert.False(Directory.Exists(Path.Combine(OldCache, "WebView2")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(NewCache, "WebView2", "Cookies")));
    }
}
