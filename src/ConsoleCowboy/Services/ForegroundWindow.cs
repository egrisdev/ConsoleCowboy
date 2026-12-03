using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace ConsoleCowboy.Services;

/// <summary>Brings the window forward for a second start. Windows lets only the process the user just used do that, or allow it.</summary>
internal static class ForegroundWindow
{
    /// <summary>Lets another process (the copy that is already running) bring its window forward.</summary>
    public static void AllowFor(int processId) => AllowSetForegroundWindow((uint)processId);

    public static void Show(Window window)
    {
        if (window.WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(window); // maximized again, if it was
        var handle = new WindowInteropHelper(window).Handle;
        // While a dialog is open, the dialog is what can be used.
        SetForegroundWindow(IsWindowEnabled(handle) ? handle : GetLastActivePopup(handle));
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(IntPtr window);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetLastActivePopup(IntPtr window);
}
