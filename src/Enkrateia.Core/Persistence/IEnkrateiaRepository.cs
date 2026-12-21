using Enkrateia.Core.DomainParsing;
using Enkrateia.Core.Models;
using Enkrateia.Core.Scheduling;

namespace Enkrateia.Core.Persistence;

/// <summary>
/// Persistence abstraction for categorized rules, settings, permanent blocklist audit snapshots,
/// and AES-256-GCM encrypted active session checkpoints.
/// </summary>
public interface IEnkrateiaRepository
{
    Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default);
    Task SetSettingAsync(string key, string value, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BlockedAppRule>> GetAppRulesAsync(AppCategoryTier? tier = null, CancellationToken cancellationToken = default);
    Task<BlockedAppRule> UpsertAppRuleAsync(
        AppCategoryTier tier,
        string displayName,
        string executableName,
        string? executablePath,
        string source,
        bool isEnabled = true,
        CancellationToken cancellationToken = default);
    Task DeleteAppRuleAsync(long id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DomainRule>> GetDomainRulesAsync(AppCategoryTier? tier = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DomainRule>> UpsertDomainRuleWithExpansionAsync(
        AppCategoryTier tier,
        string rawDomainOrUrl,
        string? categoryLabel = null,
        bool isEnabled = true,
        CancellationToken cancellationToken = default);
    Task DeleteDomainRuleAsync(long id, CancellationToken cancellationToken = default);

    Task RecordPermanentListSnapshotAsync(DomainParseResult parseResult, CancellationToken cancellationToken = default);

    Task SaveEncryptedCheckpointAsync(EncryptedSessionCheckpoint checkpoint, CancellationToken cancellationToken = default);
    Task<EncryptedSessionCheckpoint?> LoadEncryptedCheckpointAsync(CancellationToken cancellationToken = default);
    Task ClearEncryptedCheckpointAsync(CancellationToken cancellationToken = default);

    Task RecordSessionStartedAsync(Guid sessionId, TimeSpan plannedDuration, DateTimeOffset startedUtc, CancellationToken cancellationToken = default);
    Task RecordSessionCompletedAsync(Guid sessionId, DateTimeOffset endedUtc, bool completedCleanly, CancellationToken cancellationToken = default);

    // v2.0: Newly installed app/game delta tracking
    Task<IReadOnlyList<KnownInstalledApp>> GetAllKnownInstalledAppsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<KnownInstalledApp>> GetPendingReviewAppsAsync(CancellationToken cancellationToken = default);
    Task<KnownInstalledApp> UpsertKnownInstalledAppAsync(
        string displayName,
        string executableName,
        string? executablePath,
        string source,
        bool isGame,
        KnownAppReviewStatus reviewStatus,
        CancellationToken cancellationToken = default);
    Task UpdateKnownAppReviewStatusAsync(long knownAppId, KnownAppReviewStatus newStatus, CancellationToken cancellationToken = default);

    // v2.0: Passive screen-time & distraction analytics
    Task AddDailyAppUsageBatchAsync(
        string localDate,
        IReadOnlyList<(string ExecutableName, string DisplayName, string CategoryLabel, int ActiveSeconds)> entries,
        CancellationToken cancellationToken = default);
    Task RecordBlockedAttemptsAsync(
        string localDate,
        IReadOnlyList<BlockedAttemptDelta> attempts,
        DateTimeOffset occurredUtc,
        CancellationToken cancellationToken = default);
    Task<UsageAnalyticsSummary> GetUsageAnalyticsAsync(
        int periodDays,
        DateOnly referenceLocalDate,
        CancellationToken cancellationToken = default);

    // v2.0: Safe SQLite self-cleanup & compaction (prunes >90d blocked_attempt_events, keeps latest 5 snapshots, WAL truncate + VACUUM)
    Task<(int PrunedBlockedAttempts, int PrunedSnapshots)> RunDatabaseMaintenanceAsync(
        DateOnly blockedAttemptCutoffLocalDate,
        int keepLatestSnapshots = 5,
        CancellationToken cancellationToken = default);

    Task<(bool Healthy, string Detail)> CheckDatabaseHealthAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult((true, "OK"));
}
