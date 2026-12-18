namespace ConsoleCowboy.Core.Storage;

/// <summary>UI preferences (window placement, sidebar width, font size, collapsed tags).</summary>
public sealed class AppSettings
{
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double WindowWidth { get; set; } = 1280;
    public double WindowHeight { get; set; } = 800;
    public bool WindowMaximized { get; set; }
    public double SidebarWidth { get; set; } = 280;
    /// <summary>Share of the tab area the files panel beside a terminal takes (0.15–0.7).</summary>
    public double FilesPanelShare { get; set; } = 0.3;
    public int TerminalFontSize { get; set; } = 14;
    public string TerminalFontFamily { get; set; } = "'Cascadia Mono', 'Cascadia Code', Consolas, 'Courier New', monospace";
    public List<string> CollapsedTags { get; set; } = new();
    /// <summary>Close a tab automatically when its session ends normally (exit/logout). Errors keep the tab open.</summary>
    public bool CloseTabOnExit { get; set; } = true;
    /// <summary>Show the selected SSH tab's server CPU, memory and disk use in the status bar.</summary>
    public bool ShowServerLoad { get; set; } = true;
    /// <summary>With a security key: also lock the saved passwords when Windows locks (they always lock when the app closes).</summary>
    public bool LockWhenWindowsLocks { get; set; }
    /// <summary>Ask before a connection dragged onto another tag is moved there.</summary>
    public bool ConfirmTagMoves { get; set; } = true;
    /// <summary>The user was told once that a connection isn't post-quantum; the "!" in the status bar says it from then on.</summary>
    public bool WarnedNotPostQuantum { get; set; }

    /// <summary>Puts back defaults for what a hand edit made unusable (1e999 is infinity; Windows can't show such a window).</summary>
    internal void Normalize()
    {
        var standard = new AppSettings();
        if (!IsSize(WindowWidth)) WindowWidth = standard.WindowWidth;
        if (!IsSize(WindowHeight)) WindowHeight = standard.WindowHeight;
        if (!IsSize(SidebarWidth)) SidebarWidth = standard.SidebarWidth;
        if (WindowLeft is { } left && !(Math.Abs(left) <= MaxPixels)) WindowLeft = null;
        if (WindowTop is { } top && !(Math.Abs(top) <= MaxPixels)) WindowTop = null;
        FilesPanelShare = double.IsFinite(FilesPanelShare) ? Math.Clamp(FilesPanelShare, 0.15, 0.7) : standard.FilesPanelShare;
        if (TerminalFontSize is < 6 or > 40) TerminalFontSize = standard.TerminalFontSize;
        if (string.IsNullOrWhiteSpace(TerminalFontFamily)) TerminalFontFamily = standard.TerminalFontFamily;
        CollapsedTags = (CollapsedTags ?? new()).Where(t => t is not null).ToList();
    }

    private const double MaxPixels = 32000; // about as far as Windows coordinates go

    private static bool IsSize(double value) => value is > 0 and <= MaxPixels;
}

public static class SettingsStore
{
    public static AppSettings Load(string path)
    {
        try
        {
            var settings = JsonFile.Read<AppSettings>(path) ?? new AppSettings();
            settings.Normalize();
            return settings;
        }
        catch
        {
            return new AppSettings();
        }
    }

    public static void Save(string path, AppSettings settings)
    {
        try
        {
            JsonFile.Write(path, settings);
        }
        catch
        {
            // Preferences are not worth crashing over.
        }
    }
}
