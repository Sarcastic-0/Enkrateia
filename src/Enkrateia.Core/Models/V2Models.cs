namespace Enkrateia.Core.Models;

public enum KnownAppReviewStatus
{
    PendingReview = 0,
    AutoAddedGame = 1,
    Classified = 2,
    Ignored = 3
}

/// <summary>
/// A desktop application or game discovered on the OS during background installation scans.
/// </summary>
public sealed record InstalledAppCandidate(
    string DisplayName,
    string ExecutableName,
    string? ExecutablePath,
    string Source,
    bool IsGame,
    bool IsValorant);

/// <summary>
/// Persisted record in SQLite known_installed_apps used for delta detection of newly installed software.
/// </summary>
public sealed record KnownInstalledApp(
    long Id,
    string DisplayName,
    string ExecutableName,
    string? ExecutablePath,
    string Source,
    bool IsGame,
    KnownAppReviewStatus ReviewStatus,
    DateTimeOffset FirstSeenUtc);

/// <summary>
/// Incremental active foreground screen-time delta flushed from Enkrateia.UI to Enkrateia.Service.
/// </summary>
public sealed record AppUsageDelta(
    string ExecutableName,
    string DisplayName,
    int ActiveSeconds);

/// <summary>
/// Recorded distraction-block attempt (e.g., BrowserUrlGuard tab close or process kill) for analytics KPIs.
/// </summary>
public sealed record BlockedAttemptDelta(
    string TargetName,
    string BlockKind);

public sealed record DailyUsageCategorySummary(
    string LocalDate,
    int StudySeconds,
    int GameSeconds,
    int SocialSeconds,
    int OtherSeconds,
    int WorkSeconds = 0)
{
    public int TotalSeconds => StudySeconds + WorkSeconds + GameSeconds + SocialSeconds + OtherSeconds;
}

public sealed record TopUsedAppSummary(
    string ExecutableName,
    string DisplayName,
    string CategoryLabel,
    int TotalSeconds,
    double PercentageOfActive);

public sealed record UsageAnalyticsSummary(
    int PeriodDays,
    int TotalActiveSeconds,
    int StudySeconds,
    int GameSeconds,
    int SocialSeconds,
    int OtherSeconds,
    int CompletedStudySessions,
    int BlockedDistractionAttempts,
    IReadOnlyList<DailyUsageCategorySummary> DailyTrend,
    IReadOnlyList<TopUsedAppSummary> TopApps,
    int WorkSeconds = 0);

public sealed record NewInstallScanResult(
    IReadOnlyList<KnownInstalledApp> NewlyAutoBlockedGames,
    IReadOnlyList<KnownInstalledApp> NewlyQueuedNonGameApps,
    int TotalKnownApps);

public sealed record MaintenanceStatusDto(
    int IntervalDays,
    DateTimeOffset? LastMaintenanceUtc,
    DateTimeOffset? NextScheduledMaintenanceUtc,
    string? LastMaintenanceSummary);

public sealed record MaintenanceRunReport(
    DateTimeOffset RanUtc,
    int PrunedBlockedAttemptRows,
    int PrunedPermanentSnapshotRows,
    int DeletedOldTempOrLogFiles,
    int EvictedExpiredDnsCacheEntries,
    bool DatabaseCompacted,
    bool OsHygieneVerified,
    string Summary);

public sealed record DiagnosticCheckItem(
    string Name,
    bool Passed,
    bool Repaired,
    string Detail);

public sealed record SelfHealDiagnosticsReport(
    DateTimeOffset RanUtc,
    bool OverallHealthy,
    string Summary,
    IReadOnlyList<DiagnosticCheckItem> Checks);

public sealed record UpdateCheckResult(
    bool UpdateAvailable,
    string CurrentVersion,
    string? LatestVersion,
    string? ReleaseNotesUrl,
    string? DownloadAssetUrl,
    string Message);

public sealed record DomainLookupResult(
    bool IsValidInput,
    string NormalizedDomain,
    bool IsBlocked,
    bool IsAllowlisted,
    string? MatchedRule,
    string Source,
    string Message);

public sealed record WakeUpGateSettings(
    int InactivityThresholdMinutes = 60,
    bool TriggerOnStartup = true,
    bool TriggerOnSleepResume = true,
    bool TriggerOnInactivity = true,
    bool PauseIdleDuringMediaPlayback = true);

public sealed record DailySkipQuotaStatus(
    bool CanSkipToday,
    int SkipsUsedToday,
    int MaxSkipsPerDay,
    int MaxSkipMinutes,
    bool RequiresCompletedFocusSession,
    string? BlockedReason);
