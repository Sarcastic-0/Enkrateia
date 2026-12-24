using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using Enkrateia.Core.DomainParsing;

namespace Enkrateia.UI.Guard;

/// <summary>
/// Windows UI Automation (UIAutomationClient) implementation of IForegroundBrowserInspector for
/// Chrome, Edge, Brave, Opera, and Firefox. Caches process names and per-HWND address bar elements for near-zero CPU.
/// </summary>
public sealed class WindowsUiAutomationBrowserInspector : IForegroundBrowserInspector
{
    private int _cachedPid;
    private string? _cachedProcessName;

    private IntPtr _cachedAddressBarHwnd;
    private AutomationElement? _cachedAddressBarElement;

    public ForegroundWindowInfo? GetForegroundWindowInfo()
    {
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
        {
            return null;
        }

        _ = GetWindowThreadProcessId(hwnd, out uint rawPid);
        int pid = unchecked((int)rawPid);
        if (pid <= 0)
        {
            return null;
        }

        string? procName;
        if (pid == _cachedPid && _cachedProcessName is not null)
        {
            procName = _cachedProcessName;
        }
        else
        {
            try
            {
                using Process proc = Process.GetProcessById(pid);
                procName = proc.ProcessName;
                _cachedPid = pid;
                _cachedProcessName = procName;
            }
            catch
            {
                return null;
            }
        }

        return new ForegroundWindowInfo(hwnd, pid, procName);
    }

    public string? TryReadAddressBarUrl(IntPtr browserHwnd, string browserProcessName)
    {
        if (browserHwnd == IntPtr.Zero)
        {
            return null;
        }

        // Fast path: reuse cached AutomationElement for the same foreground browser HWND
        if (_cachedAddressBarHwnd == browserHwnd && _cachedAddressBarElement is not null)
        {
            if (TryReadValuePattern(_cachedAddressBarElement, out string? cachedValue))
            {
                return cachedValue;
            }

            // Element went stale (e.g. window recreated) -> clear cache and re-resolve below
            _cachedAddressBarElement = null;
            _cachedAddressBarHwnd = IntPtr.Zero;
        }

        try
        {
            AutomationElement? root = AutomationElement.FromHandle(browserHwnd);
            if (root is null)
            {
                return null;
            }

            AutomationElement? addressBar = FindAddressBarElement(root, browserProcessName);
            if (addressBar is null)
            {
                return null;
            }

            _cachedAddressBarHwnd = browserHwnd;
            _cachedAddressBarElement = addressBar;

            return TryReadValuePattern(addressBar, out string? url) ? url : null;
        }
        catch
        {
            return null;
        }
    }

    private static AutomationElement? FindAddressBarElement(AutomationElement root, string browserProcessName)
    {
        // 1. Generic Gecko/Firefox fast path (Firefox, Zen, LibreWolf, Waterfox, Floorp, Tor, Pale Moon, etc.)
        var geckoCondition = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
            new OrCondition(
                new PropertyCondition(AutomationElement.AutomationIdProperty, "urlbar-input"),
                new PropertyCondition(AutomationElement.AutomationIdProperty, "urlbar")));

        AutomationElement? geckoBar = root.FindFirst(TreeScope.Descendants, geckoCondition);
        if (geckoBar is not null)
        {
            return geckoBar;
        }

        // 2. Generic Chromium fast path (Chrome, Edge, Brave, Opera/GX, Vivaldi, Arc, Thorium, Comet, Dia, Yandex, etc.)
        var ctrlLCondition = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
            new PropertyCondition(AutomationElement.AccessKeyProperty, "Ctrl+L"));

        AutomationElement? byAccessKey = root.FindFirst(TreeScope.Descendants, ctrlLCondition);
        if (byAccessKey is not null)
        {
            return byAccessKey;
        }

        var standardNameCondition = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
            new OrCondition(
                new PropertyCondition(AutomationElement.NameProperty, "Address and search bar"),
                new PropertyCondition(AutomationElement.NameProperty, "Address bar"),
                new PropertyCondition(AutomationElement.NameProperty, "Address")));

        AutomationElement? byStandardName = root.FindFirst(TreeScope.Descendants, standardNameCondition);
        if (byStandardName is not null)
        {
            return byStandardName;
        }

        // 3. Universal Chromium / Gecko / Custom Browser Fallback:
        //    Inspect all ControlType.Edit descendants with ValuePattern using generic address-bar heuristics
        //    so any newly installed or niche browser works out of the box without hardcoded selectors.
        AutomationElementCollection edits = root.FindAll(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));

        foreach (AutomationElement edit in edits)
        {
            try
            {
                if (edit.TryGetCurrentPattern(ValuePattern.Pattern, out object? patternObj) &&
                    patternObj is ValuePattern vp)
                {
                    string? automationId = edit.Current.AutomationId;
                    string? name = edit.Current.Name;
                    string? val = vp.Current.Value;

                    if (IsLikelyAddressBarCandidate(automationId, name, val))
                    {
                        return edit;
                    }
                }
            }
            catch
            {
            }
        }

        return null;
    }

    /// <summary>
    /// Generic heuristic classifying whether an Edit UI Automation control (supporting ValuePattern)
    /// is a browser address bar across Chromium, Gecko, and niche/newly installed browsers.
    /// </summary>
    public static bool IsLikelyAddressBarCandidate(string? automationId, string? name, string? currentValue)
    {
        // Reject obvious non-URL page form fields (passwords, login inputs, comment boxes)
        if (!string.IsNullOrWhiteSpace(name) &&
            (name.Contains("password", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("username", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("email", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("comment", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(automationId) &&
            (automationId.Contains("url", StringComparison.OrdinalIgnoreCase) ||
             automationId.Contains("address", StringComparison.OrdinalIgnoreCase) ||
             automationId.Contains("omnibox", StringComparison.OrdinalIgnoreCase) ||
             automationId.Contains("location", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(name) &&
            (name.Contains("address", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("url", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("location", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("search or enter", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("search with", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // ValuePattern fallback: holds an active URL or valid navigable domain
        if (!string.IsNullOrWhiteSpace(currentValue))
        {
            string trimmed = currentValue.Trim();
            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                DomainSuffixMatcher.TryExtractHostFromAddressBar(trimmed, out _))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryReadValuePattern(AutomationElement element, out string? value)
    {
        value = null;
        try
        {
            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out object? patternObj) &&
                patternObj is ValuePattern vp)
            {
                value = vp.Current.Value;
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    public string? TryReadWindowTitle(IntPtr windowHwnd)
    {
        if (windowHwnd == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            int len = GetWindowTextLength(windowHwnd);
            if (len <= 0 || len > 2048)
            {
                return null;
            }

            var sb = new StringBuilder(len + 1);
            int copied = GetWindowText(windowHwnd, sb, sb.Capacity);
            return copied > 0 ? sb.ToString() : null;
        }
        catch
        {
            return null;
        }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
}

/// <summary>
/// Safely sends Ctrl+W via Win32 SendInput ONLY after confirming the exact offending browser HWND
/// is still the active foreground window, closing ONLY the offending tab.
/// </summary>
public sealed class Win32CtrlWTabCloser : IBrowserTabCloser
{
    private const uint InputKeyboard = 1;
    private const ushort VkControl = 0x11;
    private const ushort VkW = 0x57;
    private const uint KeyEventFKeyUp = 0x0002;

    public bool TryCloseActiveTabIfStillForeground(IntPtr expectedBrowserHwnd)
    {
        if (expectedBrowserHwnd == IntPtr.Zero)
        {
            return false;
        }

        // Re-verify foreground window immediately prior to sending Ctrl+W so we never close an unrelated app's tab!
        if (GetForegroundWindow() != expectedBrowserHwnd)
        {
            return false;
        }

        Input[] inputs =
        [
            CreateKeyInput(VkControl, keyUp: false),
            CreateKeyInput(VkW, keyUp: false),
            CreateKeyInput(VkW, keyUp: true),
            CreateKeyInput(VkControl, keyUp: true)
        ];

        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
        return sent == inputs.Length;
    }

    private static Input CreateKeyInput(ushort vk, bool keyUp) =>
        new()
        {
            Type = InputKeyboard,
            Union = new InputUnion
            {
                Keyboard = new KeyboardInput
                {
                    VirtualKey = vk,
                    ScanCode = 0,
                    Flags = keyUp ? KeyEventFKeyUp : 0u,
                    Time = 0,
                    ExtraInfo = IntPtr.Zero
                }
            }
        };

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint SendInput(uint nInputs, Input[] pInputs, int cbSize);
}
