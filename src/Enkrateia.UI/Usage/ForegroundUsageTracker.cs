using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Enkrateia.Core.Models;

namespace Enkrateia.UI.Usage;

public readonly record struct ForegroundActivitySample(
    string? ExecutableName,
    string? DisplayName,
    TimeSpan UserIdleDuration);

public interface IForegroundActivitySampler
{
    ForegroundActivitySample CaptureSample();
}

/// <summary>
/// 100% Vanguard-safe passive Win32 foreground activity sampler.
/// Uses ONLY GetForegroundWindow + GetWindowThreadProcessId + Process.ProcessName (cached per PID) + GetLastInputInfo.
/// NEVER opens game process memory (no OpenProcess/ReadProcessMemory) and NEVER reads window contents.
/// </summary>
public sealed class Win32ForegroundActivitySampler : IForegroundActivitySampler
{
    private int _cachedPid;
    private string? _cachedProcName;

    public ForegroundActivitySample CaptureSample()
    {
        TimeSpan idle = GetUserIdleDuration();
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
        {
            return new ForegroundActivitySample(null, null, idle);
        }

        _ = GetWindowThreadProcessId(hwnd, out uint rawPid);
        int pid = unchecked((int)rawPid);
        if (pid <= 0)
        {
            return new ForegroundActivitySample(null, null, idle);
        }

        string? procName;
        if (pid == _cachedPid && _cachedProcName is not null)
        {
            procName = _cachedProcName;
        }
        else
        {
            try
            {
                using Process proc = Process.GetProcessById(pid);
                procName = proc.ProcessName;
                _cachedPid = pid;
                _cachedProcName = procName;
            }
            catch
            {
                return new ForegroundActivitySample(null, null, idle);
            }
        }

        if (string.IsNullOrWhiteSpace(procName))
        {
            return new ForegroundActivitySample(null, null, idle);
        }

        string exeName = procName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? procName
            : procName + ".exe";
        return new ForegroundActivitySample(exeName, procName, idle);
    }

    private static TimeSpan GetUserIdleDuration()
    {
        var info = new LastInputInfo { CbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info))
        {
            return TimeSpan.Zero;
        }

        uint tickNow = unchecked((uint)Environment.TickCount);
        uint elapsedMs = unchecked(tickNow - info.DwTime);
        return TimeSpan.FromMilliseconds(elapsedMs);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint CbSize;
        public uint DwTime;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo plii);
}

/// <summary>
/// Tracks active foreground PC application usage every 1 second, pausing automatically after 3 minutes
/// of user inactivity (AFK) so idle time never inflates screen-time analytics, and flushes aggregated batches.
/// </summary>
public sealed class ForegroundUsageTracker : IDisposable
{
    public static readonly TimeSpan DefaultIdleThreshold = TimeSpan.FromMinutes(3);

    private static readonly HashSet<string> IgnoredShellExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "LockApp.exe",
        "SearchHost.exe",
        "ShellExperienceHost.exe",
        "StartMenuExperienceHost.exe",
        "Idle.exe"
    };

    private readonly IForegroundActivitySampler _sampler;
    private readonly TimeSpan _idleThreshold;
    private readonly Func<string, IReadOnlyList<AppUsageDelta>, IReadOnlyList<BlockedAttemptDelta>, Task>? _onFlushAsync;
    private readonly Action<TimeSpan>? _onUserIdleSampled;

    private readonly object _bufferLock = new();
    private readonly Dictionary<string, (string DisplayName, int Seconds)> _pendingSecondsByExe = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<BlockedAttemptDelta> _pendingBlockedAttempts = new();

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private bool _disposed;

    public ForegroundUsageTracker(
        IForegroundActivitySampler sampler,
        Func<string, IReadOnlyList<AppUsageDelta>, IReadOnlyList<BlockedAttemptDelta>, Task>? onFlushAsync = null,
        TimeSpan? idleThreshold = null,
        Action<TimeSpan>? onUserIdleSampled = null)
    {
        _sampler = sampler ?? throw new ArgumentNullException(nameof(sampler));
        _onFlushAsync = onFlushAsync;
        _idleThreshold = idleThreshold ?? DefaultIdleThreshold;
        _onUserIdleSampled = onUserIdleSampled;
    }

    public void Start()
    {
        if (_disposed || _cts is not null)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        CancellationToken token = _cts.Token;
        _loopTask = Task.Run(() => RunLoopAsync(token), CancellationToken.None);
    }

    /// <summary>
    /// Captures a single 1-second foreground sample. Returns true if active time was recorded, or false if idle/ignored.
    /// </summary>
    public bool SampleOneSecond()
    {
        ForegroundActivitySample sample = _sampler.CaptureSample();
        _onUserIdleSampled?.Invoke(sample.UserIdleDuration);
        if (sample.UserIdleDuration >= _idleThreshold)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(sample.ExecutableName) ||
            IgnoredShellExecutables.Contains(sample.ExecutableName))
        {
            return false;
        }

        string exe = sample.ExecutableName.Trim();
        string display = string.IsNullOrWhiteSpace(sample.DisplayName) ? exe : sample.DisplayName.Trim();

        lock (_bufferLock)
        {
            if (_pendingSecondsByExe.TryGetValue(exe, out var prev))
            {
                _pendingSecondsByExe[exe] = (display, prev.Seconds + 1);
            }
            else
            {
                _pendingSecondsByExe[exe] = (display, 1);
            }
        }

        return true;
    }

    public void RecordBlockedAttempt(string targetName, string blockKind)
    {
        if (!string.IsNullOrWhiteSpace(targetName))
        {
            _pendingBlockedAttempts.Enqueue(new BlockedAttemptDelta(targetName, blockKind));
        }
    }

    public (IReadOnlyList<AppUsageDelta> Usage, IReadOnlyList<BlockedAttemptDelta> Blocked) DrainPendingBatch()
    {
        AppUsageDelta[] usage;
        lock (_bufferLock)
        {
            if (_pendingSecondsByExe.Count == 0)
            {
                usage = Array.Empty<AppUsageDelta>();
            }
            else
            {
                usage = _pendingSecondsByExe
                    .Select(kvp => new AppUsageDelta(kvp.Key, kvp.Value.DisplayName, kvp.Value.Seconds))
                    .ToArray();
                _pendingSecondsByExe.Clear();
            }
        }

        var blocked = new List<BlockedAttemptDelta>();
        while (_pendingBlockedAttempts.TryDequeue(out BlockedAttemptDelta? item))
        {
            blocked.Add(item);
        }

        return (usage, blocked);
    }

    public async Task FlushNowAsync()
    {
        if (_onFlushAsync is null)
        {
            return;
        }

        (IReadOnlyList<AppUsageDelta> usage, IReadOnlyList<BlockedAttemptDelta> blocked) = DrainPendingBatch();
        if (usage.Count == 0 && blocked.Count == 0)
        {
            return;
        }

        string localDate = DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        try
        {
            await _onFlushAsync(localDate, usage, blocked).ConfigureAwait(false);
        }
        catch
        {
            // Re-queue usage deltas if service IPC was temporarily unavailable
            lock (_bufferLock)
            {
                foreach (AppUsageDelta d in usage)
                {
                    if (_pendingSecondsByExe.TryGetValue(d.ExecutableName, out var prev))
                    {
                        _pendingSecondsByExe[d.ExecutableName] = (d.DisplayName, prev.Seconds + d.ActiveSeconds);
                    }
                    else
                    {
                        _pendingSecondsByExe[d.ExecutableName] = (d.DisplayName, d.ActiveSeconds);
                    }
                }
            }
            foreach (BlockedAttemptDelta b in blocked)
            {
                _pendingBlockedAttempts.Enqueue(b);
            }
        }
    }

    private async Task RunLoopAsync(CancellationToken token)
    {
        int secondsSinceFlush = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                try
                {
                    SampleOneSecond();
                }
                catch
                {
                }

                secondsSinceFlush++;
                if (secondsSinceFlush >= 30)
                {
                    secondsSinceFlush = 0;
                    await FlushNowAsync().ConfigureAwait(false);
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
