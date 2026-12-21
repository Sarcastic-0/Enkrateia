using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Enkrateia.BlockedStub;

public partial class BlockedWindow : Window
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private readonly DispatcherTimer _autoCloseTimer;
    private int _remainingSeconds = 5;

    public BlockedWindow(string targetExe)
    {
        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                int enabled = 1;
                DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int));
            }
        };

        MessageText.Text =
            $"Launch of '{targetExe}' was intercepted because an Enkrateia Study Session is currently locked. " +
            "It will unlock automatically during your next scheduled Dopamine Break.";
        UpdateCountdownLabel();

        _autoCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _autoCloseTimer.Tick += (_, _) =>
        {
            _remainingSeconds--;
            if (_remainingSeconds <= 0)
            {
                _autoCloseTimer.Stop();
                Close();
                return;
            }
            UpdateCountdownLabel();
        };
        _autoCloseTimer.Start();
    }

    private void UpdateCountdownLabel()
    {
        AutoCloseText.Text = $"Auto-closing in {_remainingSeconds}s";
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e)
    {
        _autoCloseTimer.Stop();
        Close();
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
