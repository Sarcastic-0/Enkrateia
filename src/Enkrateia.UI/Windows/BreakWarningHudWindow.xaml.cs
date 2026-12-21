using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Enkrateia.UI.Windows;

/// <summary>
/// Compact, always-on-top, non-focus-stealing, click-through floating corner HUD.
/// Uses Win32 WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT | WS_EX_LAYERED so active games
/// never lose keyboard/mouse focus while displaying either:
/// 1. The 5-Minute Break Ending live MM:SS countdown ("Break Ending — Save &amp; Close Game"), or
/// 2. The Valorant Match Grace Period minimal corner badge.
/// </summary>
public partial class BreakWarningHudWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExLayered = 0x00080000;
    private const int WsExNoActivate = 0x08000000;

    private static readonly SolidColorBrush AmberBrush = CreateFrozenBrush(0xF5, 0x9E, 0x0B);
    private static readonly SolidColorBrush AmberTextBrush = CreateFrozenBrush(0xFB, 0xBF, 0x24);
    private static readonly SolidColorBrush AmberPillBg = CreateFrozenBrush(0x1F, 0x1A, 0x12);
    private static readonly SolidColorBrush CrimsonBrush = CreateFrozenBrush(0xEF, 0x44, 0x44);
    private static readonly SolidColorBrush CrimsonPillBg = CreateFrozenBrush(0x28, 0x11, 0x15);
    private static readonly SolidColorBrush IndigoBrush = CreateFrozenBrush(0x63, 0x66, 0xF1);
    private static readonly SolidColorBrush IndigoTextBrush = CreateFrozenBrush(0xA5, 0xB4, 0xFC);
    private static readonly SolidColorBrush IndigoPillBg = CreateFrozenBrush(0x14, 0x17, 0x2B);

    public BreakWarningHudWindow()
    {
        InitializeComponent();
        PositionTopRightCorner();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            int exStyle = GetWindowLongW(hwnd, GwlExStyle);
            SetWindowLongW(hwnd, GwlExStyle, exStyle | WsExNoActivate | WsExToolWindow | WsExTransparent | WsExLayered);
        }
    }

    public void UpdateBreakWarningState(TimeSpan remaining)
    {
        PositionTopRightCorner();

        int totalSec = Math.Max(0, (int)Math.Ceiling(remaining.TotalSeconds));
        int mins = totalSec / 60;
        int secs = totalSec % 60;
        CountdownText.Text = $"{mins:D2}:{secs:D2}";

        bool isFinalMinute = totalSec <= 60;
        HeaderText.Text = "BREAK ENDING — SAVE & CLOSE GAME";
        SubtitleText.Text = isFinalMinute
            ? "Final minute! Automatic Hard Cut at 00:00"
            : "Save game progress now before Hard Cut";

        HudCardBorder.BorderBrush = isFinalMinute ? CrimsonBrush : AmberBrush;
        AccentDot.Fill = isFinalMinute ? CrimsonBrush : AmberBrush;
        CountdownPill.Background = isFinalMinute ? CrimsonPillBg : AmberPillBg;
        CountdownPill.BorderBrush = isFinalMinute ? CrimsonBrush : AmberBrush;
        CountdownText.Foreground = isFinalMinute ? CrimsonBrush : AmberTextBrush;

        if (!IsVisible)
        {
            Show();
        }
    }

    public void UpdateValorantGraceState(TimeSpan graceCapRemaining)
    {
        PositionTopRightCorner();

        int totalSec = Math.Max(0, (int)Math.Ceiling(graceCapRemaining.TotalSeconds));
        int mins = totalSec / 60;
        int secs = totalSec % 60;

        HeaderText.Text = "VALORANT MATCH GRACE PERIOD";
        SubtitleText.Text = "Will close automatically when match ends";
        CountdownText.Text = $"{mins:D2}:{secs:D2}";

        HudCardBorder.BorderBrush = IndigoBrush;
        AccentDot.Fill = IndigoBrush;
        CountdownPill.Background = IndigoPillBg;
        CountdownPill.BorderBrush = IndigoBrush;
        CountdownText.Foreground = IndigoTextBrush;

        if (!IsVisible)
        {
            Show();
        }
    }

    public void HideHud()
    {
        if (IsVisible)
        {
            Hide();
        }
    }

    private void PositionTopRightCorner()
    {
        Rect workArea = SystemParameters.WorkArea;
        Left = workArea.Right - Width - 20;
        Top = workArea.Top + 20;
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int SetWindowLongW(IntPtr hWnd, int nIndex, int dwNewLong);
}
