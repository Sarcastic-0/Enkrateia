using System.Collections.Frozen;
using Enkrateia.Core.DomainParsing;

namespace Enkrateia.UI.Guard;

public readonly record struct ForegroundWindowInfo(
    IntPtr WindowHandle,
    int ProcessId,
    string ProcessName);

public enum BrowserGuardTickOutcome
{
    NoForegroundWindow = 0,
    NotABrowser = 1,
    NoUrlAvailable = 2,
    CachedUnchanged = 3,
    Allowed = 4,
    BlockedAndTabClosed = 5,
    BlockedButFocusChangedBeforeClose = 6
}

public interface IForegroundBrowserInspector
{
    ForegroundWindowInfo? GetForegroundWindowInfo();
    string? TryReadAddressBarUrl(IntPtr browserHwnd, string browserProcessName);
    string? TryReadWindowTitle(IntPtr windowHwnd) => null;
}

public interface IBrowserTabCloser
{
    bool TryCloseActiveTabIfStillForeground(IntPtr expectedBrowserHwnd);
}

/// <summary>
/// Layer 2 VPN-proof, URL-level Browser Guard running in the interactive user desktop session (Enkrateia.UI).
/// Polls active foreground browser windows every ~400 ms via Windows UI Automation, matches normalized hosts
/// in O(1) against the 195k+ permanent FrozenSet (24/7) and session FrozenSet (when STUDY_LOCKED),
/// and closes ONLY the offending tab (scoped Ctrl+W) regardless of active VPN, proxy, or Incognito mode.
/// </summary>
public sealed class BrowserUrlGuard : IDisposable
{
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(400);

    private readonly DomainSuffixMatcher _matcher;
    private readonly IForegroundBrowserInspector _inspector;
    private readonly IBrowserTabCloser _tabCloser;
    private readonly Action<string, DomainBlockReason>? _onBlockedCallback;
    private readonly TimeSpan _pollInterval;

    private volatile FrozenSet<string> _monitoredBrowserProcesses =
        InstalledBrowserScanner.BuiltInBrowserProcessNames.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private IntPtr _lastCheckedHwnd;
    private string? _lastCheckedRawUrl;
    private long _lastCheckedMatcherRevision = -1;

    private string? _lastNotifiedHost;
    private long _lastNotifiedTickMs;

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private bool _disposed;

    public BrowserUrlGuard(
        DomainSuffixMatcher matcher,
        IForegroundBrowserInspector inspector,
        IBrowserTabCloser tabCloser,
        Action<string, DomainBlockReason>? onBlockedCallback = null,
        TimeSpan? pollInterval = null)
    {
        _matcher = matcher ?? throw new ArgumentNullException(nameof(matcher));
        _inspector = inspector ?? throw new ArgumentNullException(nameof(inspector));
        _tabCloser = tabCloser ?? throw new ArgumentNullException(nameof(tabCloser));
        _onBlockedCallback = onBlockedCallback;
        _pollInterval = pollInterval ?? DefaultPollInterval;
    }

    public int MonitoredBrowserCount => _monitoredBrowserProcesses.Count;

    /// <summary>
    /// Atomically updates the monitored browser executable set (merging built-in + dynamically discovered browsers).
    /// </summary>
    public void UpdateMonitoredBrowsers(IEnumerable<string> processNames)
    {
        ArgumentNullException.ThrowIfNull(processNames);
        var merged = new HashSet<string>(InstalledBrowserScanner.BuiltInBrowserProcessNames, StringComparer.OrdinalIgnoreCase);
        foreach (string raw in processNames)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string cleaned = raw.Trim();
            if (cleaned.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                cleaned = cleaned[..^4];
            }
            if (!string.IsNullOrWhiteSpace(cleaned))
            {
                merged.Add(cleaned);
            }
        }
        _monitoredBrowserProcesses = merged.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    }

    public bool IsSupportedBrowserProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        string normalized = processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? processName[..^4]
            : processName;

        return _monitoredBrowserProcesses.Contains(normalized);
    }

    public void Start()
    {
        if (_disposed || _cts is not null)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        CancellationToken token = _cts.Token;
        _loopTask = Task.Run(() => RunPollingLoopAsync(token), CancellationToken.None);
    }

    /// <summary>
    /// Evaluates the current foreground window once. Exposed publicly for deterministic unit testing.
    /// </summary>
    public BrowserGuardTickOutcome EvaluateOnce()
    {
        if (_matcher.PermanentCount == 0 && (!_matcher.IsSessionBlockingActive || _matcher.SessionCount == 0))
        {
            return BrowserGuardTickOutcome.Allowed;
        }

        ForegroundWindowInfo? fg = _inspector.GetForegroundWindowInfo();
        if (fg is null || fg.Value.WindowHandle == IntPtr.Zero)
        {
            return BrowserGuardTickOutcome.NoForegroundWindow;
        }

        bool isKnownBrowser = IsSupportedBrowserProcess(fg.Value.ProcessName);
        string? windowTitle = null;
        if (!isKnownBrowser)
        {
            // Portable browser fallback: check window title ONLY if it matches a known browser window suffix (zero false positives on IDEs/editors).
            windowTitle = _inspector.TryReadWindowTitle(fg.Value.WindowHandle);
            if (!DomainSuffixMatcher.IsLikelyBrowserWindowTitle(windowTitle))
            {
                return BrowserGuardTickOutcome.NotABrowser;
            }
        }

        string? rawUrl = isKnownBrowser
            ? _inspector.TryReadAddressBarUrl(fg.Value.WindowHandle, fg.Value.ProcessName)
            : null;

        bool usingTitleFallback = false;
        string? checkKey = rawUrl;
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            windowTitle ??= _inspector.TryReadWindowTitle(fg.Value.WindowHandle);
            if (string.IsNullOrWhiteSpace(windowTitle))
            {
                return BrowserGuardTickOutcome.NoUrlAvailable;
            }

            usingTitleFallback = true;
            checkKey = "title:" + windowTitle;
        }

        long currentRevision = _matcher.Revision;
        if (fg.Value.WindowHandle == _lastCheckedHwnd &&
            currentRevision == _lastCheckedMatcherRevision &&
            string.Equals(checkKey, _lastCheckedRawUrl, StringComparison.Ordinal))
        {
            return BrowserGuardTickOutcome.CachedUnchanged;
        }

        DomainBlockReason reason = usingTitleFallback
            ? _matcher.MatchWindowTitle(windowTitle, out string matchedHost)
            : _matcher.MatchAddressBarUrl(rawUrl, out matchedHost);

        if (reason == DomainBlockReason.NotBlocked && !usingTitleFallback)
        {
            // Secondary title check if address bar returned a non-matching value
            windowTitle ??= _inspector.TryReadWindowTitle(fg.Value.WindowHandle);
            if (!string.IsNullOrWhiteSpace(windowTitle))
            {
                reason = _matcher.MatchWindowTitle(windowTitle, out matchedHost);
            }
        }

        if (reason == DomainBlockReason.NotBlocked)
        {
            _lastCheckedHwnd = fg.Value.WindowHandle;
            _lastCheckedRawUrl = checkKey;
            _lastCheckedMatcherRevision = currentRevision;
            return BrowserGuardTickOutcome.Allowed;
        }

        // Blocked match! Close ONLY the offending tab while confirming exact browser HWND is still foreground.
        bool closed = _tabCloser.TryCloseActiveTabIfStillForeground(fg.Value.WindowHandle);

        // Clear URL cache so an immediately exposed blocked adjacent tab is also caught on the next tick.
        _lastCheckedRawUrl = null;

        if (!closed)
        {
            return BrowserGuardTickOutcome.BlockedButFocusChangedBeforeClose;
        }

        long nowTick = Environment.TickCount64;
        bool shouldNotify = !string.Equals(_lastNotifiedHost, matchedHost, StringComparison.OrdinalIgnoreCase) ||
                            (nowTick - _lastNotifiedTickMs) >= 1200;

        if (shouldNotify)
        {
            _lastNotifiedHost = matchedHost;
            _lastNotifiedTickMs = nowTick;
            try
            {
                _onBlockedCallback?.Invoke(matchedHost, reason);
            }
            catch
            {
            }
        }

        return BrowserGuardTickOutcome.BlockedAndTabClosed;
    }

    private async Task RunPollingLoopAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(_pollInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                try
                {
                    EvaluateOnce();
                }
                catch
                {
                    // UI Automation transient COM exceptions must never terminate the guard loop.
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _cts?.Cancel();
            _cts?.Dispose();
        }
        catch
        {
        }
        _cts = null;
    }
}
