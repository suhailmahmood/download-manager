using System.Windows;

namespace EDM.App.Services;

/// <summary>Puts text on the clipboard. Another app holding the clipboard open makes WPF throw; this retries briefly instead.</summary>
public static class ClipboardText
{
    /// <summary>True when the text was copied; false when the clipboard stayed busy.</summary>
    public static bool TrySet(string text)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { Clipboard.SetDataObject(text, true); return true; }
            catch (System.Runtime.InteropServices.ExternalException) when (attempt < 10) { Thread.Sleep(50); } // COMException derives from it
            catch (System.Runtime.InteropServices.ExternalException) { return false; }
        }
    }
}
