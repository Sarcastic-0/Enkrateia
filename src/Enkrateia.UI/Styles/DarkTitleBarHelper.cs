using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Enkrateia.UI.Styles;

/// <summary>
/// Enables Windows 10/11 Immersive Dark Mode title bar chrome via DwmSetWindowAttribute (DWMWA_USE_IMMERSIVE_DARK_MODE = 20).
/// </summary>
public static class DarkTitleBarHelper
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    public static void EnableDarkTitleBar(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        void Apply(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            int enabled = 1;
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref enabled, sizeof(int));
            }

            // Windows 11 native rounded window corners (gracefully ignored on Windows 10)
            int cornerPref = DwmwcpRound;
            _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref cornerPref, sizeof(int));
        }

        IntPtr existingHandle = new WindowInteropHelper(window).Handle;
        if (existingHandle != IntPtr.Zero)
        {
            Apply(existingHandle);
            return;
        }

        window.SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            Apply(hwnd);
        };
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
