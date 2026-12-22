using ConsoleCowboy.Core;

namespace ConsoleCowboy.Tests;

/// <summary>Taskbar pins copied from the shortcut of an installer up to 1.8.1, whose icon a later upgrade deleted.</summary>
public sealed class PinnedShortcutsTests : IDisposable
{
    private const string DeadIcon = @"Installer\{F35ADDDF-1AD7-407B-B615-87B9A16805B6}\AppIcon";
    private const string LiveIcon = @"Installer\{6C1F2E8A-3B4D-4E5F-8A9B-0C1D2E3F4A5B}\AppIcon";

    private readonly string _dir = Directory.CreateTempSubdirectory("consolecowboy-pins-").FullName;
    // Writes and reads the shortcuts on its own, apart from the code under test.
    private readonly dynamic _shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;

    public PinnedShortcutsTests()
    {
        File.WriteAllBytes(At("ConsoleCowboy.exe"), []);
        File.WriteAllBytes(At("Other.exe"), []);
        Directory.CreateDirectory(Path.GetDirectoryName(At(LiveIcon))!);
        File.WriteAllBytes(At(LiveIcon), []);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string At(string relative) => Path.Combine(_dir, relative);

    private string Pinned => At("User Pinned");

    private IReadOnlyList<string> Repair() =>
        PinnedShortcuts.DropDeadInstallerIcons(Pinned, At("ConsoleCowboy.exe"), At("Installer"));

    private string Shortcut(string name, string target, string? icon)
    {
        var path = Path.Combine(Pinned, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var link = _shell.CreateShortcut(path);
        link.TargetPath = At(target);
        if (icon is not null) link.IconLocation = At(icon) + ",0";
        link.Save();
        return path;
    }

    /// <summary>The icon file without its index; empty when the shortcut shows its target's own icon.</summary>
    private string IconOf(string lnk)
    {
        string location = _shell.CreateShortcut(lnk).IconLocation;
        return location[..location.LastIndexOf(',')];
    }

    [Fact]
    public void ABrokenPin_ShowsTheAppsOwnIconAgain()
    {
        var pin = Shortcut(@"TaskBar\Console Cowboy.lnk", "ConsoleCowboy.exe", DeadIcon);

        var repaired = Repair();

        Assert.Equal("", IconOf(pin));
        Assert.Equal(new[] { pin }, repaired);
        var after = File.ReadAllBytes(pin);
        Assert.Empty(Repair()); // once is enough
        Assert.Equal(after, File.ReadAllBytes(pin));
    }

    [Theory]
    [InlineData("Other.exe", DeadIcon)] // another app's
    [InlineData("ConsoleCowboy.exe", null)] // shows the exe's icon already
    [InlineData("ConsoleCowboy.exe", LiveIcon)]
    [InlineData("ConsoleCowboy.exe", @"Icons\Missing.ico")] // the user's own choice, not left behind by an installer
    public void OtherShortcuts_AreLeftAsTheyAre(string target, string? icon)
    {
        var lnk = Shortcut(@"TaskBar\Shortcut.lnk", target, icon);
        var before = File.ReadAllBytes(lnk);

        Assert.Empty(Repair());
        Assert.Equal(before, File.ReadAllBytes(lnk));
    }

    [Fact]
    public void ShortcutsThatCantBeReadOrSaved_DoNotStopTheRepair()
    {
        // Named to come before the pin.
        Directory.CreateDirectory(Pinned);
        var garbage = Path.Combine(Pinned, "0 not a shortcut.lnk");
        File.WriteAllText(garbage, "not a shortcut");
        var held = Shortcut("1 held open.lnk", "ConsoleCowboy.exe", DeadIcon);
        var pin = Shortcut("Console Cowboy.lnk", "ConsoleCowboy.exe", DeadIcon);

        IReadOnlyList<string> repaired;
        using (File.Open(held, FileMode.Open, FileAccess.Read, FileShare.Read)) // another program has it open
            repaired = Repair();

        Assert.Equal("", IconOf(pin));
        Assert.Equal(new[] { pin }, repaired);
        Assert.Equal("not a shortcut", File.ReadAllText(garbage));
        Assert.Equal(At(DeadIcon), IconOf(held));
    }

    [Fact]
    public void NoPinnedFolder_NothingToRepair() => Assert.Empty(Repair());
}
