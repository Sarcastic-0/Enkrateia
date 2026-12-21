using System.Globalization;
using Enkrateia.Core.DomainParsing;
using Enkrateia.Core.Models;
using Enkrateia.Core.Scheduling;
using Microsoft.Data.Sqlite;

namespace Enkrateia.Core.Persistence;

/// <summary>
/// SQLite implementation of IEnkrateiaRepository backed by C:\ProgramData\Enkrateia\enkrateia.db.
/// </summary>
public sealed class SqliteEnkrateiaRepository : IEnkrateiaRepository
{
    private readonly SqliteConnectionFactory _connectionFactory;

    public SqliteEnkrateiaRepository(SqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    public async Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT value FROM app_settings WHERE key = $key LIMIT 1;";
        cmd.Parameters.AddWithValue("$key", key);

        object? scalar = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return scalar as string;
    }

    public async Task SetSettingAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);

        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO app_settings (key, value, updated_utc)
            VALUES ($key, $value, $updatedUtc)
            ON CONFLICT(key) DO UPDATE SET
                value = excluded.value,
                updated_utc = excluded.updated_utc;
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$value", value);
        cmd.Parameters.AddWithValue("$updatedUtc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<BlockedAppRule>> GetAppRulesAsync(
        AppCategoryTier? tier = null,
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();

        if (tier.HasValue)
        {
            cmd.CommandText = """
                SELECT id, tier, display_name, exe_name, exe_path, source, is_valorant, is_enabled, created_utc
                FROM app_rules
                WHERE tier = $tier
                ORDER BY display_name COLLATE NOCASE ASC;
                """;
            cmd.Parameters.AddWithValue("$tier", (int)tier.Value);
        }
        else
        {
            cmd.CommandText = """
                SELECT id, tier, display_name, exe_name, exe_path, source, is_valorant, is_enabled, created_utc
                FROM app_rules
                ORDER BY tier ASC, display_name COLLATE NOCASE ASC;
                """;
        }

        var results = new List<BlockedAppRule>();
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadAppRule(reader));
        }

        return results;
    }

    public async Task<BlockedAppRule> UpsertAppRuleAsync(
        AppCategoryTier tier,
        string displayName,
        string executableName,
        string? executablePath,
        string source,
        bool isEnabled = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(executableName);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);

        string normalizedExeName = Path.GetFileName(executableName.Trim());
        if (string.IsNullOrWhiteSpace(normalizedExeName))
        {
            throw new ArgumentException("Invalid executable name.", nameof(executableName));
        }

        bool isValorant = BlockedAppRule.IsValorantExecutable(normalizedExeName);
        string nowIso = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO app_rules (tier, display_name, exe_name, exe_path, source, is_valorant, is_enabled, created_utc)
            VALUES ($tier, $displayName, $exeName, $exePath, $source, $isValorant, $isEnabled, $createdUtc)
            ON CONFLICT(tier, exe_name) DO UPDATE SET
                display_name = excluded.display_name,
                exe_path = COALESCE(excluded.exe_path, app_rules.exe_path),
                source = excluded.source,
                is_valorant = excluded.is_valorant,
                is_enabled = excluded.is_enabled
            RETURNING id, tier, display_name, exe_name, exe_path, source, is_valorant, is_enabled, created_utc;
            """;
        cmd.Parameters.AddWithValue("$tier", (int)tier);
        cmd.Parameters.AddWithValue("$displayName", displayName.Trim());
        cmd.Parameters.AddWithValue("$exeName", normalizedExeName);
        cmd.Parameters.AddWithValue("$exePath", string.IsNullOrWhiteSpace(executablePath) ? DBNull.Value : executablePath.Trim());
        cmd.Parameters.AddWithValue("$source", source.Trim());
        cmd.Parameters.AddWithValue("$isValorant", isValorant ? 1 : 0);
        cmd.Parameters.AddWithValue("$isEnabled", isEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$createdUtc", nowIso);

        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Failed to upsert app rule.");
        }

        return ReadAppRule(reader);
    }

    public async Task DeleteAppRuleAsync(long id, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM app_rules WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DomainRule>> GetDomainRulesAsync(
        AppCategoryTier? tier = null,
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();

        if (tier.HasValue)
        {
            cmd.CommandText = """
                SELECT id, tier, domain, category_label, is_enabled, created_utc
                FROM domain_rules
                WHERE tier = $tier
                ORDER BY domain COLLATE NOCASE ASC;
                """;
            cmd.Parameters.AddWithValue("$tier", (int)tier.Value);
        }
        else
        {
            cmd.CommandText = """
                SELECT id, tier, domain, category_label, is_enabled, created_utc
                FROM domain_rules
                ORDER BY tier ASC, domain COLLATE NOCASE ASC;
                """;
        }

        var results = new List<DomainRule>();
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadDomainRule(reader));
        }

        return results;
    }

    public async Task<IReadOnlyList<DomainRule>> UpsertDomainRuleWithExpansionAsync(
        AppCategoryTier tier,
        string rawDomainOrUrl,
        string? categoryLabel = null,
        bool isEnabled = true,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> expanded = PermanentDomainListParser.NormalizeAndExpandSingle(rawDomainOrUrl);
        if (expanded.Count == 0)
        {
            throw new ArgumentException($"'{rawDomainOrUrl}' is not a valid domain.", nameof(rawDomainOrUrl));
        }

        string nowIso = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var saved = new List<DomainRule>(expanded.Count);

        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        foreach (string domain in expanded)
        {
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO domain_rules (tier, domain, category_label, is_enabled, created_utc)
                VALUES ($tier, $domain, $categoryLabel, $isEnabled, $createdUtc)
                ON CONFLICT(domain) DO UPDATE SET
                    tier = excluded.tier,
                    category_label = COALESCE(excluded.category_label, domain_rules.category_label),
                    is_enabled = excluded.is_enabled
                RETURNING id, tier, domain, category_label, is_enabled, created_utc;
                """;
            cmd.Parameters.AddWithValue("$tier", (int)tier);
            cmd.Parameters.AddWithValue("$domain", domain);
            cmd.Parameters.AddWithValue("$categoryLabel", string.IsNullOrWhiteSpace(categoryLabel) ? DBNull.Value : categoryLabel.Trim());
            cmd.Parameters.AddWithValue("$isEnabled", isEnabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$createdUtc", nowIso);

            await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                saved.Add(ReadDomainRule(reader));
            }
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return saved;
    }

    public async Task DeleteDomainRuleAsync(long id, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM domain_rules WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RecordPermanentListSnapshotAsync(
        DomainParseResult parseResult,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parseResult);

        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO permanent_list_snapshots (
                loaded_utc, file_count, unique_domain_count, content_sha256, exceeds_hosts_threshold
            ) VALUES (
                $loadedUtc, $fileCount, $uniqueCount, $sha256, $exceeds
            );
            """;
        cmd.Parameters.AddWithValue("$loadedUtc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$fileCount", parseResult.ScannedFileCount);
        cmd.Parameters.AddWithValue("$uniqueCount", parseResult.Domains.Count);
        cmd.Parameters.AddWithValue("$sha256", parseResult.ContentSha256Hex);
        cmd.Parameters.AddWithValue("$exceeds", parseResult.ExceedsRecommendedHostsThreshold ? 1 : 0);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveEncryptedCheckpointAsync(
        EncryptedSessionCheckpoint checkpoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);

        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO active_session_checkpoint (singleton_id, session_id, nonce, ciphertext, auth_tag, updated_utc)
            VALUES (1, $sessionId, $nonce, $ciphertext, $authTag, $updatedUtc)
            ON CONFLICT(singleton_id) DO UPDATE SET
                session_id = excluded.session_id,
                nonce = excluded.nonce,
                ciphertext = excluded.ciphertext,
                auth_tag = excluded.auth_tag,
                updated_utc = excluded.updated_utc;
            """;
        cmd.Parameters.AddWithValue("$sessionId", checkpoint.SessionId.ToString("D"));
        cmd.Parameters.AddWithValue("$nonce", checkpoint.Nonce);
        cmd.Parameters.AddWithValue("$ciphertext", checkpoint.Ciphertext);
        cmd.Parameters.AddWithValue("$authTag", checkpoint.AuthTag);
        cmd.Parameters.AddWithValue("$updatedUtc", checkpoint.UpdatedUtc.ToString("O", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<EncryptedSessionCheckpoint?> LoadEncryptedCheckpointAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT session_id, nonce, ciphertext, auth_tag, updated_utc
            FROM active_session_checkpoint
            WHERE singleton_id = 1
            LIMIT 1;
            """;

        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        Guid sessionId = Guid.Parse(reader.GetString(0));
        byte[] nonce = (byte[])reader.GetValue(1);
        byte[] ciphertext = (byte[])reader.GetValue(2);
        byte[] authTag = (byte[])reader.GetValue(3);
        DateTimeOffset updatedUtc = DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture);

        return new EncryptedSessionCheckpoint(sessionId, nonce, ciphertext, authTag, updatedUtc);
    }

    public async Task ClearEncryptedCheckpointAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM active_session_checkpoint WHERE singleton_id = 1;";
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RecordSessionStartedAsync(
        Guid sessionId,
        TimeSpan plannedDuration,
        DateTimeOffset startedUtc,
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO session_history (session_id, started_utc, ended_utc, planned_duration_sec, completed_cleanly)
            VALUES ($sessionId, $startedUtc, NULL, $plannedSec, 0)
            ON CONFLICT(session_id) DO NOTHING;
            """;
        cmd.Parameters.AddWithValue("$sessionId", sessionId.ToString("D"));
        cmd.Parameters.AddWithValue("$startedUtc", startedUtc.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$plannedSec", (long)plannedDuration.TotalSeconds);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RecordSessionCompletedAsync(
        Guid sessionId,
        DateTimeOffset endedUtc,
        bool completedCleanly,
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE session_history
            SET ended_utc = $endedUtc,
                completed_cleanly = $completedCleanly
            WHERE session_id = $sessionId;
            """;
        cmd.Parameters.AddWithValue("$sessionId", sessionId.ToString("D"));
        cmd.Parameters.AddWithValue("$endedUtc", endedUtc.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$completedCleanly", completedCleanly ? 1 : 0);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<KnownInstalledApp>> GetAllKnownInstalledAppsAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, display_name, exe_name, exe_path, source, is_game, review_status, first_seen_utc
            FROM known_installed_apps
            ORDER BY first_seen_utc DESC, display_name COLLATE NOCASE ASC;
            """;

        var list = new List<KnownInstalledApp>();
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadKnownInstalledApp(reader));
        }
        return list;
    }

    public async Task<IReadOnlyList<KnownInstalledApp>> GetPendingReviewAppsAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, display_name, exe_name, exe_path, source, is_game, review_status, first_seen_utc
            FROM known_installed_apps
            WHERE review_status = 0
            ORDER BY first_seen_utc DESC, display_name COLLATE NOCASE ASC;
            """;

        var list = new List<KnownInstalledApp>();
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadKnownInstalledApp(reader));
        }
        return list;
    }

    public async Task<KnownInstalledApp> UpsertKnownInstalledAppAsync(
        string displayName,
        string executableName,
        string? executablePath,
        string source,
        bool isGame,
        KnownAppReviewStatus reviewStatus,
        CancellationToken cancellationToken = default)
    {
        string normalizedExe = Path.GetFileName(executableName.Trim());
        string nowIso = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO known_installed_apps (display_name, exe_name, exe_path, source, is_game, review_status, first_seen_utc)
            VALUES ($displayName, $exeName, $exePath, $source, $isGame, $reviewStatus, $firstSeenUtc)
            ON CONFLICT(exe_name) DO UPDATE SET
                display_name = excluded.display_name,
                exe_path = COALESCE(excluded.exe_path, known_installed_apps.exe_path),
                is_game = CASE WHEN excluded.is_game = 1 THEN 1 ELSE known_installed_apps.is_game END
            RETURNING id, display_name, exe_name, exe_path, source, is_game, review_status, first_seen_utc;
            """;
        cmd.Parameters.AddWithValue("$displayName", displayName.Trim());
        cmd.Parameters.AddWithValue("$exeName", normalizedExe);
        cmd.Parameters.AddWithValue("$exePath", string.IsNullOrWhiteSpace(executablePath) ? DBNull.Value : executablePath.Trim());
        cmd.Parameters.AddWithValue("$source", source.Trim());
        cmd.Parameters.AddWithValue("$isGame", isGame ? 1 : 0);
        cmd.Parameters.AddWithValue("$reviewStatus", (int)reviewStatus);
        cmd.Parameters.AddWithValue("$firstSeenUtc", nowIso);

        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Failed to upsert known installed app.");
        }
        return ReadKnownInstalledApp(reader);
    }

    public async Task UpdateKnownAppReviewStatusAsync(
        long knownAppId,
        KnownAppReviewStatus newStatus,
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE known_installed_apps SET review_status = $status WHERE id = $id;";
        cmd.Parameters.AddWithValue("$status", (int)newStatus);
        cmd.Parameters.AddWithValue("$id", knownAppId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task AddDailyAppUsageBatchAsync(
        string localDate,
        IReadOnlyList<(string ExecutableName, string DisplayName, string CategoryLabel, int ActiveSeconds)> entries,
        CancellationToken cancellationToken = default)
    {
        if (entries.Count == 0 || string.IsNullOrWhiteSpace(localDate))
        {
            return;
        }

        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        foreach ((string exe, string display, string category, int seconds) in entries)
        {
            if (seconds <= 0 || string.IsNullOrWhiteSpace(exe))
            {
                continue;
            }

            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO daily_app_usage (local_date, exe_name, display_name, category_label, active_seconds)
                VALUES ($date, $exe, $display, $category, $seconds)
                ON CONFLICT(local_date, exe_name) DO UPDATE SET
                    display_name = excluded.display_name,
                    category_label = excluded.category_label,
                    active_seconds = daily_app_usage.active_seconds + excluded.active_seconds;
                """;
            cmd.Parameters.AddWithValue("$date", localDate);
            cmd.Parameters.AddWithValue("$exe", Path.GetFileName(exe.Trim()));
            cmd.Parameters.AddWithValue("$display", string.IsNullOrWhiteSpace(display) ? exe : display.Trim());
            cmd.Parameters.AddWithValue("$category", category);
            cmd.Parameters.AddWithValue("$seconds", seconds);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RecordBlockedAttemptsAsync(
        string localDate,
        IReadOnlyList<BlockedAttemptDelta> attempts,
        DateTimeOffset occurredUtc,
        CancellationToken cancellationToken = default)
    {
        if (attempts.Count == 0 || string.IsNullOrWhiteSpace(localDate))
        {
            return;
        }

        string utcIso = occurredUtc.ToString("O", CultureInfo.InvariantCulture);
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        foreach (BlockedAttemptDelta attempt in attempts)
        {
            if (string.IsNullOrWhiteSpace(attempt.TargetName))
            {
                continue;
            }

            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO blocked_attempt_events (local_date, target_name, block_kind, occurred_utc)
                VALUES ($date, $target, $kind, $utc);
                """;
            cmd.Parameters.AddWithValue("$date", localDate);
            cmd.Parameters.AddWithValue("$target", attempt.TargetName.Trim());
            cmd.Parameters.AddWithValue("$kind", string.IsNullOrWhiteSpace(attempt.BlockKind) ? "Blocked" : attempt.BlockKind.Trim());
            cmd.Parameters.AddWithValue("$utc", utcIso);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<UsageAnalyticsSummary> GetUsageAnalyticsAsync(
        int periodDays,
        DateOnly referenceLocalDate,
        CancellationToken cancellationToken = default)
    {
        int clampedDays = Math.Clamp(periodDays, 1, 90);
        DateOnly startDate = referenceLocalDate.AddDays(-(clampedDays - 1));
        string startIso = startDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string endIso = referenceLocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        // 1. Daily breakdown & per-app aggregation
        var dailyBuckets = new Dictionary<string, (int Study, int Work, int Game, int Social, int Other)>(StringComparer.Ordinal);
        for (int i = 0; i < clampedDays; i++)
        {
            string dayKey = startDate.AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            dailyBuckets[dayKey] = (0, 0, 0, 0, 0);
        }

        var appTotals = new Dictionary<string, (string Display, string Category, int Seconds)>(StringComparer.OrdinalIgnoreCase);

        await using (SqliteCommand cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                SELECT local_date, exe_name, display_name, category_label, active_seconds
                FROM daily_app_usage
                WHERE local_date >= $startDate AND local_date <= $endDate;
                """;
            cmd.Parameters.AddWithValue("$startDate", startIso);
            cmd.Parameters.AddWithValue("$endDate", endIso);

            await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string day = reader.GetString(0);
                string exe = reader.GetString(1);
                string display = reader.GetString(2);
                string category = reader.GetString(3);
                int secs = reader.GetInt32(4);

                if (dailyBuckets.TryGetValue(day, out var bucket))
                {
                    dailyBuckets[day] = category switch
                    {
                        "Study" => (bucket.Study + secs, bucket.Work, bucket.Game, bucket.Social, bucket.Other),
                        "Work" => (bucket.Study, bucket.Work + secs, bucket.Game, bucket.Social, bucket.Other),
                        "Games" => (bucket.Study, bucket.Work, bucket.Game + secs, bucket.Social, bucket.Other),
                        "Social" => (bucket.Study, bucket.Work, bucket.Game, bucket.Social + secs, bucket.Other),
                        _ => (bucket.Study, bucket.Work, bucket.Game, bucket.Social, bucket.Other + secs)
                    };
                }

                if (appTotals.TryGetValue(exe, out var prev))
                {
                    appTotals[exe] = (display, category, prev.Seconds + secs);
                }
                else
                {
                    appTotals[exe] = (display, category, secs);
                }
            }
        }

        // 2. Completed study sessions in period
        int completedSessions = 0;
        await using (SqliteCommand sessCmd = connection.CreateCommand())
        {
            sessCmd.CommandText = """
                SELECT COUNT(*)
                FROM session_history
                WHERE completed_cleanly = 1 AND substr(started_utc, 1, 10) >= $startDate;
                """;
            sessCmd.Parameters.AddWithValue("$startDate", startIso);
            object? countObj = await sessCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            completedSessions = countObj is long l ? (int)l : 0;
        }

        // 3. Blocked distraction attempts in period
        int blockedAttempts = 0;
        await using (SqliteCommand blockCmd = connection.CreateCommand())
        {
            blockCmd.CommandText = """
                SELECT COUNT(*)
                FROM blocked_attempt_events
                WHERE local_date >= $startDate AND local_date <= $endDate;
                """;
            blockCmd.Parameters.AddWithValue("$startDate", startIso);
            blockCmd.Parameters.AddWithValue("$endDate", endIso);
            object? countObj = await blockCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            blockedAttempts = countObj is long l ? (int)l : 0;
        }

        DailyUsageCategorySummary[] dailyTrend = dailyBuckets
            .OrderBy(kvp => kvp.Key, StringComparer.Ordinal)
            .Select(kvp => new DailyUsageCategorySummary(kvp.Key, kvp.Value.Study, kvp.Value.Game, kvp.Value.Social, kvp.Value.Other, kvp.Value.Work))
            .ToArray();

        int studyTotal = dailyTrend.Sum(d => d.StudySeconds);
        int workTotal = dailyTrend.Sum(d => d.WorkSeconds);
        int gameTotal = dailyTrend.Sum(d => d.GameSeconds);
        int socialTotal = dailyTrend.Sum(d => d.SocialSeconds);
        int otherTotal = dailyTrend.Sum(d => d.OtherSeconds);
        int grandTotal = studyTotal + workTotal + gameTotal + socialTotal + otherTotal;

        TopUsedAppSummary[] topApps = appTotals
            .OrderByDescending(kvp => kvp.Value.Seconds)
            .Take(25)
            .Select(kvp => new TopUsedAppSummary(
                ExecutableName: kvp.Key,
                DisplayName: kvp.Value.Display,
                CategoryLabel: kvp.Value.Category,
                TotalSeconds: kvp.Value.Seconds,
                PercentageOfActive: grandTotal > 0 ? Math.Round((kvp.Value.Seconds * 100.0) / grandTotal, 1) : 0.0))
            .ToArray();

        return new UsageAnalyticsSummary(
            PeriodDays: clampedDays,
            TotalActiveSeconds: grandTotal,
            StudySeconds: studyTotal,
            GameSeconds: gameTotal,
            SocialSeconds: socialTotal,
            OtherSeconds: otherTotal,
            CompletedStudySessions: completedSessions,
            BlockedDistractionAttempts: blockedAttempts,
            DailyTrend: dailyTrend,
            TopApps: topApps,
            WorkSeconds: workTotal);
    }

    public async Task<(int PrunedBlockedAttempts, int PrunedSnapshots)> RunDatabaseMaintenanceAsync(
        DateOnly blockedAttemptCutoffLocalDate,
        int keepLatestSnapshots = 5,
        CancellationToken cancellationToken = default)
    {
        string cutoffIso = blockedAttemptCutoffLocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        int keepCount = Math.Max(1, keepLatestSnapshots);

        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        int prunedBlocked;
        await using (SqliteCommand cmd = connection.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM blocked_attempt_events WHERE local_date < $cutoff;";
            cmd.Parameters.AddWithValue("$cutoff", cutoffIso);
            prunedBlocked = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        int prunedSnapshots;
        await using (SqliteCommand cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                DELETE FROM permanent_list_snapshots
                WHERE id NOT IN (
                    SELECT id FROM permanent_list_snapshots ORDER BY id DESC LIMIT $keepCount
                );
                """;
            cmd.Parameters.AddWithValue("$keepCount", keepCount);
            prunedSnapshots = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Compact WAL and reclaim unused SQLite pages cleanly (never touches daily_app_usage, app_rules, or settings)
        await using (SqliteCommand walCmd = connection.CreateCommand())
        {
            walCmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            await walCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (SqliteCommand vacuumCmd = connection.CreateCommand())
        {
            vacuumCmd.CommandText = "VACUUM;";
            await vacuumCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return (prunedBlocked, prunedSnapshots);
    }

    public async Task<(bool Healthy, string Detail)> CheckDatabaseHealthAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand quickCheck = connection.CreateCommand();
            quickCheck.CommandText = "PRAGMA quick_check;";
            string? checkResult = (await quickCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) as string;

            await using SqliteCommand walCmd = connection.CreateCommand();
            walCmd.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
            await walCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            bool ok = string.Equals(checkResult, "ok", StringComparison.OrdinalIgnoreCase);
            return (ok, ok ? "SQLite integrity quick_check OK (WAL checkpointed)" : $"SQLite quick_check returned: {checkResult}");
        }
        catch (Exception ex)
        {
            return (false, $"SQLite health check error: {ex.Message}");
        }
    }

    private static KnownInstalledApp ReadKnownInstalledApp(SqliteDataReader reader) =>
        new(
            Id: reader.GetInt64(0),
            DisplayName: reader.GetString(1),
            ExecutableName: reader.GetString(2),
            ExecutablePath: reader.IsDBNull(3) ? null : reader.GetString(3),
            Source: reader.GetString(4),
            IsGame: reader.GetInt32(5) != 0,
            ReviewStatus: (KnownAppReviewStatus)reader.GetInt32(6),
            FirstSeenUtc: DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture));

    private static BlockedAppRule ReadAppRule(SqliteDataReader reader) =>
        new(
            Id: reader.GetInt64(0),
            Tier: (AppCategoryTier)reader.GetInt32(1),
            DisplayName: reader.GetString(2),
            ExecutableName: reader.GetString(3),
            ExecutablePath: reader.IsDBNull(4) ? null : reader.GetString(4),
            Source: reader.GetString(5),
            IsValorant: reader.GetInt32(6) != 0,
            IsEnabled: reader.GetInt32(7) != 0,
            CreatedUtc: DateTimeOffset.Parse(reader.GetString(8), CultureInfo.InvariantCulture));

    private static DomainRule ReadDomainRule(SqliteDataReader reader) =>
        new(
            Id: reader.GetInt64(0),
            Tier: (AppCategoryTier)reader.GetInt32(1),
            Domain: reader.GetString(2),
            CategoryLabel: reader.IsDBNull(3) ? null : reader.GetString(3),
            IsEnabled: reader.GetInt32(4) != 0,
            CreatedUtc: DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture));
}
