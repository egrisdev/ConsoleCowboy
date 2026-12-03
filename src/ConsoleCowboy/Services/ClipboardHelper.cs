using System.Runtime.InteropServices;
using System.Windows;

namespace ConsoleCowboy.Services;

/// <summary>The clipboard is a shared resource that is sometimes briefly locked by other apps; retry a few times.</summary>
internal static class ClipboardHelper
{
    public static void SetText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                return;
            }
            catch (COMException)
            {
                Thread.Sleep(20);
            }
        }
    }

    /// <summary>The secret that may still be on the clipboard.</summary>
    private static string? _secret;

    /// <summary>
    /// Copies a secret: kept out of Windows clipboard history and cloud clipboard, and cleared after
    /// <paramref name="clearAfter"/> (or when the app closes, see <see cref="ClearSecret"/>) if it is still on the clipboard then.
    /// </summary>
    public static bool SetSecret(string text, TimeSpan clearAfter)
    {
        var data = new DataObject();
        data.SetText(text);
        data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[4]));
        data.SetData("CanIncludeInClipboardHistory", new MemoryStream(BitConverter.GetBytes(0)));
        data.SetData("CanUploadToCloudClipboard", new MemoryStream(BitConverter.GetBytes(0)));
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(data, copy: true);
                _secret = text;
                var timer = new System.Windows.Threading.DispatcherTimer { Interval = clearAfter };
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    if (_secret == text) ClearSecret();
                };
                timer.Start();
                return true;
            }
            catch (COMException)
            {
                Thread.Sleep(20);
            }
        }
        return false;
    }

    /// <summary>Takes a copied secret off the clipboard, unless something else was copied since.</summary>
    public static void ClearSecret()
    {
        if (_secret is not { } text) return;
        _secret = null;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Clipboard.ContainsText() && Clipboard.GetText() == text) Clipboard.Clear();
                return;
            }
            catch (COMException)
            {
                Thread.Sleep(20);
            }
        }
    }

    public static string GetText()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                return Clipboard.ContainsText() ? Clipboard.GetText() : "";
            }
            catch (COMException)
            {
                Thread.Sleep(20);
            }
        }
        return "";
    }
}
