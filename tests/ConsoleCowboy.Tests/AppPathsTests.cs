using ConsoleCowboy.Core;

namespace ConsoleCowboy.Tests;

/// <summary>Moving SimpleSSH's folders (the app's name up to 1.6) to Console Cowboy's.</summary>
public sealed class AppPathsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "consolecowboy-paths-" + Guid.NewGuid().ToString("N"));
    private string Old => Path.Combine(_dir, "SimpleSSH");
    private string New => Path.Combine(_dir, "ConsoleCowboy");

    public AppPathsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private void MakeOldData()
    {
        Directory.CreateDirectory(Path.Combine(Old, "logs"));
        File.WriteAllText(Path.Combine(Old, "connections.json"), "{\"Connections\":[]}");
        File.WriteAllText(Path.Combine(Old, "logs", "a.log"), "log");
    }

    [Fact]
    public void MoveFolder_MovesEverything()
    {
        MakeOldData();
        var note = AppPaths.MoveFolder(Old, New, copyIfLocked: true);

        Assert.NotNull(note);
        Assert.False(Directory.Exists(Old));
        Assert.Equal("{\"Connections\":[]}", File.ReadAllText(Path.Combine(New, "connections.json")));
        Assert.True(File.Exists(Path.Combine(New, "logs", "a.log")));
    }

    [Fact]
    public void MoveFolder_LeavesAnExistingNewFolderAlone()
    {
        MakeOldData();
        Directory.CreateDirectory(New);
        File.WriteAllText(Path.Combine(New, "connections.json"), "new");

        Assert.Null(AppPaths.MoveFolder(Old, New, copyIfLocked: true));
        Assert.Equal("new", File.ReadAllText(Path.Combine(New, "connections.json")));
        Assert.True(File.Exists(Path.Combine(Old, "connections.json")));
    }

    [Fact]
    public void MoveFolder_NothingToMove()
    {
        Assert.Null(AppPaths.MoveFolder(Old, New, copyIfLocked: true));
        Assert.False(Directory.Exists(New));
    }

    [Fact]
    public void MoveFolder_FileInUse_CopiesInsteadAndKeepsTheOld()
    {
        MakeOldData();
        // A file another process has open (as a still-running SimpleSSH would have its log) blocks the move, not a copy.
        using (new FileStream(Path.Combine(Old, "logs", "a.log"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var note = AppPaths.MoveFolder(Old, New, copyIfLocked: true);
            Assert.Contains("Copied", note);
        }

        Assert.Equal("{\"Connections\":[]}", File.ReadAllText(Path.Combine(New, "connections.json")));
        Assert.True(File.Exists(Path.Combine(New, "logs", "a.log")));
        Assert.True(File.Exists(Path.Combine(Old, "connections.json")));
        Assert.False(Directory.Exists(New + ".moving"));
    }

    [Fact]
    public void MoveFolder_FileInUse_CacheIsLeftBehind()
    {
        MakeOldData();
        using (new FileStream(Path.Combine(Old, "logs", "a.log"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var note = AppPaths.MoveFolder(Old, New, copyIfLocked: false);
            Assert.Contains("Could not move", note);
        }
        Assert.False(Directory.Exists(New));
        Assert.True(Directory.Exists(Old));
    }

    [Fact]
    public void Setting_FallsBackToTheOldName()
    {
        const string name = "PATHS_TEST_" + "X";
        try
        {
            Environment.SetEnvironmentVariable("SIMPLESSH_" + name, "old");
            Assert.Equal("old", AppPaths.Setting(name));
            Environment.SetEnvironmentVariable("CONSOLECOWBOY_" + name, "new");
            Assert.Equal("new", AppPaths.Setting(name));
        }
        finally
        {
            Environment.SetEnvironmentVariable("SIMPLESSH_" + name, null);
            Environment.SetEnvironmentVariable("CONSOLECOWBOY_" + name, null);
        }
        Assert.Null(AppPaths.Setting(name));
    }
}
