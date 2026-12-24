using System.Diagnostics;
using System.Management;
using Enkrateia.Core.Abstractions;
using Enkrateia.Core.Blocking;
using Enkrateia.Core.Configuration;
using Enkrateia.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace Enkrateia.Platform.Windows.Blocking;

/// <summary>
/// Dual-layer Windows IProcessBlocker:
/// 1. IFEO Registry Debugger interception (HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\&lt;exe&gt;)
///    tagged with EnkrateiaManaged=1 so clean recovery never touches unrelated developer IFEO entries.
/// 2. Background Process Watchdog (1.5s polling + WMI Win32_ProcessStartTrace event listener) to terminate running or
///    renamed child processes inside blocked game folders, strictly honoring excludeValorant without touching game memory.
/// </summary>
public sealed class IfeoAndWatchdogProcessBlocker : IProcessBlocker, IAsyncDisposable
{
    public const string DefaultIfeoBaseKeyPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options";
    public const string ManagedMarkerValueName = "EnkrateiaManaged";

    /// <summary>
    /// Protected Windows OS &amp; Enkrateia binaries that can NEVER be added to IFEO or killed.
    /// </summary>
    private static readonly HashSet<string> ProtectedSystemExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "smss.exe", "csrss.exe", "wininit.exe", "services.exe",
        "lsass.exe", "svchost.exe", "winlogon.exe", "explorer.exe", "dwm.exe", "conhost.exe",
        "cmd.exe", "powershell.exe", "pwsh.exe", "taskmgr.exe", "regedit.exe", "mmc.exe",
        "sc.exe", "netsh.exe", "ipconfig.exe", "msiexec.exe", "dllhost.exe", "sihost.exe",
        "taskhostw.exe", "RuntimeBroker.exe", "SearchHost.exe", "StartMenuExperienceHost.exe",
        "vgc.exe", "vgtray.exe", // Riot Vanguard anti-cheat service/tray: NEVER kill or block Vanguard itself!
        "Enkrateia.Service.exe", "Enkrateia.UI.exe", "Enkrateia.BlockedStub.exe"
    };

    private readonly RegistryKey _rootHive;
    private readonly string _ifeoBaseSubKeyPath;
    private readonly string _blockedStubExePath;
    private readonly ILogger? _logger;

    private volatile HashSet<string> _watchdogExeNames = new(StringComparer.OrdinalIgnoreCase);
    private volatile string[] _watchdogFolderPrefixes = Array.Empty<string>();

    private ManagementEventWatcher? _wmiProcessStartWatcher;
    private CancellationTokenSource? _watchdogCts;
    private Task? _pollingTask;

    public IfeoAndWatchdogProcessBlocker(
        string blockedStubExePath,
        RegistryKey? rootHive = null,
        string ifeoBaseSubKeyPath = DefaultIfeoBaseKeyPath,
        ILogger? logger = null)
    {
        _blockedStubExePath = Path.GetFullPath(blockedStubExePath);
        _rootHive = rootHive ?? Registry.LocalMachine;
        _ifeoBaseSubKeyPath = ifeoBaseSubKeyPath;
        _logger = logger;
    }

    public Task ApplyLaunchBlocksAsync(
        IReadOnlyCollection<string> executableNames,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(executableNames);

        try
        {
            using RegistryKey baseKey = _rootHive.CreateSubKey(_ifeoBaseSubKeyPath, writable: true);
            string debuggerCommand = $"\"{_blockedStubExePath}\"";

            foreach (string rawExe in executableNames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string exeName = Path.GetFileName(rawExe.Trim());
                if (!IsSafeBlockTarget(exeName))
                {
                    continue;
                }

                using RegistryKey appKey = baseKey.CreateSubKey(exeName, writable: true);
                // Only write Debugger if unoccupied or already managed by Enkrateia
                object? existingDebugger = appKey.GetValue("Debugger");
                object? managedFlag = appKey.GetValue(ManagedMarkerValueName);
                if (existingDebugger is not null && managedFlag is not int { } m)
                {
                    continue;
                }

                appKey.SetValue("Debugger", debuggerCommand, RegistryValueKind.String);
                appKey.SetValue(ManagedMarkerValueName, 1, RegistryValueKind.DWord);
            }
        }
        catch (UnauthorizedAccessException)
        {
            _logger?.LogDebug("IFEO Registry write skipped (requires elevation).");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to apply IFEO launch blocks.");
        }

        return Task.CompletedTask;
    }

    public Task ClearAllLaunchBlocksAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using RegistryKey? baseKey = _rootHive.OpenSubKey(_ifeoBaseSubKeyPath, writable: true);
            if (baseKey is null)
            {
                return Task.CompletedTask;
            }

            foreach (string subKeyName in baseKey.GetSubKeyNames())
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool deleteEntireSubKey = false;

                using (RegistryKey? appKey = baseKey.OpenSubKey(subKeyName, writable: true))
                {
                    if (appKey?.GetValue(ManagedMarkerValueName) is int flag && flag == 1)
                    {
                        appKey.DeleteValue("Debugger", throwOnMissingValue: false);
                        appKey.DeleteValue(ManagedMarkerValueName, throwOnMissingValue: false);
                        deleteEntireSubKey = appKey.ValueCount == 0 && appKey.SubKeyCount == 0;
                    }
                }

                if (deleteEntireSubKey)
                {
                    baseKey.DeleteSubKey(subKeyName, throwOnMissingSubKey: false);
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            _logger?.LogDebug("IFEO Registry cleanup skipped (requires elevation).");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Error while cleaning up Enkrateia IFEO keys.");
        }

        return Task.CompletedTask;
    }

    public Task<int> TerminateBlockedProcessesAsync(
        IReadOnlyCollection<string> executableNames,
        bool excludeValorant = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(executableNames);

        var targetProcessNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rawExe in executableNames)
        {
            string exeName = Path.GetFileName(rawExe.Trim());
            if (!IsSafeBlockTarget(exeName))
            {
                continue;
            }
            if (excludeValorant && BlockedAppRule.IsValorantOrRiotRuntimeExecutable(exeName))
            {
                continue;
            }
            targetProcessNames.Add(Path.GetFileNameWithoutExtension(exeName));
        }

        if (targetProcessNames.Count == 0)
        {
            return Task.FromResult(0);
        }

        int killedCount = 0;
        foreach (Process proc in Process.GetProcesses())
        {
            using (proc)
            {
                try
                {
                    if (!targetProcessNames.Contains(proc.ProcessName))
                    {
                        continue;
                    }

                    proc.Kill(entireProcessTree: true);
                    killedCount++;
                    _logger?.LogInformation("Terminated blocked process {ProcessName} (PID {Pid}).", proc.ProcessName, proc.Id);
                }
                catch
                {
                    // Process may have already exited
                }
            }
        }

        return Task.FromResult(killedCount);
    }

    public Task<bool> IsAnyBlockedAppRunningAsync(
        IReadOnlyCollection<string> executableNames,
        bool excludeValorant = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(executableNames);

        var targetNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rawExe in executableNames)
        {
            string exeName = Path.GetFileName(rawExe.Trim());
            if (!IsSafeBlockTarget(exeName))
            {
                continue;
            }
            if (excludeValorant && BlockedAppRule.IsValorantOrRiotRuntimeExecutable(exeName))
            {
                continue;
            }
            targetNames.Add(Path.GetFileNameWithoutExtension(exeName));
        }

        if (targetNames.Count == 0)
        {
            return Task.FromResult(false);
        }

        foreach (Process proc in Process.GetProcesses())
        {
            using (proc)
            {
                try
                {
                    if (targetNames.Contains(proc.ProcessName))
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
        IReadOnlyCollection<string> blockedExecutableNames,
        IReadOnlyCollection<string> blockedFolderPaths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(blockedExecutableNames);
        ArgumentNullException.ThrowIfNull(blockedFolderPaths);

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rawExe in blockedExecutableNames)
        {
            string exeName = Path.GetFileName(rawExe.Trim());
            if (IsSafeBlockTarget(exeName))
            {
                names.Add(Path.GetFileNameWithoutExtension(exeName));
            }
        }

        string[] normalizedFolders = blockedFolderPaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => Path.GetFullPath(p.Trim()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        _watchdogExeNames = names;
        _watchdogFolderPrefixes = normalizedFolders;

        // Keep the watchdog active 24/7 (even in IDLE / DOPAMINE_BREAK) for the Permanent Tor Browser Shield.
        EnsureWatchdogRunning();
        return Task.CompletedTask;
    }

    public static bool IsSafeBlockTarget(string executableName)
    {
        if (string.IsNullOrWhiteSpace(executableName))
        {
            return false;
        }

        string fileName = Path.GetFileName(executableName.Trim());
        return fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
               !ProtectedSystemExecutables.Contains(fileName);
    }

    private void EnsureWatchdogRunning()
    {
        if (_watchdogCts is { IsCancellationRequested: false })
        {
            return;
        }

        _watchdogCts = new CancellationTokenSource();
        CancellationToken token = _watchdogCts.Token;
        _pollingTask = Task.Run(() => RunPollingLoopAsync(token), CancellationToken.None);

        try
        {
            var watcher = new ManagementEventWatcher(new WqlEventQuery("SELECT * FROM Win32_ProcessStartTrace"));
            watcher.EventArrived += OnWmiProcessStarted;
            watcher.Start();
            _wmiProcessStartWatcher = watcher;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Win32_ProcessStartTrace WMI listener unavailable (non-elevated); 1.5s polling loop remains active.");
        }
    }

    private void OnWmiProcessStarted(object sender, EventArrivedEventArgs e)
    {
        try
        {
            string? processName = e.NewEvent.Properties["ProcessName"]?.Value as string;
            uint pid = e.NewEvent.Properties["ProcessID"]?.Value is uint id ? id : 0u;
            if (string.IsNullOrWhiteSpace(processName) || pid == 0)
            {
                return;
            }

            string stem = Path.GetFileNameWithoutExtension(processName);
            bool isSessionTarget = _watchdogExeNames.Contains(stem) && IsSafeBlockTarget(processName);
            bool isDirectTorTarget = TorBrowserDetector.IsTorBrowserProcess(processName);

            if (isSessionTarget || isDirectTorTarget)
            {
                using Process proc = Process.GetProcessById((int)pid);
                proc.Kill(entireProcessTree: true);
                _logger?.LogInformation("WMI Watchdog intercepted and terminated {ProcessName} (PID {Pid}).", processName, pid);
            }
            else if (TorBrowserDetector.RequiresPathInspection(processName))
            {
                using Process proc = Process.GetProcessById((int)pid);
                string? fullPath = TryGetExecutablePathSafe(proc);
                if (TorBrowserDetector.IsTorBrowserProcess(processName, fullPath))
                {
                    proc.Kill(entireProcessTree: true);
                    _logger?.LogInformation("24/7 Tor Shield intercepted Tor Browser process {Path} (PID {Pid}).", fullPath, pid);
                }
            }
        }
        catch
        {
        }
    }

    private async Task RunPollingLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                SweepProcessesOnce();
                await Task.Delay(TimeSpan.FromMilliseconds(1500), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
            }
        }
    }

    private void SweepProcessesOnce()
    {
        HashSet<string> targetNames = _watchdogExeNames;
        string[] folderPrefixes = _watchdogFolderPrefixes;
        string valorantStem = Path.GetFileNameWithoutExtension(EnkrateiaPaths.ValorantExecutableName);

        foreach (Process proc in Process.GetProcesses())
        {
            using (proc)
            {
                try
                {
                    string procName = proc.ProcessName;
                    if (ProtectedSystemExecutables.Contains(procName + ".exe"))
                    {
                        continue;
                    }

                    // 24/7 Tor Browser Shield (active in ALL states including IDLE & DOPAMINE_BREAK; VPNs & normal Firefox untouched)
                    bool shouldKill = targetNames.Contains(procName) ||
                                      TorBrowserDetector.IsTorBrowserProcess(procName);

                    // NEVER call proc.MainModule on VALORANT-Win64-Shipping (anti-cheat rule: never open Valorant with VM/module query access!)
                    bool needsPathCheck = !shouldKill &&
                                          !string.Equals(procName, valorantStem, StringComparison.OrdinalIgnoreCase) &&
                                          (folderPrefixes.Length > 0 || TorBrowserDetector.RequiresPathInspection(procName));

                    if (needsPathCheck)
                    {
                        string? fullPath = TryGetExecutablePathSafe(proc);
                        if (!string.IsNullOrEmpty(fullPath))
                        {
                            if (TorBrowserDetector.IsTorBrowserProcess(procName, fullPath))
                            {
                                shouldKill = true;
                            }
                            else
                            {
                                for (int i = 0; i < folderPrefixes.Length; i++)
                                {
                                    if (fullPath.StartsWith(folderPrefixes[i], StringComparison.OrdinalIgnoreCase))
                                    {
                                        shouldKill = true;
                                        break;
                                    }
                                }
                            }
                        }
                    }

                    if (shouldKill)
                    {
                        proc.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                }
            }
        }
    }

    private static string? TryGetExecutablePathSafe(Process proc)
    {
        try
        {
            return proc.MainModule?.FileName;
        }
        catch
        {
            return null;
        }
    }

    private async Task StopWatchdogInternalAsync()
    {
        if (_wmiProcessStartWatcher is not null)
        {
            try
            {
                _wmiProcessStartWatcher.EventArrived -= OnWmiProcessStarted;
                _wmiProcessStartWatcher.Stop();
                _wmiProcessStartWatcher.Dispose();
            }
            catch
            {
            }
            _wmiProcessStartWatcher = null;
        }

        if (_watchdogCts is not null)
        {
            await _watchdogCts.CancelAsync().ConfigureAwait(false);
            if (_pollingTask is not null)
            {
                try { await _pollingTask.ConfigureAwait(false); } catch { }
            }
            _watchdogCts.Dispose();
            _watchdogCts = null;
            _pollingTask = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopWatchdogInternalAsync().ConfigureAwait(false);
    }
}
