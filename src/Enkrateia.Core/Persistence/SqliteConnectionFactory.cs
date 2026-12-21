using Microsoft.Data.Sqlite;

namespace Enkrateia.Core.Persistence;

/// <summary>
/// Creates properly configured Microsoft.Data.Sqlite connections with WAL journaling and busy timeouts.
/// </summary>
public sealed class SqliteConnectionFactory
{
    private readonly string _connectionString;
    public string DatabaseFilePath { get; }

    public SqliteConnectionFactory(string databaseFilePath)
    {
        if (string.IsNullOrWhiteSpace(databaseFilePath))
        {
            throw new ArgumentException("Database file path cannot be empty.", nameof(databaseFilePath));
        }

        DatabaseFilePath = Path.GetFullPath(databaseFilePath);
        string? directory = Path.GetDirectoryName(DatabaseFilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabaseFilePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            DefaultTimeout = 5
        };

        _connectionString = builder.ToString();
    }

    public async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using SqliteCommand pragmaCmd = connection.CreateCommand();
        pragmaCmd.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA foreign_keys = ON;
            """;
        await pragmaCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        return connection;
    }
}
