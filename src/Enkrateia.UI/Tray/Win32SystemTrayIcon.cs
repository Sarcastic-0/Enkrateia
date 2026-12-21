using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace Enkrateia.UI.Tray;

/// <summary>
/// Lightweight pure-Win32 Shell_NotifyIconW system tray &amp; Windows Toast/Balloon notification controller.
/// Requires zero Windows.Forms reference and works reliably across Windows 10/11 including over fullscreen games.
/// </summary>
public sealed class Win32SystemTrayIcon : IDisposable
{
    private const int WmUser = 0x0400;
    private const int WmTrayCallback = WmUser + 0x55;
    private const int WmLButtonUp = 0x0202;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;

    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifInfo = 0x00000010;

    private const uint NiifInfo = 0x00000001;
    private const uint NiifWarning = 0x00000002;
    private const uint NiifUser = 0x00000004;
    private const uint NiifLargeIcon = 0x00000020;

    private static readonly IntPtr IdiShield = new(32518);
    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x00000010;
    private const uint LrDefaultSize = 0x00000040;

    private readonly Action _onRestoreRequested;
    private readonly Action _onExitUiRequested;
    private HwndSource? _messageSink;
    private IntPtr _hIcon;
    private bool _ownsIconHandle;
    private bool _added;
    private bool _disposed;
    private bool _allowQuitUi = true;

    public Win32SystemTrayIcon(Action onRestoreRequested, Action onExitUiRequested)
    {
        _onRestoreRequested = onRestoreRequested;
        _onExitUiRequested = onExitUiRequested;
    }

    /// <summary>
    /// Controls whether the user may quit the UI tray helper via the context menu.
    /// Hidden/disabled during STUDY_LOCKED and MATCH_GRACE_PERIOD so BrowserUrlGuard and HUD stay active.
    /// </summary>
    public void SetAllowQuitUi(bool allow) => _allowQuitUi = allow;

    public void Initialize(string initialTooltip = "Enkrateia — Focus & Dopamine Break Enforcer")
    {
        if (_added || _disposed)
        {
            return;
        }

        var parameters = new HwndSourceParameters("EnkrateiaTrayMessageSink")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = 0,
            ParentWindow = new IntPtr(-3) // HWND_MESSAGE
        };

        _messageSink = new HwndSource(parameters);
        _messageSink.AddHook(WndProc);
        _hIcon = LoadEnkrateiaTrayIcon(out _ownsIconHandle);

        var data = CreateBaseData();
        data.uFlags = NifMessage | NifIcon | NifTip;
        data.uCallbackMessage = WmTrayCallback;
        data.hIcon = _hIcon;
        data.szTip = Truncate(initialTooltip, 127);

        _added = Shell_NotifyIconW(NimAdd, ref data);
    }

    public void UpdateTooltip(string tooltip)
    {
        if (!_added || _disposed || _messageSink is null)
        {
            return;
        }

        var data = CreateBaseData();
        data.uFlags = NifTip;
        data.szTip = Truncate(tooltip, 127);
        Shell_NotifyIconW(NimModify, ref data);
    }

    /// <summary>
    /// Displays a Windows Notification Center Toast / Tray Balloon notification (guaranteed fallback for Exclusive Fullscreen games).
    /// </summary>
    public void ShowToastNotification(string title, string message, bool isWarning = false)
    {
        if (!_added || _disposed || _messageSink is null)
        {
            return;
        }

        var data = CreateBaseData();
        data.uFlags = NifInfo;
        data.szInfoTitle = Truncate(title, 63);
        data.szInfo = Truncate(message, 255);
        if (_hIcon != IntPtr.Zero)
        {
            // Use custom Enkrateia emblem instead of generic Windows info/warning icon
            data.dwInfoFlags = NiifUser | NiifLargeIcon;
            data.hBalloonIcon = _hIcon;
        }
        else
        {
            data.dwInfoFlags = isWarning ? NiifWarning : NiifInfo;
        }
        Shell_NotifyIconW(NimModify, ref data);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmTrayCallback)
        {
            int mouseMsg = (int)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg is WmLButtonUp or WmLButtonDblClk)
            {
                handled = true;
                Application.Current?.Dispatcher.BeginInvoke(_onRestoreRequested);
            }
            else if (mouseMsg == WmRButtonUp)
            {
                handled = true;
                Application.Current?.Dispatcher.BeginInvoke(ShowTrayContextMenu);
            }
        }

        return IntPtr.Zero;
    }

    private void ShowTrayContextMenu()
    {
        var menu = new ContextMenu
        {
            Background = new SolidColorBrush(Color.FromRgb(0x11, 0x15, 0x1F)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xF3, 0xF4, 0xF6)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x32, 0x45)),
            BorderThickness = new Thickness(1)
        };

        var openItem = new MenuItem { Header = "Open Enkrateia Dashboard" };
        openItem.Click += (_, _) => _onRestoreRequested();

        menu.Items.Add(openItem);
        menu.Items.Add(new Separator());
        if (_allowQuitUi)
        {
            var exitItem = new MenuItem { Header = "Quit UI Client (Background Service Stays Active)" };
            exitItem.Click += (_, _) => _onExitUiRequested();
            menu.Items.Add(exitItem);
        }
        else
        {
            var lockedItem = new MenuItem
            {
                Header = "Quit Disabled — Focus Mode Active",
                IsEnabled = false
            };
            menu.Items.Add(lockedItem);
        }
        menu.IsOpen = true;
    }

    private NotifyIconDataW CreateBaseData() =>
        new()
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconDataW>(),
            hWnd = _messageSink?.Handle ?? IntPtr.Zero,
            uID = 1001,
            szTip = string.Empty,
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };

    private static string Truncate(string value, int maxChars) =>
        string.IsNullOrEmpty(value)
            ? string.Empty
            : value.Length <= maxChars ? value : value[..maxChars];

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        if (_added && _messageSink is not null)
        {
            var data = CreateBaseData();
            Shell_NotifyIconW(NimDelete, ref data);
            _added = false;
        }

        _messageSink?.Dispose();
        _messageSink = null;

        if (_ownsIconHandle && _hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
            _ownsIconHandle = false;
        }

        _disposed = true;
    }

    private static IntPtr LoadEnkrateiaTrayIcon(out bool ownsHandle)
    {
        ownsHandle = false;

        // 1. Prefer crisp multi-resolution enkrateia.ico shipped beside Enkrateia.UI.exe
        string icoPath = System.IO.Path.Combine(AppContext.BaseDirectory, "enkrateia.ico");
        if (System.IO.File.Exists(icoPath))
        {
            IntPtr loaded = LoadImageW(IntPtr.Zero, icoPath, ImageIcon, 32, 32, LrLoadFromFile);
            if (loaded != IntPtr.Zero)
            {
                ownsHandle = true;
                return loaded;
            }
        }

        // 2. Fallback: extract embedded ApplicationIcon from Enkrateia.UI.exe itself
        string? exePath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exePath))
        {
            IntPtr[] smallIcons = new IntPtr[1];
            uint count = ExtractIconExW(exePath, 0, null, smallIcons, 1);
            if (count > 0 && smallIcons[0] != IntPtr.Zero)
            {
                ownsHandle = true;
                return smallIcons[0];
            }
        }

        // 3. Final system fallback
        return LoadIconW(IntPtr.Zero, IdiShield);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconDataW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NotifyIconDataW lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ExtractIconExW(string lpszFile, int nIconIndex, IntPtr[]? phiconLarge, IntPtr[]? phiconSmall, uint nIcons);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
