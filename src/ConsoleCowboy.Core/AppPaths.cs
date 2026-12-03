using System.Diagnostics;

namespace ConsoleCowboy.Core;

/// <summary>
/// Locations of per-user data. Everything lives under %APPDATA%\ConsoleCowboy unless the
/// CONSOLECOWBOY_DATA_DIR environment variable points somewhere else (handy for testing / portable use).
/// Up to version 1.6 the app was called SimpleSSH: its folders move on first start (see <see cref="MoveFromOldName()"/>),
/// and its SIMPLESSH_* environment variables still work.
/// </summary>
public static class AppPaths
{
    public const string FolderName = "ConsoleCowboy";

    /// <summary>The app's name, and its folders' name, up to version 1.6.</summary>
    public const string OldFolderName = "SimpleSSH";

    /// <summary>
    /// The environment variable CONSOLECOWBOY_<paramref name="name"/>, or SIMPLESSH_<paramref name="name"/> (its name up
    /// to version 1.6) when that isn't set. Null when neither is set.
    /// </summary>
    public static string? Setting(string name)
    {
        var value = Environment.GetEnvironmentVariable("CONSOLECOWBOY_" + name);
        if (string.IsNullOrWhiteSpace(value)) value = Environment.GetEnvironmentVariable("SIMPLESSH_" + name);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    /// <summary>The data folder chosen with CONSOLECOWBOY_DATA_DIR (or SIMPLESSH_DATA_DIR), if any.</summary>
    public static string? DataDirOverride => Setting("DATA_DIR") is { } dir ? Path.GetFullPath(dir) : null;

    public static string DataDirectory =>
        DataDirOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), FolderName);

    /// <summary>Machine-local cache (WebView2 profile, logs). Never roams.</summary>
    public static string LocalDirectory =>
        DataDirOverride is { } dir
            ? Path.Combine(dir, "local")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), FolderName);

    public static string ConnectionsFile => Path.Combine(DataDirectory, "connections.json");
    public static string KnownHostsFile => Path.Combine(DataDirectory, "known_hosts.json");
    public static string SettingsFile => Path.Combine(DataDirectory, "settings.json");
    public static string WebViewDataDirectory => Path.Combine(LocalDirectory, WebViewFolderName);
    public static string LogFile => Path.Combine(LocalDirectory, "logs", "consolecowboy.log");

    private const string WebViewFolderName = "WebView2";

    /// <param name="Note">What happened, for the log (which can't be written before the move). Null when there was nothing to move.</param>
    /// <param name="Problem">Why the connections couldn't be taken over: show it and stop, so that the app doesn't start
    /// with an empty list and tries again next time.</param>
    /// <param name="Copied">What to tell the user when the connections were copied, so the old folder is still there too.</param>
    public sealed record OldNameMove(string? Note = null, string? Problem = null, string? Copied = null);

    /// <summary>
    /// Moves SimpleSSH's folders (%APPDATA%\SimpleSSH and %LOCALAPPDATA%\SimpleSSH) to their new names, once: only when
    /// the new folder doesn't exist yet, or holds nothing but the settings and logs of a start that failed.
    /// Call it at startup, before anything reads or writes the data folders.
    /// A folder chosen with CONSOLECOWBOY_DATA_DIR stays where it is.
    /// </summary>
    public static OldNameMove MoveFromOldName() =>
        DataDirOverride is not null
            ? new OldNameMove()
            : MoveFromOldName(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                OldAppIsRunning);

    internal static OldNameMove MoveFromOldName(string roaming, string local, Func<bool> oldAppIsRunning)
    {
        var notes = new List<string>();
        string? copied = null;

        // Connections, known hosts and settings: if the folder can't be moved (a file in use), copy it instead.
        var oldData = Path.Combine(roaming, OldFolderName);
        var newData = Path.Combine(roaming, FolderName);
        if (CanMove(oldData, newData))
        {
            // SimpleSSH keeps no file open, so the move would work under it, and what it saves afterwards would be lost.
            if (oldAppIsRunning())
                return new OldNameMove(Problem: "SimpleSSH is still running. Console Cowboy is its new name and takes over its connections.\n\n" +
                                                "Close SimpleSSH, then start Console Cowboy again.");
            var note = MoveFolder(oldData, newData, copyIfLocked: true);
            if (CanMove(oldData, newData))
                return new OldNameMove(note, $"Your connections are in {oldData}, from when this app was called SimpleSSH, but they couldn't be " +
                                             $"moved to {newData}.\n\n{note}\n\nClose whatever is using them, then start Console Cowboy again.");
            if (note is not null) notes.Add(note);
            if (Directory.Exists(oldData))
                copied = $"Your connections were copied from {oldData} to {newData}. A file there was in use, so the old folder is still there.\n\n" +
                         "From now on only the copy is used: changes made with SimpleSSH no longer show up in Console Cowboy.";
        }

        // Only a cache (web console sign-ins, logs): if it can't be moved, start a fresh one and try again next time.
        var oldCache = Path.Combine(local, OldFolderName);
        var newCache = Path.Combine(local, FolderName);
        if (Directory.Exists(oldCache) && !oldAppIsRunning())
        {
            if (MoveFolder(oldCache, newCache, copyIfLocked: false) is { } cache) notes.Add(cache);
            // Too late to move it once the new one is in use. Its cookies and history mustn't stay behind for good.
            var oldProfile = Path.Combine(oldCache, WebViewFolderName);
            if (Directory.Exists(oldProfile) && Directory.Exists(newCache) && !CanMove(oldCache, newCache))
            {
                try
                {
                    DeleteFolder(oldProfile);
                    notes.Add($"Deleted {oldProfile}.");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    notes.Add($"Could not delete {oldProfile} ({ex.Message}).");
                }
            }
        }
        return new OldNameMove(notes.Count == 0 ? null : string.Join(" ", notes), Copied: copied);
    }

    /// <summary>Whether SimpleSSH (the app up to 1.6) runs in this Windows session.</summary>
    private static bool OldAppIsRunning()
    {
        using var me = Process.GetCurrentProcess();
        bool found = false;
        foreach (var p in Process.GetProcessesByName(OldFolderName))
        {
            found |= p.SessionId == me.SessionId;
            p.Dispose();
        }
        return found;
    }

    /// <summary>
    /// Whether there is an old folder to move: the new one doesn't exist, or a start that failed left only settings and
    /// logs in it and the old one has more than that.
    /// </summary>
    private static bool CanMove(string from, string to) =>
        Directory.Exists(from) && !File.Exists(to) && (!Directory.Exists(to) || (HoldsNoData(to) && !HoldsNoData(from)));

    /// <summary>True if the folder has nothing in it but settings and logs. False if that can't be found out.</summary>
    private static bool HoldsNoData(string folder)
    {
        try
        {
            return new DirectoryInfo(folder).EnumerateFileSystemInfos().All(entry => entry is DirectoryInfo
                ? entry.Name.Equals("logs", StringComparison.OrdinalIgnoreCase)
                : entry.Name.Equals("settings.json", StringComparison.OrdinalIgnoreCase) ||
                  entry.Name.StartsWith(".settings.json.", StringComparison.OrdinalIgnoreCase)); // a save cut short
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Moves <paramref name="from"/> to <paramref name="to"/> unless <paramref name="to"/> already has data of its own.
    /// Returns what happened, or null if there was nothing to move.
    /// </summary>
    internal static string? MoveFolder(string from, string to, bool copyIfLocked)
    {
        if (!CanMove(from, to)) return null;
        if (!Directory.Exists(to)) return MoveOrCopy(from, to, copyIfLocked);

        // The settings a failed start left make way for the real ones, and come back if this fails too.
        var aside = to + ".failed-start";
        try
        {
            DeleteFolder(aside);
            Directory.Move(to, aside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"Could not move {from}: {to} is in the way ({ex.Message}).";
        }
        var note = MoveOrCopy(from, to, copyIfLocked);
        try
        {
            if (Directory.Exists(to)) DeleteFolder(aside);
            else Directory.Move(aside, to);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            note += $" {aside} could not be cleaned up ({ex.Message}).";
        }
        return note;
    }

    private static string MoveOrCopy(string from, string to, bool copyIfLocked)
    {
        try
        {
            Directory.Move(from, to);
            return $"Moved {from} to {to}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!copyIfLocked) return $"Could not move {from} ({ex.Message}); starting a new {to}.";
        }

        // Copy into a side folder first, so a copy that fails halfway never looks like a finished one.
        var partial = to + ".moving";
        try
        {
            DeleteFolder(partial);
            CopyFolder(from, partial);
            Directory.Move(partial, to);
            return $"Copied {from} to {to} (it was in use, so it couldn't be moved; the old folder is left as it was).";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { DeleteFolder(partial); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return $"Could not move or copy {from} to {to}: {ex.Message}";
        }
    }

    private static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (var dir in Directory.EnumerateDirectories(from)) CopyFolder(dir, Path.Combine(to, Path.GetFileName(dir)));
    }

    /// <summary>Deletes a folder and everything in it, read-only files (which <see cref="Directory.Delete(string, bool)"/> refuses) too.</summary>
    private static void DeleteFolder(string path)
    {
        if (!Directory.Exists(path)) return;
        var inside = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos("*", inside))
            if ((entry.Attributes & FileAttributes.ReadOnly) != 0) entry.Attributes &= ~FileAttributes.ReadOnly;
        Directory.Delete(path, recursive: true);
    }
}
