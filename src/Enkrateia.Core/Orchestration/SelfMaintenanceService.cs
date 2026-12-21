using System.Globalization;
using Enkrateia.Core.Abstractions;
using Enkrateia.Core.Configuration;
using Enkrateia.Core.Models;
using Enkrateia.Core.Persistence;
using Microsoft.Extensions.Logging;

namespace Enkrateia.Core.Orchestration;

/// <summary>
/// Safe, IDLE-only Scheduled Self-Cleanup &amp; Maintenance engine.
/// - Default interval: 30 days (Monthly — Recommended), persisted in SQLite app_settings.
/// - Automatically defers if due during an active study session until returning to IDLE.
/// - Cleans: (1) SQLite old blocked_attempt_events (>90d) &amp; old permanent snapshots (keeps latest 5) + WAL truncate + VACUUM,
///           (2) old rotated .log/.tmp/.bak files under ProgramData\Enkrateia (strictly excluding blocklists, config, DB, DNS backup),
///           (3) expired entries in LocalDnsSinkholeServer's in-memory TTL cache,
///           (4) IDLE OS hygiene check (zero orphaned IFEO, zero stale ENKRATEIA SESSION in hosts, zero lingering session rules).
/// </summary>
public sealed class SelfMaintenanceService
{
    public const string IntervalDaysSettingKey = "maintenance_interval_days";
    public const string LastMaintenanceUtcSettingKey = "last_maintenance_utc";
    public const string LastMaintenanceSummarySettingKey = "last_maintenance_summary";

    public const int DefaultIntervalDays = 30;
    public const int BlockedAttemptRetentionDays = 90;
    public const int KeepLatestPermanentSnapshots = 5;

    public static readonly int[] SupportedIntervalDays = [0, 1, 7, 14, 30];

    private static readonly HashSet<string> CleanableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".log",
        ".tmp",
        ".bak"
    };

    private static readonly HashSet<string> ProtectedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "enkrateia.db",
        "enkrateia.db-wal",
        "enkrateia.db-shm",
        "original-dns-backup.json",
        "checkpoint.key.dpapi",
        "allowlist-domains.json",
        "valorant-patterns.json",
        "stevenblack-permanent.txt",
        "README.txt"
    };

    private readonly EnkrateiaPaths _paths;
    private readonly IEnkrateiaRepository _repository;
    private readonly IProcessBlocker _processBlocker;
    private readonly INetworkBlocker _networkBlocker;
    private readonly IMonotonicClock _clock;
    private readonly ILogger? _logger;

    private MaintenanceStatusDto _cachedStatus = new(DefaultIntervalDays, null, null, null);

    public SelfMaintenanceService(
        EnkrateiaPaths paths,
        IEnkrateiaRepository repository,
        IProcessBlocker processBlocker,
        INetworkBlocker networkBlocker,
        IMonotonicClock clock,
        ILogger? logger = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _processBlocker = processBlocker ?? throw new ArgumentNullException(nameof(processBlocker));
        _networkBlocker = networkBlocker ?? throw new ArgumentNullException(nameof(networkBlocker));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger;
    }

    public MaintenanceStatusDto CurrentStatus => _cachedStatus;

    public async Task<MaintenanceStatusDto> LoadOrInitializeSettingsAsync(CancellationToken cancellationToken = default)
    {
        string? rawInterval = await _repository.GetSettingAsync(IntervalDaysSettingKey, cancellationToken).ConfigureAwait(false);
        int intervalDays = DefaultIntervalDays;
        if (rawInterval is not null && int.TryParse(rawInterval, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedInterval) &&
            SupportedIntervalDays.Contains(parsedInterval))
        {
            intervalDays = parsedInterval;
        }
        else
        {
            await _repository.SetSettingAsync(IntervalDaysSettingKey, DefaultIntervalDays.ToString(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
        }

        string? rawLastUtc = await _repository.GetSettingAsync(LastMaintenanceUtcSettingKey, cancellationToken).ConfigureAwait(false);
        DateTimeOffset? lastUtc = null;
        if (!string.IsNullOrWhiteSpace(rawLastUtc) &&
            DateTimeOffset.TryParse(rawLastUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsedLast))
        {
            lastUtc = parsedLast;
        }
        else
        {
            // Initialize baseline timestamp on first v2.0 boot so the first automatic cleanup schedules cleanly after 30 days
            lastUtc = _clock.UtcNow;
            await _repository.SetSettingAsync(LastMaintenanceUtcSettingKey, lastUtc.Value.ToString("O", CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
        }

        string? lastSummary = await _repository.GetSettingAsync(LastMaintenanceSummarySettingKey, cancellationToken).ConfigureAwait(false);

        _cachedStatus = BuildStatus(intervalDays, lastUtc, lastSummary);
        return _cachedStatus;
    }

    public async Task<MaintenanceStatusDto> SetIntervalDaysAsync(
        int intervalDays,
        CancellationToken cancellationToken = default)
    {
        if (!SupportedIntervalDays.Contains(intervalDays))
        {
            throw new ArgumentOutOfRangeException(
                nameof(intervalDays),
                $"Unsupported maintenance interval '{intervalDays}'. Allowed values: 0 (Manual), 1, 7, 14, 30.");
        }

        await _repository.SetSettingAsync(
            IntervalDaysSettingKey,
            intervalDays.ToString(CultureInfo.InvariantCulture),
            cancellationToken).ConfigureAwait(false);

        _cachedStatus = BuildStatus(intervalDays, _cachedStatus.LastMaintenanceUtc, _cachedStatus.LastMaintenanceSummary);
        return _cachedStatus;
    }

    public static bool IsMaintenanceDue(MaintenanceStatusDto status, DateTimeOffset utcNow)
    {
        if (status.IntervalDays <= 0 || !status.NextScheduledMaintenanceUtc.HasValue)
        {
            return false;
        }

        return utcNow >= status.NextScheduledMaintenanceUtc.Value;
    }

    /// <summary>
    /// Runs scheduled self-cleanup ONLY when due AND currentState == IDLE.
    /// Automatically defers during active study sessions, dopamine breaks, or Valorant match grace periods.
    /// </summary>
    public async Task<MaintenanceRunReport?> TryRunScheduledMaintenanceIfDueAsync(
        EnforcementState currentState,
        CancellationToken cancellationToken = default)
    {
        if (currentState != EnforcementState.Idle)
        {
            return null;
        }

        if (!IsMaintenanceDue(_cachedStatus, _clock.UtcNow))
        {
            return null;
        }

        return await RunCleanupNowAsync(currentState, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Executes the 4-step safe self-cleanup routine (strictly requires IDLE state).
    /// </summary>
    public async Task<MaintenanceRunReport> RunCleanupNowAsync(
        EnforcementState currentState,
        CancellationToken cancellationToken = default)
    {
        if (currentState != EnforcementState.Idle)
        {
            throw new InvalidOperationException("Self-cleanup maintenance can only execute while Enkrateia is in IDLE.");
        }

        DateTimeOffset nowUtc = _clock.UtcNow;

        // 1. SQLite Hygiene: prune old blocked_attempt_events (>90d), keep latest 5 permanent snapshots, WAL truncate + VACUUM
        DateOnly blockedCutoff = DateOnly.FromDateTime(nowUtc.LocalDateTime).AddDays(-BlockedAttemptRetentionDays);
        (int prunedBlocked, int prunedSnapshots) = await _repository
            .RunDatabaseMaintenanceAsync(blockedCutoff, KeepLatestPermanentSnapshots, cancellationToken)
            .ConfigureAwait(false);

        // 2. Logs & Temp Cleanup inside C:\ProgramData\Enkrateia (strictly skipping blocklists/, config/, DB, DNS backup)
        int retentionDays = Math.Max(7, _cachedStatus.IntervalDays > 0 ? _cachedStatus.IntervalDays : DefaultIntervalDays);
        int deletedFiles = CleanOldLogsAndTempFiles(nowUtc.AddDays(-retentionDays));

        // 3. DNS Cache Sweep: evict expired entries from LocalDnsSinkholeServer's in-memory TTL cache
        int evictedDnsEntries = _networkBlocker.EvictExpiredDnsCacheEntries();

        // 4. IDLE OS Hygiene Check: confirm zero orphaned IFEO keys, zero stale ENKRATEIA SESSION in hosts, zero session rules
        await _processBlocker.ClearAllLaunchBlocksAsync(cancellationToken).ConfigureAwait(false);
        await _networkBlocker.ClearSessionDomainsAsync(cancellationToken).ConfigureAwait(false);
        await _networkBlocker.SetSessionNetworkHardeningAsync(false, Array.Empty<string>(), cancellationToken).ConfigureAwait(false);

        int totalPrunedRows = prunedBlocked + prunedSnapshots;
        string summary =
            $"Compacted DB (pruned {totalPrunedRows} old rows), removed {deletedFiles} temp/log file(s), swept {evictedDnsEntries} expired DNS cache entries, verified IDLE OS hygiene.";

        await _repository.SetSettingAsync(LastMaintenanceUtcSettingKey, nowUtc.ToString("O", CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
        await _repository.SetSettingAsync(LastMaintenanceSummarySettingKey, summary, cancellationToken).ConfigureAwait(false);

        _cachedStatus = BuildStatus(_cachedStatus.IntervalDays, nowUtc, summary);
        _logger?.LogInformation("Enkrateia Self-Cleanup completed: {Summary}", summary);

        return new MaintenanceRunReport(
            RanUtc: nowUtc,
            PrunedBlockedAttemptRows: prunedBlocked,
            PrunedPermanentSnapshotRows: prunedSnapshots,
            DeletedOldTempOrLogFiles: deletedFiles,
            EvictedExpiredDnsCacheEntries: evictedDnsEntries,
            DatabaseCompacted: true,
            OsHygieneVerified: true,
            Summary: summary);
    }

    private int CleanOldLogsAndTempFiles(DateTimeOffset olderThanUtc)
    {
        if (string.IsNullOrWhiteSpace(_paths.RootDataDirectory) || !Directory.Exists(_paths.RootDataDirectory))
        {
            return 0;
        }

        int deleted = 0;
        string[] candidateDirs =
        [
            _paths.RootDataDirectory,
            Path.Combine(_paths.RootDataDirectory, "logs"),
            Path.Combine(_paths.RootDataDirectory, "temp")
        ];

        foreach (string dir in candidateDirs)
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            try
            {
                foreach (string filePath in Directory.EnumerateFiles(dir, "*.*", SearchOption.TopDirectoryOnly))
                {
                    string fileName = Path.GetFileName(filePath);
                    string ext = Path.GetExtension(filePath);

                    if (ProtectedFileNames.Contains(fileName) || !CleanableExtensions.Contains(ext))
                    {
                        continue;
                    }

                    var info = new FileInfo(filePath);
                    if (info.LastWriteTimeUtc < olderThanUtc.UtcDateTime)
                    {
                        info.Delete();
                        deleted++;
                    }
                }
            }
            catch
            {
            }
        }

        return deleted;
    }

    private static MaintenanceStatusDto BuildStatus(int intervalDays, DateTimeOffset? lastUtc, string? lastSummary)
    {
        DateTimeOffset? nextUtc = intervalDays > 0 && lastUtc.HasValue
            ? lastUtc.Value.AddDays(intervalDays)
            : null;

        return new MaintenanceStatusDto(
            IntervalDays: intervalDays,
            LastMaintenanceUtc: lastUtc,
            NextScheduledMaintenanceUtc: nextUtc,
            LastMaintenanceSummary: lastSummary);
    }
}
