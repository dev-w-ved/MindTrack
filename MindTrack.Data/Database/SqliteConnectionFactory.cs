using Microsoft.Data.Sqlite;
using MindTrack.Core.Services;

namespace MindTrack.Data.Database;

public sealed class SqliteConnectionFactory : IDisposable
{
    private readonly DatabaseOptions _options;
    private readonly string _connectionString;
    private int _disposed;

    internal SemaphoreSlim DatabaseWriteGate { get; } = new(1, 1);

    public SqliteConnectionFactory(DatabaseOptions options)
    {
        _options = options;
        var dir = Path.GetDirectoryName(_options.DatabasePath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _options.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = true,
            ForeignKeys = true,
            DefaultTimeout = 5
        };
        _connectionString = builder.ToString();
    }

    public string DatabasePath => _options.DatabasePath;
    public string BackupDirectory => _options.BackupDirectory;

    /// <summary>
    /// Begins a BEGIN IMMEDIATE transaction so SQLite acquires the write lock up front and
    /// honors busy_timeout rather than failing immediately with SQLITE_BUSY on read-to-write upgrade.
    /// </summary>
    public static SqliteTransaction BeginImmediateTransaction(SqliteConnection connection) =>
        connection.BeginTransaction(deferred: false);

    public async Task ConfigureDatabaseWalAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode = WAL;";
        var mode = (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false))?.ToString();
        if (!string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(_options.DatabasePath, ":memory:", StringComparison.OrdinalIgnoreCase))
        {
            MindTrackLogger.Warning("Database", "WalConfig", $"Expected WAL journal mode but SQLite reported '{mode ?? "null"}'.");
        }

        await using var pragmaCmd = connection.CreateCommand();
        pragmaCmd.CommandText = """
            PRAGMA foreign_keys = ON;
            PRAGMA synchronous = FULL;
            PRAGMA busy_timeout = 5000;
            """;
        await pragmaCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct = default)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                PRAGMA foreign_keys = ON;
                PRAGMA busy_timeout = 5000;
                PRAGMA synchronous = FULL;
                """;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static async Task ConfigureBackupDestinationAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            PRAGMA busy_timeout = 5000;
            PRAGMA synchronous = FULL;
            """;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            DatabaseWriteGate.Dispose();
        }
    }
}
