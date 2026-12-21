using Enkrateia.Core.Models;

namespace Enkrateia.Core.Abstractions;

/// <summary>
/// Monotonic uptime clock immune to user/system wall-clock manipulation.
/// </summary>
public interface IMonotonicClock
{
    /// <summary>Milliseconds elapsed since system boot (monotonic, never jumps with wall-clock edits).</summary>
    long ElapsedMilliseconds { get; }

    /// <summary>UTC wall-clock timestamp used strictly for audit logs and display metadata, never countdown progression.</summary>
    DateTimeOffset UtcNow { get; }
}

/// <summary>
/// Protects the persistent disk checkpoint AES-256-GCM key (e.g., via Windows LocalMachine DPAPI under SYSTEM)
/// so active sessions survive hard PC reboots without exposing plaintext keys.
/// </summary>
public interface ICheckpointKeyProtector
{
    byte[] GetOrCreateCheckpointKey();
}

/// <summary>
/// OS-abstracted dual-layer application launch &amp; runtime process blocker.
/// Windows implementation uses IFEO Registry Debugger keys + Process Watchdog + WMI Win32_ProcessStartTrace.
/// </summary>
public interface IProcessBlocker
{
    /// <summary>Applies OS-level launch interception (IFEO on Windows) for the specified executable names.</summary>
    Task ApplyLaunchBlocksAsync(IReadOnlyCollection<string> executableNames, CancellationToken cancellationToken = default);

    /// <summary>Cleanly removes all Enkrateia-managed OS launch blocks (guaranteed clean recovery on 00:00:00).</summary>
    Task ClearAllLaunchBlocksAsync(CancellationToken cancellationToken = default);

    /// <summary>Force-terminates matching running processes (including entire child process trees).</summary>
    Task<int> TerminateBlockedProcessesAsync(
        IReadOnlyCollection<string> executableNames,
        bool excludeValorant = false,
        CancellationToken cancellationToken = default);

    /// <summary>Returns true if any blocked executable (excluding Valorant when specified) is currently running.</summary>
    Task<bool> IsAnyBlockedAppRunningAsync(
        IReadOnlyCollection<string> executableNames,
        bool excludeValorant = true,
        CancellationToken cancellationToken = default);

    /// <summary>Updates the active watchdog target list monitored via polling + OS process start events.</summary>
    Task UpdateActiveWatchdogTargetsAsync(
        IReadOnlyCollection<string> blockedExecutableNames,
        IReadOnlyCollection<string> blockedFolderPaths,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// OS-abstracted dual-layer network and domain blocker.
/// Windows implementation manages delimited hosts sections (9 domains per 0.0.0.0 line), SHA-256 integrity checks,
/// DNS cache flushes, outbound game firewall rules, and browser DoH policies.
/// </summary>
public interface INetworkBlocker
{
    /// <summary>Indicates whether the optional 127.0.0.1:53 local DNS sinkhole is actively serving queries.</summary>
    bool IsLocalDnsSinkholeActive => false;

    /// <summary>Writes or updates the 24/7 # &gt;&gt;&gt; ENKRATEIA PERMANENT &lt;&lt;&lt; hosts section and flushes DNS.</summary>
    Task ApplyPermanentDomainsAsync(IReadOnlyCollection<string> normalizedDomains, CancellationToken cancellationToken = default);

    /// <summary>Writes or updates the active # &gt;&gt;&gt; ENKRATEIA SESSION &lt;&lt;&lt; hosts section and flushes DNS.</summary>
    Task ApplySessionDomainsAsync(IReadOnlyCollection<string> normalizedDomains, CancellationToken cancellationToken = default);

    /// <summary>Removes ONLY the # &gt;&gt;&gt; ENKRATEIA SESSION &lt;&lt;&lt; section while keeping PERMANENT intact, and flushes DNS.</summary>
    Task ClearSessionDomainsAsync(CancellationToken cancellationToken = default);

    /// <summary>Verifies SHA-256 integrity of managed hosts sections and immediately restores them if tampered with.</summary>
    Task<bool> VerifyAndRestoreIntegrityAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// State-aware integrity check: when sessionBlocksShouldBeActive is false (IDLE / DOPAMINE_BREAK),
    /// guarantees # &gt;&gt;&gt; ENKRATEIA SESSION &lt;&lt;&lt; is never restored and strips any stale session section
    /// while keeping # &gt;&gt;&gt; ENKRATEIA PERMANENT &lt;&lt;&lt; intact.
    /// </summary>
    Task<bool> VerifyAndRestoreIntegrityAsync(bool sessionBlocksShouldBeActive, CancellationToken cancellationToken = default) =>
        VerifyAndRestoreIntegrityAsync(cancellationToken);

    /// <summary>Enables or disables browser DoH lockdown policies (Chrome/Edge/Brave) and outbound game firewall rules.</summary>
    Task SetSessionNetworkHardeningAsync(
        bool enabled,
        IReadOnlyCollection<string> blockedExecutablePaths,
        CancellationToken cancellationToken = default);

    /// <summary>Flushes the OS DNS resolver cache.</summary>
    Task FlushDnsCacheAsync(CancellationToken cancellationToken = default);

    /// <summary>Sweeps expired entries from the in-memory DNS TTL cache without disturbing valid cached records.</summary>
    int EvictExpiredDnsCacheEntries() => 0;

    /// <summary>Runs network self-heal: verifies/restarts DNS sinkhole, probes upstream DNS, clears poisoned cache, and repairs adapter DNS.</summary>
    Task<(bool SinkholeHealthy, string UpstreamProbeSummary, int RepairedAdapters)> RunNetworkSelfHealAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult((true, "OK", 0));
}

/// <summary>
/// 100% passive, Vanguard-safe Riot Valorant match detector.
/// NEVER opens game process memory (no PROCESS_VM_READ / ReadProcessMemory), NEVER injects DLLs or hooks graphics.
/// Relies strictly on shared-read ShooterGame.log tailing and passive GetExtendedUdpTable socket heuristics.
/// </summary>
public interface IValorantStateDetector
{
    /// <summary>Evaluates the current Valorant runtime activity state passively.</summary>
    Task<ValorantActivityState> GetCurrentStateAsync(CancellationToken cancellationToken = default);

    /// <summary>Raised passively when ShooterGame.log or UDP socket heuristics detect a state transition.</summary>
    event EventHandler<ValorantActivityState>? StateChanged;
}

/// <summary>
/// Platform auto-discovery scanner for installed games and game launchers (Steam, Epic, Riot, common launchers).
/// </summary>
public interface IGameScanner
{
    Task<IReadOnlyList<DetectedGame>> ScanInstalledGamesAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Platform scanner for general installed desktop applications (Windows Uninstall Registry + Start Menu shortcuts).
/// </summary>
public interface IInstalledAppScanner
{
    Task<IReadOnlyList<InstalledAppCandidate>> ScanInstalledDesktopAppsAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// OS-level service hardening, DACL lockdown, and NTFS ACL enforcement for C:\ProgramData\Enkrateia\.
/// </summary>
public interface ITamperGuard
{
    Task EnforceDataDirectoryAclsAsync(string rootDataDirectory, CancellationToken cancellationToken = default);
    Task HardenServiceProtectionAsync(string serviceName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Dynamically strips Stop/Pause/Delete rights from BUILTIN\Administrators during STUDY_LOCKED
    /// and automatically restores normal Admin Stop rights when returning to IDLE.
    /// </summary>
    Task SetSessionServiceStopLockAsync(string serviceName, bool locked, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}

/// <summary>
/// Delivers non-intrusive desktop notifications, exclusive-fullscreen fallback toasts/audio chimes, and HUD updates.
/// </summary>
public interface IUserNotificationSink
{
    Task NotifyBreakStartedAsync(TimeSpan breakDuration, CancellationToken cancellationToken = default);
    Task NotifyBreakWarningMilestoneAsync(TimeSpan remaining, bool playAudioChime, CancellationToken cancellationToken = default);
    Task NotifyHardCutLockedAsync(CancellationToken cancellationToken = default);
    Task NotifyValorantGraceStartedAsync(TimeSpan maxGraceDuration, CancellationToken cancellationToken = default);
    Task NotifySessionCompletedAsync(CancellationToken cancellationToken = default);
}
