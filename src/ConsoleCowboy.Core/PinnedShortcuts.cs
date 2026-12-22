using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Text;

namespace ConsoleCowboy.Core;

/// <summary>
/// Taskbar pins are copies of the Start Menu shortcut made when pinning, and Windows never updates them. The shortcut of
/// the installers up to 1.8.1 took its icon from C:\Windows\Installer\{ProductCode}, which every upgrade deletes: a pin
/// made from it shows a blank page.
/// </summary>
[SupportedOSPlatform("windows")]
public static class PinnedShortcuts
{
    /// <summary>
    /// Makes every shortcut to <paramref name="exePath"/> in <paramref name="folder"/> and below whose icon is a missing
    /// file in the Windows Installer cache show the exe's own icon. Returns the shortcuts it changed.
    /// </summary>
    public static IReadOnlyList<string> DropDeadInstallerIcons(string folder, string exePath) =>
        DropDeadInstallerIcons(folder, exePath, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Installer"));

    internal static IReadOnlyList<string> DropDeadInstallerIcons(string folder, string exePath, string installerCache)
    {
        var repaired = new List<string>();
        if (!Directory.Exists(folder)) return repaired;
        var inCache = installerCache + Path.DirectorySeparatorChar;
        // Hidden ones too; a subfolder that can't be read is passed over.
        var all = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 };
        foreach (var lnk in Directory.EnumerateFiles(folder, "*.lnk", all))
        {
            try
            {
                var link = (IShellLinkW)new ShellLink();
                ((IPersistFile)link).Load(lnk, 0);
                var text = new StringBuilder(1024);
                link.GetPath(text, text.Capacity, IntPtr.Zero, 0);
                if (!string.Equals(text.ToString(), exePath, StringComparison.OrdinalIgnoreCase)) continue;
                link.GetIconLocation(text.Clear(), text.Capacity, out _);
                var icon = Environment.ExpandEnvironmentVariables(text.ToString());
                // A missing icon anywhere else is the user's own choice.
                if (!icon.StartsWith(inCache, StringComparison.OrdinalIgnoreCase) || File.Exists(icon)) continue;
                link.SetIconLocation("", 0);
                ((IPersistFile)link).Save(lnk, true);
                repaired.Add(lnk);
            }
            catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException)
            {
                // Another program's file that isn't a shortcut, or is in use: the others still get their turn.
            }
        }
        return repaired;
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int cch, IntPtr findData, uint flags);
        void GetIDList(out IntPtr pidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int showCmd);
        void SetShowCmd(int showCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder iconPath, int cch, out int icon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string iconPath, int icon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pathRel, uint reserved);
        void Resolve(IntPtr hwnd, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }
}
