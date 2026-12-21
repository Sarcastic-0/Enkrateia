using Microsoft.Data.Sqlite;

namespace Enkrateia.Core.Persistence;

/// <summary>
/// Idempotent SQLite schema initializer and default Tier 3 preset seeder for Enkrateia.
/// </summary>
public static class SqliteSchemaInitializer
{
    public static async Task InitializeAsync(
        SqliteConnectionFactory connectionFactory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);

        await using SqliteConnection connection = await connectionFactory
            .OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);

        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS app_settings (
                key TEXT PRIMARY KEY NOT NULL,
                value TEXT NOT NULL,
                updated_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS app_rules (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                tier INTEGER NOT NULL,
                display_name TEXT NOT NULL,
                exe_name TEXT NOT NULL COLLATE NOCASE,
                exe_path TEXT NULL,
                source TEXT NOT NULL,
                is_valorant INTEGER NOT NULL DEFAULT 0,
                is_enabled INTEGER NOT NULL DEFAULT 1,
                created_utc TEXT NOT NULL,
                UNIQUE(tier, exe_name)
            );

            CREATE INDEX IF NOT EXISTS ix_app_rules_tier_enabled
                ON app_rules(tier, is_enabled);

            CREATE TABLE IF NOT EXISTS domain_rules (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                tier INTEGER NOT NULL,
                domain TEXT NOT NULL COLLATE NOCASE UNIQUE,
                category_label TEXT NULL,
                is_enabled INTEGER NOT NULL DEFAULT 1,
                created_utc TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_domain_rules_tier_enabled
                ON domain_rules(tier, is_enabled);

            CREATE TABLE IF NOT EXISTS permanent_list_snapshots (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                loaded_utc TEXT NOT NULL,
                file_count INTEGER NOT NULL,
                unique_domain_count INTEGER NOT NULL,
                content_sha256 TEXT NOT NULL,
                exceeds_hosts_threshold INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS active_session_checkpoint (
                singleton_id INTEGER PRIMARY KEY CHECK (singleton_id = 1),
                session_id TEXT NOT NULL,
                nonce BLOB NOT NULL,
                ciphertext BLOB NOT NULL,
                auth_tag BLOB NOT NULL,
                updated_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS session_history (
                session_id TEXT PRIMARY KEY NOT NULL,
                started_utc TEXT NOT NULL,
                ended_utc TEXT NULL,
                planned_duration_sec INTEGER NOT NULL,
                completed_cleanly INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS known_installed_apps (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                display_name TEXT NOT NULL,
                exe_name TEXT NOT NULL COLLATE NOCASE UNIQUE,
                exe_path TEXT NULL,
                source TEXT NOT NULL,
                is_game INTEGER NOT NULL DEFAULT 0,
                review_status INTEGER NOT NULL DEFAULT 0,
                first_seen_utc TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_known_installed_apps_status
                ON known_installed_apps(review_status);

            CREATE TABLE IF NOT EXISTS daily_app_usage (
                local_date TEXT NOT NULL,
                exe_name TEXT NOT NULL COLLATE NOCASE,
                display_name TEXT NOT NULL,
                category_label TEXT NOT NULL,
                active_seconds INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (local_date, exe_name)
            );

            CREATE INDEX IF NOT EXISTS ix_daily_app_usage_date
                ON daily_app_usage(local_date);

            CREATE TABLE IF NOT EXISTS blocked_attempt_events (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                local_date TEXT NOT NULL,
                target_name TEXT NOT NULL,
                block_kind TEXT NOT NULL,
                occurred_utc TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_blocked_attempt_events_date
                ON blocked_attempt_events(local_date);
            """;

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
