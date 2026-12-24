using System.Diagnostics;
using Enkrateia.Core.Abstractions;
using Enkrateia.Core.Blocking;
using Microsoft.Extensions.Logging;

namespace Enkrateia.Platform.Linux.Blocking;

/// <summary>
/// Linux process blocker &amp; watchdog using /proc/&lt;pid&gt;/comm and /proc/&lt;pid&gt;/exe (no root memory reads).
/// </summary>
public sealed class LinuxProcessBlocker : IProcessBlocker, IDisposable
{
    private readonly ILogger? _logger;
    private readonly object _sync = new();
    private HashSet<string> _blockedExes = new(StringComparer.OrdinalIgnoreCase);
    private string[] _blockedDirs = Array.Empty<string>();
    private CancellationTokenSource? _watchdogCts;
    private Task? _watchdogTask;

    public LinuxProcessBlocker(ILogger? logger = null)
    {
        _logger = logger;
    }

    public void StartWatchdog()
    {
        if (_watchdogCts is not null) return;
        _watchdogCts = new CancellationTokenSource();
        CancellationToken ct = _watchdogCts.Token;
        _watchdogTask = Task.Run(() => RunWatchdogLoopAsync(ct), CancellationToken.None);
    }

    public Task ApplyLaunchBlocksAsync(IReadOnlyCollection<string> executableNames, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            foreach (string exe in executableNames)
            {
                string norm = NormalizeProcessName(exe);
                if (!string.IsNullOrEmpty(norm)) _blockedExes.Add(norm);
            }
        }
        return Task.CompletedTask;
    }

    public Task ClearAllLaunchBlocksAsync(CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            _blockedExes.Clear();
            _blockedDirs = Array.Empty<string>();
        }
        return Task.CompletedTask;
    }

    public Task<int> TerminateBlockedProcessesAsync(
        IReadOnlyCollection<string> executableNames,
        bool excludeValorant,
        CancellationToken cancellationToken = default)
    {
        var targets = new HashSet<string>(
            executableNames.Select(NormalizeProcessName).Where(n => !string.IsNullOrEmpty(n)),
            StringComparer.OrdinalIgnoreCase);

        if (targets.Count == 0)
        {
            return Task.FromResult(0);
        }

        int killed = 0;
        int selfPid = Environment.ProcessId;

        foreach (Process proc in Process.GetProcesses())
        {
            using (proc)
            {
                try
                {
                    if (proc.Id == selfPid) continue;
                    string procName = NormalizeProcessName(proc.ProcessName);
                    if (targets.Contains(procName))
                    {
                        proc.Kill(entireProcessTree: true);
                        killed++;
                        _logger?.LogInformation("Terminated blocked Linux process {Process} (PID {Pid}).", proc.ProcessName, proc.Id);
                    }
                }
                catch
                {
                }
            }
        }

        return Task.FromResult(killed);
    }

    public Task<bool> IsAnyBlockedAppRunningAsync(
        IReadOnlyCollection<string> executableNames,
        bool excludeValorant,
        CancellationToken cancellationToken = default)
    {
        var targets = new HashSet<string>(
            executableNames.Select(NormalizeProcessName).Where(n => !string.IsNullOrEmpty(n)),
            StringComparer.OrdinalIgnoreCase);

        if (targets.Count == 0) return Task.FromResult(false);

        foreach (Process proc in Process.GetProcesses())
        {
            using (proc)
            {
                try
                {
                    if (targets.Contains(NormalizeProcessName(proc.ProcessName)))
                    {
                        return Task.FromResult(true);
                    }
                }
                catch
                {
                }
            }
        }

        return Task.FromResult(false);
    }

    public Task UpdateActiveWatchdogTargetsAsync(
        IReadOnlyCollection<string> executableNames,
        IReadOnlyCollection<string> blockedDirectories,
        CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            _blockedExes = new HashSet<string>(
                executableNames.Select(NormalizeProcessName).Where(n => !string.IsNullOrEmpty(n)),
                StringComparer.OrdinalIgnoreCase);
            _blockedDirs = blockedDirectories
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(d => d.TrimEnd('/', '\\'))
                .ToArray();
        }
        return Task.CompletedTask;
    }

    private async Task RunWatchdogLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1500));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                string[] exes;
                string[] dirs;
                lock (_sync)
                {
                    exes = _blockedExes.ToArray();
                    dirs = _blockedDirs;
                }

                // 24/7 Permanent Tor Browser Shield (active in ALL states including IDLE & DOPAMINE_BREAK; normal Firefox & VPNs untouched)
                if (OperatingSystem.IsLinux())
                {
                    TerminateTorBrowserProcessesLinux();
                }

                if (exes.Length == 0 && dirs.Length == 0) continue;

                if (exes.Length > 0)
                {
                    await TerminateBlockedProcessesAsync(exes, excludeValorant: false, ct).ConfigureAwait(false);
                }

                if (dirs.Length > 0 && OperatingSystem.IsLinux())
                {
                    TerminateProcessesInBlockedLinuxDirectories(dirs);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void TerminateTorBrowserProcessesLinux()
    {
        if (!Directory.Exists("/proc")) return;
        int selfPid = Environment.ProcessId;

        foreach (string procDir in Directory.EnumerateDirectories("/proc"))
        {
            string leaf = Path.GetFileName(procDir);
            if (!int.TryParse(leaf, out int pid) || pid == selfPid) continue;

            try
            {
                string commPath = Path.Combine(procDir, "comm");
                if (!File.Exists(commPath)) continue;
                string comm = File.ReadAllText(commPath).Trim();

                bool isTor = TorBrowserDetector.IsTorBrowserProcess(comm);
                string? exePath = null;
                string? cmdLine = null;

                if (!isTor && TorBrowserDetector.RequiresPathInspection(comm))
                {
                    try
                    {
                        exePath = File.ResolveLinkTarget(Path.Combine(procDir, "exe"), returnFinalTarget: true)?.FullName;
                    }
                    catch
                    {
                    }

                    try
                    {
                        string cmdPath = Path.Combine(procDir, "cmdline");
                        if (File.Exists(cmdPath))
                        {
                            cmdLine = File.ReadAllText(cmdPath).Replace('\0', ' ');
                        }
                    }
                    catch
                    {
                    }

                    isTor = TorBrowserDetector.IsTorBrowserProcess(comm, exePath, cmdLine);
                }

                if (isTor)
                {
                    using Process p = Process.GetProcessById(pid);
                    p.Kill(entireProcessTree: true);
                    _logger?.LogInformation("24/7 Tor Shield terminated Linux Tor Browser process {Comm} (PID {Pid}).", comm, pid);
                }
            }
            catch
            {
            }
        }
    }

    private void TerminateProcessesInBlockedLinuxDirectories(string[] dirs)
    {
        if (!Directory.Exists("/proc")) return;
        int selfPid = Environment.ProcessId;

        foreach (string procDir in Directory.EnumerateDirectories("/proc"))
        {
            string leaf = Path.GetFileName(procDir);
            if (!int.TryParse(leaf, out int pid) || pid == selfPid) continue;

            try
            {
                string exeLink = Path.Combine(procDir, "exe");
                FileSystemInfo? target = File.ResolveLinkTarget(exeLink, returnFinalTarget: true);
                if (target is null) continue;

                foreach (string blockedDir in dirs)
                {
                    if (target.FullName.StartsWith(blockedDir, StringComparison.OrdinalIgnoreCase))
                    {
                        using Process p = Process.GetProcessById(pid);
                        p.Kill(entireProcessTree: true);
                        _logger?.LogInformation("Watchdog terminated Linux process in blocked directory: {Path}", target.FullName);
                        break;
                    }
                }
            }
            catch
            {
            }
        }
    }

    public static string NormalizeProcessName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string name = Path.GetFileName(raw.Trim());
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }
        return name;
    }

    public void Dispose()
    {
        try { _watchdogCts?.Cancel(); } catch { }
        _watchdogCts?.Dispose();
        _watchdogCts = null;
    }
}
