using System.Globalization;
using Microsoft.Data.Sqlite;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;
using MindTrack.Data.Database;
using MindTrack.Data.Migrations;

namespace MindTrack.Data.Repositories;

public sealed class SqliteUsageRepository : IUsageRepository
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SemaphoreSlim _writeLock;

    public string? RecoveryNotice { get; private set; }
    public string? DatabaseDirectory => Path.GetDirectoryName(_connectionFactory.DatabasePath);

    public SqliteUsageRepository(SqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
        _writeLock = connectionFactory.DatabaseWriteGate;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RecoveryNotice = null;
            var recoveredAlready = false;
            var dbPath = _connectionFactory.DatabasePath;

            if (File.Exists(dbPath) && new FileInfo(dbPath).Length > 0)
            {
                var (isCorrupt, reason) = await CheckIntegrityAsync(ct).ConfigureAwait(false);
                if (isCorrupt)
                {
                    await RecoverCorruptedDatabaseAsync(reason, ct).ConfigureAwait(false);
                    recoveredAlready = true;
                }
            }

            try
            {
                await _connectionFactory.ConfigureDatabaseWalAsync(ct).ConfigureAwait(false);
                await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
                if (!recoveredAlready &&
                    File.Exists(dbPath) &&
                    new FileInfo(dbPath).Length > 0 &&
                    await DatabaseMigrator.HasPendingMigrationsAsync(conn, ct).ConfigureAwait(false))
                {
                    await TryCreatePreMigrationBackupAsync(conn, ct).ConfigureAwait(false);
                }
                await DatabaseMigrator.MigrateAsync(conn, ct).ConfigureAwait(false);
            }
            catch (SqliteException ex) when (!recoveredAlready && ex.SqliteErrorCode is 11 or 26)
            {
                await RecoverCorruptedDatabaseAsync($"SQLite error {ex.SqliteErrorCode}: {ex.Message}", ct).ConfigureAwait(false);
                await _connectionFactory.ConfigureDatabaseWalAsync(ct).ConfigureAwait(false);
                await using var retryConn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
                await DatabaseMigrator.MigrateAsync(retryConn, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<(bool IsCorrupt, string Reason)> CheckIntegrityAsync(CancellationToken ct)
    {
        try
        {
            var checkBuilder = new SqliteConnectionStringBuilder
            {
                DataSource = _connectionFactory.DatabasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 5
            };
            await using var checkConn = new SqliteConnection(checkBuilder.ToString());
            await checkConn.OpenAsync(ct).ConfigureAwait(false);
            await using (var busyCmd = checkConn.CreateCommand())
            {
                busyCmd.CommandText = "PRAGMA busy_timeout = 5000;";
                await busyCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            await using var cmd = checkConn.CreateCommand();
            cmd.CommandText = "PRAGMA quick_check(1);";
            var result = (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false))?.ToString();
            if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                return (true, $"integrity check returned '{result ?? "null"}'");
            return (false, string.Empty);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26) // SQLITE_CORRUPT (11), SQLITE_NOTADB (26)
        {
            return (true, $"SQLite error {ex.SqliteErrorCode}: {ex.Message}");
        }
    }

    private async Task RecoverCorruptedDatabaseAsync(string reason, CancellationToken ct)
    {
        SqliteConnection.ClearAllPools();

        var dbPath = _connectionFactory.DatabasePath;
        var dir = Path.GetDirectoryName(dbPath) ?? ".";
        var baseName = Path.GetFileNameWithoutExtension(dbPath);
        var ext = Path.GetExtension(dbPath);
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var preservedPath = Path.Combine(dir, $"{baseName}.corrupt.{stamp}{ext}");

        MoveIfExists(dbPath, preservedPath, required: true);
        MoveIfExists(dbPath + "-wal", preservedPath + "-wal", required: false);
        MoveIfExists(dbPath + "-shm", preservedPath + "-shm", required: false);
        MoveIfExists(dbPath + "-journal", preservedPath + "-journal", required: false);

        string? restoredBackupName = null;
        if (Directory.Exists(_connectionFactory.BackupDirectory))
        {
            var candidates = new DirectoryInfo(_connectionFactory.BackupDirectory)
                .GetFiles("mindtrack-backup-*.db")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ThenByDescending(f => f.Name, StringComparer.Ordinal);

            foreach (var candidate in candidates)
            {
                if (candidate.Length == 0)
                    continue;

                if (await IsSqliteFileHealthyAsync(candidate.FullName, ct).ConfigureAwait(false))
                {
                    File.Copy(candidate.FullName, dbPath, overwrite: false);
                    restoredBackupName = candidate.Name;
                    break;
                }
            }
        }

        RecoveryNotice = restoredBackupName is not null
            ? $"TYME detected database corruption ({reason}). The damaged file was preserved as '{Path.GetFileName(preservedPath)}' and usage history was restored from backup '{restoredBackupName}'."
            : $"TYME detected database corruption ({reason}). The damaged file was preserved as '{Path.GetFileName(preservedPath)}' and a fresh database was initialized because no valid backup was available.";

        MindTrackLogger.Error("Database", "CorruptionRecovery", RecoveryNotice);
    }

    private async Task TryCreatePreMigrationBackupAsync(SqliteConnection openSourceConn, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(_connectionFactory.BackupDirectory);
            var preMigratePath = Path.Combine(
                _connectionFactory.BackupDirectory,
                $"mindtrack-pre-restore-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.db");
            var tempPath = $"{preMigratePath}.tmp";

            try
            {
                var destBuilder = new SqliteConnectionStringBuilder
                {
                    DataSource = tempPath,
                    Mode = SqliteOpenMode.ReadWriteCreate,
                    Pooling = false
                };
                await using (var destConn = new SqliteConnection(destBuilder.ToString()))
                {
                    await destConn.OpenAsync(ct).ConfigureAwait(false);
                    await SqliteConnectionFactory.ConfigureBackupDestinationAsync(destConn, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    openSourceConn.BackupDatabase(destConn);
                }

                if (await IsSqliteFileHealthyAsync(tempPath, ct).ConfigureAwait(false))
                {
                    File.Move(tempPath, preMigratePath, overwrite: true);
                    DeleteSidecarsBestEffort(tempPath);
                    PruneOldBackups(_connectionFactory.BackupDirectory, "mindtrack-pre-restore-*.db", keepCount: 5);
                }
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { /* ignore */ }
                }
                DeleteSidecarsBestEffort(tempPath);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Database", "PreMigrationBackup", "Could not create automatic pre-migration safety backup.", ex);
        }
    }

    private static void MoveIfExists(string sourcePath, string destPath, bool required)
    {
        if (!File.Exists(sourcePath))
            return;

        try
        {
            File.Move(sourcePath, destPath, overwrite: true);
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Database", "CorruptionRecovery", $"Failed to move '{Path.GetFileName(sourcePath)}' during recovery.", ex);
            if (required)
                throw new IOException($"Cannot quarantine damaged database file '{Path.GetFileName(sourcePath)}' while in use.", ex);
        }
    }

    private static async Task<bool> IsSqliteFileHealthyAsync(string path, CancellationToken ct)
    {
        try
        {
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 5
            };
            await using var conn = new SqliteConnection(builder.ToString());
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using (var busyCmd = conn.CreateCommand())
            {
                busyCmd.CommandText = "PRAGMA busy_timeout = 5000;";
                await busyCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA quick_check(1);";
            var res = (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false))?.ToString();
            if (!string.Equals(res, "ok", StringComparison.OrdinalIgnoreCase))
                return false;

            await using var schemaCmd = conn.CreateCommand();
            schemaCmd.CommandText = """
                SELECT COUNT(*)
                FROM sqlite_master
                WHERE type = 'table'
                  AND name IN ('Applications', 'UsageSessions', 'SchemaMigrations');
                """;
            var tableCount = Convert.ToInt32(await schemaCmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
            if (tableCount != 3)
                return false;

            await using var versionCmd = conn.CreateCommand();
            versionCmd.CommandText = "SELECT COALESCE(MAX(Version), 0) FROM SchemaMigrations;";
            var maxVer = Convert.ToInt32(await versionCmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
            return maxVer > 0 && maxVer <= DatabaseMigrator.MaxSupportedSchemaVersion;
        }
        catch
        {
            return false;
        }
    }

    public Task<AppRecord> UpsertApplicationAsync(
        string executableName,
        string displayName,
        string? executablePath,
        AppCategory defaultCategory,
        DateTimeOffset seenUtc,
        CancellationToken ct = default) =>
        UpsertApplicationAsync(
            executableName,
            displayName,
            executablePath,
            defaultCategory,
            seenUtc,
            packageFamilyName: null,
            ct);

    public async Task<AppRecord> UpsertApplicationAsync(
        string executableName,
        string displayName,
        string? executablePath,
        AppCategory defaultCategory,
        DateTimeOffset seenUtc,
        string? packageFamilyName,
        CancellationToken ct = default)
    {
        var normalizedPath = AppIdentityHelper.NormalizeExecutablePath(executablePath);
        var normalizedExe = AppIdentityHelper.NormalizeExecutableName(executableName, normalizedPath);
        var normalizedPfn = AppIdentityHelper.NormalizePackageFamilyName(packageFamilyName);
        var identityKey = AppIdentityHelper.ComputeIdentityKey(normalizedExe, normalizedPath, normalizedPfn);
        var nameFallbackKey = $"name:{normalizedExe}";
        var normalizedDisplay = string.IsNullOrWhiteSpace(displayName)
            ? AppCategorizer.ResolveFriendlyName(normalizedExe, null)
            : displayName.Trim();
        var seenIso = seenUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var transaction = SqliteConnectionFactory.BeginImmediateTransaction(conn);
            try
            {
                // Promote a sole unpathed legacy/elevated row only when no pathed installation exists yet for this executable.
                if (!string.IsNullOrEmpty(normalizedPath) && string.IsNullOrEmpty(normalizedPfn))
                {
                    await using var exactCheckCmd = conn.CreateCommand();
                    exactCheckCmd.Transaction = transaction;
                    exactCheckCmd.CommandText = "SELECT Id FROM Applications WHERE IdentityKey = $identityKey LIMIT 1;";
                    exactCheckCmd.Parameters.AddWithValue("$identityKey", identityKey);
                    var exactId = await exactCheckCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);

                    if (exactId is null || exactId == DBNull.Value)
                    {
                        await using var promoteCmd = conn.CreateCommand();
                        promoteCmd.Transaction = transaction;
                        promoteCmd.CommandText = """
                            UPDATE Applications
                            SET DisplayName = CASE
                                    WHEN length(trim(DisplayName)) = 0
                                         OR DisplayName = 'Unknown Application' THEN $display
                                    ELSE DisplayName
                                END,
                                ExecutablePath = $path,
                                IdentityKey = $identityKey,
                                Category = CASE
                                    WHEN IsCategoryUserAssigned = 1 THEN Category
                                    ELSE $cat
                                END,
                                LastSeenUtc = CASE
                                    WHEN $seen > LastSeenUtc THEN $seen
                                    ELSE LastSeenUtc
                                END
                            WHERE IdentityKey = $fallbackKey
                              AND ExecutablePath IS NULL
                              AND NOT EXISTS (
                                  SELECT 1 FROM Applications a2
                                  WHERE a2.ExecutableName = $exe AND a2.ExecutablePath IS NOT NULL
                              )
                            RETURNING Id, ExecutableName, DisplayName, ExecutablePath, IdentityKey, Category,
                                      IsCategoryUserAssigned, IsExcluded, FirstSeenUtc, LastSeenUtc;
                            """;
                        promoteCmd.Parameters.AddWithValue("$display", normalizedDisplay);
                        promoteCmd.Parameters.AddWithValue("$path", normalizedPath);
                        promoteCmd.Parameters.AddWithValue("$identityKey", identityKey);
                        promoteCmd.Parameters.AddWithValue("$cat", (int)defaultCategory);
                        promoteCmd.Parameters.AddWithValue("$seen", seenIso);
                        promoteCmd.Parameters.AddWithValue("$fallbackKey", nameFallbackKey);
                        promoteCmd.Parameters.AddWithValue("$exe", normalizedExe);

                        await using var promoteReader = await promoteCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                        if (await promoteReader.ReadAsync(ct).ConfigureAwait(false))
                        {
                            var promoted = ReadAppRecord(promoteReader);
                            await promoteReader.CloseAsync().ConfigureAwait(false);
                            await transaction.CommitAsync(ct).ConfigureAwait(false);
                            return promoted;
                        }
                    }
                }

                await using var cmd = conn.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = """
                    INSERT INTO Applications (
                        ExecutableName, DisplayName, ExecutablePath, IdentityKey, Category,
                        IsCategoryUserAssigned, IsExcluded, FirstSeenUtc, LastSeenUtc
                    )
                    VALUES ($exe, $display, $path, $identityKey, $cat, 0, 0, $seen, $seen)
                    ON CONFLICT(IdentityKey) DO UPDATE SET
                        DisplayName = CASE
                            WHEN length(trim(Applications.DisplayName)) = 0
                                 OR Applications.DisplayName = 'Unknown Application' THEN excluded.DisplayName
                            ELSE Applications.DisplayName
                        END,
                        ExecutablePath = COALESCE(excluded.ExecutablePath, Applications.ExecutablePath),
                        Category = CASE
                            WHEN Applications.IsCategoryUserAssigned = 1 THEN Applications.Category
                            ELSE excluded.Category
                        END,
                        LastSeenUtc = CASE
                            WHEN excluded.LastSeenUtc > Applications.LastSeenUtc THEN excluded.LastSeenUtc
                            ELSE Applications.LastSeenUtc
                        END
                    RETURNING Id, ExecutableName, DisplayName, ExecutablePath, IdentityKey, Category,
                              IsCategoryUserAssigned, IsExcluded, FirstSeenUtc, LastSeenUtc;
                    """;
                cmd.Parameters.AddWithValue("$exe", normalizedExe);
                cmd.Parameters.AddWithValue("$display", normalizedDisplay);
                cmd.Parameters.AddWithValue("$path", (object?)normalizedPath ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$identityKey", identityKey);
                cmd.Parameters.AddWithValue("$cat", (int)defaultCategory);
                cmd.Parameters.AddWithValue("$seen", seenIso);

                AppRecord result;
                await using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
                {
                    if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                        throw new InvalidOperationException($"Failed to upsert application '{normalizedExe}' ({identityKey}).");

                    result = ReadAppRecord(reader);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return result;
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task UpdateApplicationCategoryAsync(long appId, AppCategory category, bool userAssigned, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE Applications
                SET Category = $cat,
                    IsCategoryUserAssigned = $userAssigned
                WHERE Id = $appId;
                """;
            cmd.Parameters.AddWithValue("$cat", (int)category);
            cmd.Parameters.AddWithValue("$userAssigned", userAssigned ? 1 : 0);
            cmd.Parameters.AddWithValue("$appId", appId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task UpdateApplicationExclusionAsync(long appId, bool isExcluded, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE Applications
                SET IsExcluded = $excluded
                WHERE Id = $appId;
                """;
            cmd.Parameters.AddWithValue("$excluded", isExcluded ? 1 : 0);
            cmd.Parameters.AddWithValue("$appId", appId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<AppRecord>> GetAllApplicationsAsync(CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, ExecutableName, DisplayName, ExecutablePath, IdentityKey, Category,
                   IsCategoryUserAssigned, IsExcluded, FirstSeenUtc, LastSeenUtc
            FROM Applications
            ORDER BY LastSeenUtc DESC;
            """;

        var list = new List<AppRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(ReadAppRecord(reader));
        }

        return list;
    }

    public async Task PersistSessionsBatchAsync(IReadOnlyList<UsageSession> sessions, CancellationToken ct = default)
    {
        if (sessions.Count == 0)
            return;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var transaction = SqliteConnectionFactory.BeginImmediateTransaction(conn);

            try
            {
                var touchedDailyKeys = new HashSet<(string LocalDate, long AppId)>();

                await using var upsertSessionCmd = conn.CreateCommand();
                upsertSessionCmd.Transaction = transaction;
                upsertSessionCmd.CommandText = """
                    INSERT INTO UsageSessions (
                        SessionGroupId, AppId, StartUtc, EndUtc, LocalDate, LocalHour,
                        ActiveSeconds, IdleSeconds, EndReason
                    )
                    VALUES (
                        $groupId, $appId, $startUtc, $endUtc, $localDate, $localHour,
                        $activeSec, $idleSec, $endReason
                    )
                    ON CONFLICT(SessionGroupId, LocalDate, LocalHour) DO UPDATE SET
                        EndUtc = CASE
                            WHEN excluded.EndUtc > UsageSessions.EndUtc THEN excluded.EndUtc
                            ELSE UsageSessions.EndUtc
                        END,
                        ActiveSeconds = CASE
                            WHEN $allowOverwrite = 1 THEN excluded.ActiveSeconds
                            ELSE MAX(UsageSessions.ActiveSeconds, excluded.ActiveSeconds)
                        END,
                        IdleSeconds = CASE
                            WHEN $allowOverwrite = 1 THEN excluded.IdleSeconds
                            ELSE MAX(UsageSessions.IdleSeconds, excluded.IdleSeconds)
                        END,
                        EndReason = excluded.EndReason;
                    """;

                var pGroupId = upsertSessionCmd.Parameters.Add("$groupId", SqliteType.Text);
                var pAppId = upsertSessionCmd.Parameters.Add("$appId", SqliteType.Integer);
                var pStartUtc = upsertSessionCmd.Parameters.Add("$startUtc", SqliteType.Text);
                var pEndUtc = upsertSessionCmd.Parameters.Add("$endUtc", SqliteType.Text);
                var pLocalDate = upsertSessionCmd.Parameters.Add("$localDate", SqliteType.Text);
                var pLocalHour = upsertSessionCmd.Parameters.Add("$localHour", SqliteType.Integer);
                var pActiveSec = upsertSessionCmd.Parameters.Add("$activeSec", SqliteType.Integer);
                var pIdleSec = upsertSessionCmd.Parameters.Add("$idleSec", SqliteType.Integer);
                var pEndReason = upsertSessionCmd.Parameters.Add("$endReason", SqliteType.Integer);
                var pAllowOverwrite = upsertSessionCmd.Parameters.Add("$allowOverwrite", SqliteType.Integer);

                foreach (var session in sessions)
                {
                    var active = Math.Max(0, session.ActiveSeconds);
                    var idle = Math.Max(0, session.IdleSeconds);
                    if (active == 0 && idle == 0 && !session.AllowMetricOverwrite)
                        continue;

                    var endUtc = session.EndUtc >= session.StartUtc ? session.EndUtc : session.StartUtc;
                    var hour = Math.Clamp(session.LocalHour, 0, 23);

                    pGroupId.Value = session.SessionGroupId;
                    pAppId.Value = session.AppId;
                    pStartUtc.Value = session.StartUtc.ToUniversalTime().ToString("O");
                    pEndUtc.Value = endUtc.ToUniversalTime().ToString("O");
                    pLocalDate.Value = session.LocalDate;
                    pLocalHour.Value = hour;
                    pActiveSec.Value = active;
                    pIdleSec.Value = idle;
                    pEndReason.Value = (int)session.EndReason;
                    pAllowOverwrite.Value = session.AllowMetricOverwrite ? 1 : 0;

                    await upsertSessionCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    touchedDailyKeys.Add((session.LocalDate, session.AppId));
                }

                // Recompute touched (LocalDate, AppId) rows from UsageSessions so checkpoints never double-count.
                await using var recomputeCmd = conn.CreateCommand();
                recomputeCmd.Transaction = transaction;
                recomputeCmd.CommandText = """
                    INSERT INTO DailyUsage (
                        LocalDate, AppId, TotalActiveSeconds, TotalIdleSeconds,
                        SessionCount, LongestSessionSeconds, LastUsedUtc
                    )
                    SELECT
                        $localDate,
                        $appId,
                        COALESCE(SUM(ActiveSeconds), 0),
                        COALESCE(SUM(IdleSeconds), 0),
                        COUNT(DISTINCT SessionGroupId),
                        COALESCE((
                            SELECT MAX(GroupActive)
                            FROM (
                                SELECT SUM(ActiveSeconds) AS GroupActive
                                FROM UsageSessions
                                WHERE LocalDate = $localDate AND AppId = $appId
                                GROUP BY SessionGroupId
                            )
                        ), 0),
                        COALESCE(MAX(EndUtc), $fallbackUtc)
                    FROM UsageSessions
                    WHERE LocalDate = $localDate AND AppId = $appId
                    ON CONFLICT(LocalDate, AppId) DO UPDATE SET
                        TotalActiveSeconds = excluded.TotalActiveSeconds,
                        TotalIdleSeconds = excluded.TotalIdleSeconds,
                        SessionCount = excluded.SessionCount,
                        LongestSessionSeconds = excluded.LongestSessionSeconds,
                        LastUsedUtc = excluded.LastUsedUtc;
                    """;

                var pDailyDate = recomputeCmd.Parameters.Add("$localDate", SqliteType.Text);
                var pDailyAppId = recomputeCmd.Parameters.Add("$appId", SqliteType.Integer);
                var pFallbackUtc = recomputeCmd.Parameters.Add("$fallbackUtc", SqliteType.Text);
                pFallbackUtc.Value = DateTimeOffset.UtcNow.ToString("O");

                foreach (var (localDate, appId) in touchedDailyKeys)
                {
                    pDailyDate.Value = localDate;
                    pDailyAppId.Value = appId;
                    await recomputeCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<DailyUsageSummary>> GetDailyUsageAsync(DateOnly date, CancellationToken ct = default)
    {
        return await GetUsageRangeAsync(date, date, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DailyUsageSummary>> GetUsageRangeAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                d.LocalDate,
                d.AppId,
                a.ExecutableName,
                a.DisplayName,
                a.ExecutablePath,
                a.Category,
                d.TotalActiveSeconds,
                d.TotalIdleSeconds,
                d.SessionCount,
                d.LongestSessionSeconds,
                d.LastUsedUtc
            FROM DailyUsage d
            INNER JOIN Applications a ON a.Id = d.AppId
            WHERE d.LocalDate >= $fromDate AND d.LocalDate <= $toDate
              AND a.IsExcluded = 0
            ORDER BY d.TotalActiveSeconds DESC;
            """;
        cmd.Parameters.AddWithValue("$fromDate", fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$toDate", toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        var results = new List<DailyUsageSummary>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            results.Add(new DailyUsageSummary
            {
                LocalDate = reader.GetString(0),
                AppId = reader.GetInt64(1),
                ExecutableName = reader.GetString(2),
                DisplayName = reader.GetString(3),
                ExecutablePath = reader.IsDBNull(4) ? null : reader.GetString(4),
                Category = (AppCategory)reader.GetInt32(5),
                TotalActiveSeconds = reader.GetInt64(6),
                TotalIdleSeconds = reader.GetInt64(7),
                SessionCount = reader.GetInt32(8),
                LongestSessionSeconds = reader.GetInt32(9),
                LastUsedUtc = DateTimeOffset.Parse(reader.GetString(10), CultureInfo.InvariantCulture)
            });
        }

        return results;
    }

    public async Task<IReadOnlyList<DailyUsageSummary>> GetApplicationDailyHistoryAsync(
        long appId,
        DateOnly fromDate,
        DateOnly toDate,
        CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                d.LocalDate,
                d.AppId,
                a.ExecutableName,
                a.DisplayName,
                a.ExecutablePath,
                a.Category,
                d.TotalActiveSeconds,
                d.TotalIdleSeconds,
                d.SessionCount,
                d.LongestSessionSeconds,
                d.LastUsedUtc
            FROM DailyUsage d
            INNER JOIN Applications a ON a.Id = d.AppId
            WHERE d.AppId = $appId
              AND d.LocalDate >= $fromDate
              AND d.LocalDate <= $toDate
              AND a.IsExcluded = 0
            ORDER BY d.LocalDate ASC;
            """;
        cmd.Parameters.AddWithValue("$appId", appId);
        cmd.Parameters.AddWithValue("$fromDate", fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$toDate", toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        var results = new List<DailyUsageSummary>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            results.Add(new DailyUsageSummary
            {
                LocalDate = reader.GetString(0),
                AppId = reader.GetInt64(1),
                ExecutableName = reader.GetString(2),
                DisplayName = reader.GetString(3),
                ExecutablePath = reader.IsDBNull(4) ? null : reader.GetString(4),
                Category = (AppCategory)reader.GetInt32(5),
                TotalActiveSeconds = reader.GetInt64(6),
                TotalIdleSeconds = reader.GetInt64(7),
                SessionCount = reader.GetInt32(8),
                LongestSessionSeconds = reader.GetInt32(9),
                LastUsedUtc = DateTimeOffset.Parse(reader.GetString(10), CultureInfo.InvariantCulture)
            });
        }

        return results;
    }

    public async Task<IReadOnlyList<UsageSession>> GetSessionsForDateAsync(DateOnly date, CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                s.Id,
                s.SessionGroupId,
                s.AppId,
                a.ExecutableName,
                a.DisplayName,
                a.ExecutablePath,
                a.Category,
                s.StartUtc,
                s.EndUtc,
                s.LocalDate,
                s.LocalHour,
                s.ActiveSeconds,
                s.IdleSeconds,
                s.EndReason
            FROM UsageSessions s
            INNER JOIN Applications a ON a.Id = s.AppId
            WHERE s.LocalDate = $localDate
              AND a.IsExcluded = 0
            ORDER BY s.StartUtc DESC;
            """;
        cmd.Parameters.AddWithValue("$localDate", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        var results = new List<UsageSession>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            results.Add(new UsageSession
            {
                Id = reader.GetInt64(0),
                SessionGroupId = reader.GetString(1),
                AppId = reader.GetInt64(2),
                ExecutableName = reader.GetString(3),
                DisplayName = reader.GetString(4),
                ExecutablePath = reader.IsDBNull(5) ? null : reader.GetString(5),
                Category = (AppCategory)reader.GetInt32(6),
                StartUtc = DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture),
                EndUtc = DateTimeOffset.Parse(reader.GetString(8), CultureInfo.InvariantCulture),
                LocalDate = reader.GetString(9),
                LocalHour = reader.GetInt32(10),
                ActiveSeconds = reader.GetInt32(11),
                IdleSeconds = reader.GetInt32(12),
                EndReason = (SessionEndReason)reader.GetInt32(13)
            });
        }

        return results;
    }

    public async Task<IReadOnlyList<HourlyActivityPoint>> GetHourlyActivityAsync(DateOnly date, CancellationToken ct = default)
    {
        var activeByHour = new long[24];
        var idleByHour = new long[24];

        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT s.LocalHour, SUM(s.ActiveSeconds), SUM(s.IdleSeconds)
            FROM UsageSessions s
            INNER JOIN Applications a ON a.Id = s.AppId
            WHERE s.LocalDate = $localDate
              AND a.IsExcluded = 0
            GROUP BY s.LocalHour;
            """;
        cmd.Parameters.AddWithValue("$localDate", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var hour = reader.GetInt32(0);
            if (hour is >= 0 and < 24)
            {
                activeByHour[hour] = reader.GetInt64(1);
                idleByHour[hour] = reader.GetInt64(2);
            }
        }

        var points = new HourlyActivityPoint[24];
        for (var h = 0; h < 24; h++)
        {
            points[h] = new HourlyActivityPoint(h, activeByHour[h], idleByHour[h]);
        }

        return points;
    }

    public async Task<FocusSummarySnapshot> GetFocusSummaryAsync(DateOnly date, CancellationToken ct = default)
    {
        return await GetFocusSummaryRangeAsync(date, date, ct).ConfigureAwait(false);
    }

    public async Task<FocusSummarySnapshot> GetFocusSummaryRangeAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                COUNT(*),
                COALESCE(SUM(CompletedSeconds), 0)
            FROM FocusSessions
            WHERE LocalDate >= $fromDate AND LocalDate <= $toDate AND Status = 1;
            """;
        cmd.Parameters.AddWithValue("$fromDate", fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$toDate", toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var completed = 0;
        var totalSeconds = 0L;
        if (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            completed = reader.GetInt32(0);
            totalSeconds = reader.GetInt64(1);
        }

        // Compute current focus streak up to toDate
        var streak = 0;
        await using var streakCmd = conn.CreateCommand();
        streakCmd.CommandText = """
            SELECT DISTINCT LocalDate
            FROM FocusSessions
            WHERE Status = 1 AND LocalDate <= $toDate
            ORDER BY LocalDate DESC
            LIMIT 90;
            """;
        streakCmd.Parameters.AddWithValue("$toDate", toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        var dates = new HashSet<DateOnly>();
        await using (var sr = await streakCmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await sr.ReadAsync(ct).ConfigureAwait(false))
            {
                if (DateOnly.TryParseExact(sr.GetString(0), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                    dates.Add(d);
            }
        }

        var cursor = dates.Contains(toDate) ? toDate : toDate.AddDays(-1);
        while (dates.Contains(cursor))
        {
            streak++;
            cursor = cursor.AddDays(-1);
        }

        var focusGoalMinutes = 90;
        await using (var goalCmd = conn.CreateCommand())
        {
            goalCmd.CommandText = "SELECT Value FROM UserSettings WHERE Key = $key LIMIT 1;";
            goalCmd.Parameters.AddWithValue("$key", nameof(UserSettings.DailyFocusGoalMinutes));
            var goalObj = await goalCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (goalObj is string goalStr &&
                int.TryParse(goalStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedGoal))
            {
                focusGoalMinutes = Math.Clamp(parsedGoal, 5, 720);
            }
        }

        return new FocusSummarySnapshot(completed, totalSeconds, streak, focusGoalMinutes * 60L);
    }

    public async Task<string> CreateDatabaseBackupAsync(string destinationDirectory, CancellationToken ct = default)
    {
        Directory.CreateDirectory(destinationDirectory);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

        string destPath;
        string fileName;
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            fileName = $"mindtrack-backup-{stamp}.db";
            destPath = Path.Combine(destinationDirectory, fileName);
            var suffix = 2;
            while (File.Exists(destPath))
            {
                fileName = $"mindtrack-backup-{stamp}-{suffix}.db";
                destPath = Path.Combine(destinationDirectory, fileName);
                suffix++;
            }

            var tempPath = Path.Combine(destinationDirectory, $".{fileName}.{Guid.NewGuid():N}.tmp");
            try
            {
                await using (var sourceConn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false))
                {
                    var destBuilder = new SqliteConnectionStringBuilder
                    {
                        DataSource = tempPath,
                        Mode = SqliteOpenMode.ReadWriteCreate,
                        Pooling = false
                    };
                    await using var destConn = new SqliteConnection(destBuilder.ToString());
                    await destConn.OpenAsync(ct).ConfigureAwait(false);
                    await SqliteConnectionFactory.ConfigureBackupDestinationAsync(destConn, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    sourceConn.BackupDatabase(destConn);
                }

                if (!await IsSqliteFileHealthyAsync(tempPath, ct).ConfigureAwait(false))
                {
                    throw new InvalidDataException("Generated SQLite backup failed integrity verification.");
                }

                File.Move(tempPath, destPath, overwrite: false);
                DeleteSidecarsBestEffort(tempPath);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                    DeleteSidecarsBestEffort(tempPath);
                }
                catch (Exception cleanupEx)
                {
                    MindTrackLogger.Warning("Database", "BackupCleanup", $"Failed deleting incomplete backup staging file '{Path.GetFileName(tempPath)}'.", cleanupEx);
                }
                throw;
            }
        }
        finally
        {
            _writeLock.Release();
        }

        PruneDailyBackupsKeepingDistinctDays(destinationDirectory, keepDistinctDays: 7, maxTotalFiles: 14);
        PruneOldBackups(destinationDirectory, "mindtrack-pre-restore-*.db", keepCount: 5);

        return destPath;
    }

    private static void DeleteSidecarsStrict(string baseDbPath)
    {
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
        {
            var sidecar = baseDbPath + suffix;
            if (!File.Exists(sidecar))
                continue;

            File.Delete(sidecar);
        }
    }

    private static void PruneDailyBackupsKeepingDistinctDays(string directory, int keepDistinctDays, int maxTotalFiles)
    {
        if (!Directory.Exists(directory))
            return;

        var ordered = new DirectoryInfo(directory)
            .GetFiles("mindtrack-backup-*.db")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ThenByDescending(f => f.Name, StringComparer.Ordinal)
            .ToList();

        var distinctDates = new HashSet<string>(StringComparer.Ordinal);
        var kept = 0;

        foreach (var file in ordered)
        {
            var datePrefix = file.Name.Length >= "mindtrack-backup-yyyyMMdd".Length
                ? file.Name.Substring("mindtrack-backup-".Length, 8)
                : file.LastWriteTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

            var keepForDay = distinctDates.Count < keepDistinctDays || distinctDates.Contains(datePrefix);
            if (keepForDay && kept < maxTotalFiles)
            {
                distinctDates.Add(datePrefix);
                kept++;
                continue;
            }

            try { file.Delete(); }
            catch (Exception ex) { MindTrackLogger.Warning("Database", "BackupRetention", $"Failed pruning old backup '{file.Name}'.", ex); }
        }
    }

    private static void DeleteSidecarsBestEffort(string baseDbPath)
    {
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
        {
            var sidecar = baseDbPath + suffix;
            if (!File.Exists(sidecar))
                continue;

            try
            {
                File.Delete(sidecar);
            }
            catch (Exception ex)
            {
                MindTrackLogger.Warning("Database", "RestoreCleanup", $"Failed deleting sidecar '{Path.GetFileName(sidecar)}'.", ex);
            }
        }
    }

    private static void PruneOldBackups(string directory, string searchPattern, int keepCount)
    {
        if (keepCount < 0 || !Directory.Exists(directory))
            return;

        var existingBackups = new DirectoryInfo(directory)
            .GetFiles(searchPattern)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ThenByDescending(f => f.Name, StringComparer.Ordinal)
            .Skip(keepCount);

        foreach (var oldBackup in existingBackups)
        {
            try { oldBackup.Delete(); }
            catch (Exception ex) { MindTrackLogger.Warning("Database", "BackupRetention", $"Failed pruning old backup '{oldBackup.Name}'.", ex); }
        }
    }

    public async Task PurgeHistoryOlderThanAsync(DateOnly cutoffDate, CancellationToken ct = default)
    {
        var result = await PurgeHistoryOlderThanInternalAsync(cutoffDate, throwOnError: true, ct).ConfigureAwait(false);
        if (!result.Success)
            throw new InvalidOperationException(result.ErrorMessage ?? "Retention purge failed.");
    }

    public Task<RetentionPurgeResult> PurgeHistoryOlderThanWithResultAsync(DateOnly cutoffDate, CancellationToken ct = default) =>
        PurgeHistoryOlderThanInternalAsync(cutoffDate, throwOnError: false, ct);

    private async Task<RetentionPurgeResult> PurgeHistoryOlderThanInternalAsync(DateOnly cutoffDate, bool throwOnError, CancellationToken ct)
    {
        var cutoffStr = cutoffDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var cutoffLocalMidnight = cutoffDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        var tz = TimeZoneInfo.Local;
        if (tz.IsInvalidTime(cutoffLocalMidnight))
            cutoffLocalMidnight = cutoffLocalMidnight.AddHours(1);
        var cutoffUtcStr = new DateTimeOffset(cutoffLocalMidnight, tz.GetUtcOffset(cutoffLocalMidnight))
            .ToUniversalTime()
            .ToString("O");

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var transaction = SqliteConnectionFactory.BeginImmediateTransaction(conn);
            try
            {
                async Task<int> ExecDeleteAsync(string sql, string paramName, string paramValue)
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.Transaction = transaction;
                    cmd.CommandText = sql;
                    cmd.Parameters.AddWithValue(paramName, paramValue);
                    return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                var usageSessions = await ExecDeleteAsync("DELETE FROM UsageSessions WHERE LocalDate < $cutoff;", "$cutoff", cutoffStr).ConfigureAwait(false);
                var dailyUsage = await ExecDeleteAsync("DELETE FROM DailyUsage WHERE LocalDate < $cutoff;", "$cutoff", cutoffStr).ConfigureAwait(false);
                var websiteSessions = await ExecDeleteAsync("DELETE FROM WebsiteSessions WHERE LocalDate < $cutoff;", "$cutoff", cutoffStr).ConfigureAwait(false);
                var dailyWebsites = await ExecDeleteAsync("DELETE FROM DailyWebsiteUsage WHERE LocalDate < $cutoff;", "$cutoff", cutoffStr).ConfigureAwait(false);
                var focusSessions = await ExecDeleteAsync("DELETE FROM FocusSessions WHERE LocalDate < $cutoff;", "$cutoff", cutoffStr).ConfigureAwait(false);
                var breakHistory = await ExecDeleteAsync("DELETE FROM BreakHistory WHERE LocalDate < $cutoff;", "$cutoff", cutoffStr).ConfigureAwait(false);
                var wellbeingScores = await ExecDeleteAsync("DELETE FROM DailyWellbeingScores WHERE LocalDate < $cutoff;", "$cutoff", cutoffStr).ConfigureAwait(false);

                var orphanedApps = await ExecDeleteAsync(
                    """
                    DELETE FROM Applications
                    WHERE LastSeenUtc < $cutoffUtc
                      AND COALESCE(IsExcluded, 0) = 0
                      AND COALESCE(IsCategoryUserAssigned, 0) = 0
                      AND NOT EXISTS (SELECT 1 FROM UsageSessions u WHERE u.AppId = Applications.Id)
                      AND NOT EXISTS (SELECT 1 FROM DailyUsage d WHERE d.AppId = Applications.Id);
                    """,
                    "$cutoffUtc",
                    cutoffUtcStr).ConfigureAwait(false);

                var orphanedWebsites = await ExecDeleteAsync(
                    """
                    DELETE FROM Websites
                    WHERE LastSeenUtc < $cutoffUtc
                      AND COALESCE(IsExcluded, 0) = 0
                      AND COALESCE(IsCategoryUserAssigned, 0) = 0
                      AND NOT EXISTS (SELECT 1 FROM WebsiteSessions w WHERE w.WebsiteId = Websites.Id)
                      AND NOT EXISTS (SELECT 1 FROM DailyWebsiteUsage dw WHERE dw.WebsiteId = Websites.Id);
                    """,
                    "$cutoffUtc",
                    cutoffUtcStr).ConfigureAwait(false);

                await transaction.CommitAsync(ct).ConfigureAwait(false);

                return new RetentionPurgeResult(
                    Success: true,
                    UsageSessionsDeleted: usageSessions,
                    DailyUsageDeleted: dailyUsage,
                    WebsiteSessionsDeleted: websiteSessions,
                    DailyWebsiteUsageDeleted: dailyWebsites,
                    FocusSessionsDeleted: focusSessions,
                    BreakHistoryDeleted: breakHistory,
                    WellbeingScoresDeleted: wellbeingScores,
                    OrphanedAppsDeleted: orphanedApps,
                    OrphanedWebsitesDeleted: orphanedWebsites);
            }
            catch (OperationCanceledException)
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { /* rollback best effort */ }
                MindTrackLogger.Error("Database", "RetentionPurge", "Transactional retention purge failed; rolled back.", ex);
                if (throwOnError)
                    throw;

                return new RetentionPurgeResult(false, 0, 0, 0, 0, 0, 0, 0, 0, 0, ex.Message);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task DeleteAllUsageHistoryAsync(CancellationToken ct = default) =>
        DeleteAllUsageHistoryAsync(deleteBackups: false, deleteLimits: false, ct);

    public async Task DeleteAllUsageHistoryAsync(bool deleteBackups, bool deleteLimits, CancellationToken ct = default)
    {
        var result = await DeleteAllUsageHistoryWithResultAsync(deleteBackups, deleteLimits, ct).ConfigureAwait(false);
        if (!result.Success && !string.IsNullOrWhiteSpace(result.ErrorMessage))
        {
            throw new InvalidOperationException(result.ErrorMessage);
        }
    }

    public async Task<DeleteHistoryResult> DeleteAllUsageHistoryWithResultAsync(bool deleteBackups, bool deleteLimits, CancellationToken ct = default)
    {
        var deletedCount = 0;
        var failures = new List<BackupDeletionFailure>();

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var transaction = SqliteConnectionFactory.BeginImmediateTransaction(conn);
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = transaction;
                var limitSql = deleteLimits
                    ? "DELETE FROM UsageLimits;"
                    : "UPDATE UsageLimits SET ExtraMinutesToday = 0, WarningStateToday = 0;";
                cmd.CommandText = $"""
                    DELETE FROM UsageSessions;
                    DELETE FROM DailyUsage;
                    DELETE FROM FocusSessions;
                    DELETE FROM WebsiteSessions;
                    DELETE FROM DailyWebsiteUsage;
                    DELETE FROM BreakHistory;
                    DELETE FROM DailyWellbeingScores;
                    DELETE FROM Applications;
                    DELETE FROM Websites;
                    UPDATE Achievements SET UnlockedUtc = NULL, ProgressCurrent = 0;
                    {limitSql}
                    """;
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }

            await using (var vacuumCmd = conn.CreateCommand())
            {
                vacuumCmd.CommandText = """
                    PRAGMA wal_checkpoint(TRUNCATE);
                    VACUUM;
                    PRAGMA wal_checkpoint(TRUNCATE);
                    """;
                await vacuumCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // Close active SQLite connection and clear pools before removing any managed copy/journal files.
            await conn.CloseAsync().ConfigureAwait(false);
            SqliteConnection.ClearAllPools();

            void TryDeletePattern(string dir, string pattern, string category)
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                    return;

                foreach (var file in Directory.GetFiles(dir, pattern))
                {
                    try
                    {
                        File.Delete(file);
                        deletedCount++;
                    }
                    catch (Exception ex)
                    {
                        MindTrackLogger.Warning("Database", category, $"Failed removing '{Path.GetFileName(file)}'.", ex);
                        failures.Add(new BackupDeletionFailure(file, ex.Message));
                    }
                }
            }

            var dbDir = Path.GetDirectoryName(_connectionFactory.DatabasePath);
            var dbFileName = Path.GetFileName(_connectionFactory.DatabasePath);
            var dbBase = Path.GetFileNameWithoutExtension(_connectionFactory.DatabasePath);
            if (!string.IsNullOrWhiteSpace(dbDir) && Directory.Exists(dbDir))
            {
                TryDeletePattern(dbDir, $"{dbBase}.corrupt.*", "DeleteCorrupt");
                TryDeletePattern(dbDir, $"{dbFileName}.restore-stage-*.tmp", "DeleteTempRestore");
                TryDeletePattern(dbDir, $"{dbFileName}.restore-prev-*.tmp", "DeleteTempRestore");
                TryDeletePattern(dbDir, "pending-sessions.journal.json", "DeleteRecoveryJournal");
                TryDeletePattern(dbDir, "pending-sessions.journal.prev.json", "DeleteRecoveryJournal");
                TryDeletePattern(dbDir, ".pending-sessions.manifest.*", "DeleteRecoveryJournal");
                TryDeletePattern(dbDir, "pending-sessions.journal.*.json", "DeleteRecoveryJournal");
                TryDeletePattern(dbDir, "pending-sessions.journal*.tmp*", "DeleteRecoveryJournal");
                TryDeletePattern(dbDir, "pending-sessions.corrupt.*.json", "DeleteRecoveryJournal");

                foreach (var dirPattern in new[] { "pending-sessions.gen.*", "pending-sessions.staging.*" })
                {
                    foreach (var subDir in Directory.GetDirectories(dbDir, dirPattern))
                    {
                        try
                        {
                            Directory.Delete(subDir, recursive: true);
                            deletedCount++;
                        }
                        catch (Exception ex)
                        {
                            MindTrackLogger.Warning("Database", "DeleteRecoveryJournal", $"Failed removing '{Path.GetFileName(subDir)}'.", ex);
                            failures.Add(new BackupDeletionFailure(subDir, ex.Message));
                        }
                    }
                }
            }

            if (deleteBackups && Directory.Exists(_connectionFactory.BackupDirectory))
            {
                TryDeletePattern(_connectionFactory.BackupDirectory, "mindtrack-backup-*.db*", "DeleteBackups");
                TryDeletePattern(_connectionFactory.BackupDirectory, "mindtrack-pre-restore-*.db*", "DeletePreRestoreBackups");
                TryDeletePattern(_connectionFactory.BackupDirectory, ".mindtrack-backup-*.tmp*", "DeleteBackupTemps");
                TryDeletePattern(_connectionFactory.BackupDirectory, "mindtrack-pre-restore-*.tmp*", "DeleteBackupTemps");
            }

            return new DeleteHistoryResult(failures.Count == 0, deletedCount, failures);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<bool> RestoreFromBackupAsync(string backupFilePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(backupFilePath) || !File.Exists(backupFilePath))
            return false;

        if (!await IsSqliteFileHealthyAsync(backupFilePath, ct).ConfigureAwait(false))
            return false;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dbPath = _connectionFactory.DatabasePath;
            var dbDir = Path.GetDirectoryName(dbPath) ?? AppContext.BaseDirectory;
            Directory.CreateDirectory(dbDir);
            Directory.CreateDirectory(_connectionFactory.BackupDirectory);

            // 1. Always preserve a pre-restore backup of the current live database before altering anything.
            string? createdPreRestorePath = null;
            if (File.Exists(dbPath))
            {
                var preRestoreName = $"mindtrack-pre-restore-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.db";
                var preRestorePath = Path.Combine(_connectionFactory.BackupDirectory, preRestoreName);
                var preStagePath = $"{preRestorePath}.tmp";

                try
                {
                    if (await IsSqliteFileHealthyAsync(dbPath, ct).ConfigureAwait(false))
                    {
                        await using (var sourceConn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false))
                        {
                            var destBuilder = new SqliteConnectionStringBuilder
                            {
                                DataSource = preStagePath,
                                Mode = SqliteOpenMode.ReadWriteCreate,
                                Pooling = false
                            };
                            await using var destConn = new SqliteConnection(destBuilder.ToString());
                            await destConn.OpenAsync(ct).ConfigureAwait(false);
                            await SqliteConnectionFactory.ConfigureBackupDestinationAsync(destConn, ct).ConfigureAwait(false);
                            ct.ThrowIfCancellationRequested();
                            sourceConn.BackupDatabase(destConn);
                        }
                        File.Move(preStagePath, preRestorePath, overwrite: true);
                        DeleteSidecarsBestEffort(preStagePath);
                        createdPreRestorePath = preRestorePath;
                    }
                    else
                    {
                        File.Copy(dbPath, preRestorePath, overwrite: true);
                        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
                        {
                            if (File.Exists(dbPath + suffix))
                                File.Copy(dbPath + suffix, preRestorePath + suffix, overwrite: true);
                        }
                        createdPreRestorePath = preRestorePath;
                    }
                }
                catch
                {
                    try { if (File.Exists(preStagePath)) File.Delete(preStagePath); } catch { /* ignore */ }
                    DeleteSidecarsBestEffort(preStagePath);
                    throw;
                }
            }

            // 2. Stage and verify the candidate backup on the same volume as dbPath for atomic swap.
            var stagedPath = Path.Combine(dbDir, $"{Path.GetFileName(dbPath)}.restore-stage-{Guid.NewGuid():N}.tmp");
            var rollbackPath = Path.Combine(dbDir, $"{Path.GetFileName(dbPath)}.restore-prev-{Guid.NewGuid():N}.tmp");

            try
            {
                // Stage via SQLite online BackupDatabase so any uncheckpointed external -wal frames are folded cleanly.
                await using (var backupSrcConn = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = backupFilePath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false
                }.ToString()))
                {
                    await backupSrcConn.OpenAsync(ct).ConfigureAwait(false);
                    var stageDestBuilder = new SqliteConnectionStringBuilder
                    {
                        DataSource = stagedPath,
                        Mode = SqliteOpenMode.ReadWriteCreate,
                        Pooling = false
                    };
                    await using var stageDestConn = new SqliteConnection(stageDestBuilder.ToString());
                    await stageDestConn.OpenAsync(ct).ConfigureAwait(false);
                    await SqliteConnectionFactory.ConfigureBackupDestinationAsync(stageDestConn, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    backupSrcConn.BackupDatabase(stageDestConn);
                }

                if (!await IsSqliteFileHealthyAsync(stagedPath, ct).ConfigureAwait(false))
                {
                    if (createdPreRestorePath is not null && File.Exists(createdPreRestorePath))
                    {
                        try { File.Delete(createdPreRestorePath); DeleteSidecarsBestEffort(createdPreRestorePath); } catch { /* ignore */ }
                    }
                    return false;
                }

                if (File.Exists(dbPath))
                {
                    try
                    {
                        await using var checkpointConn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
                        await using var checkpointCmd = checkpointConn.CreateCommand();
                        checkpointCmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                        await checkpointCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Live DB may be corrupt or locked; proceed with pool clear and sidecar cleanup.
                    }
                }

                SqliteConnection.ClearAllPools();

                DeleteSidecarsBestEffort(stagedPath);
                DeleteSidecarsStrict(dbPath);

                var replacedExisting = File.Exists(dbPath);
                if (replacedExisting)
                {
                    File.Replace(stagedPath, dbPath, rollbackPath, ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(stagedPath, dbPath);
                }

                try
                {
                    await _connectionFactory.ConfigureDatabaseWalAsync(ct).ConfigureAwait(false);
                    await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
                    await DatabaseMigrator.MigrateAsync(conn, ct).ConfigureAwait(false);
                    RecoveryNotice = null;

                    if (File.Exists(rollbackPath))
                    {
                        try { File.Delete(rollbackPath); } catch { /* best-effort cleanup */ }
                    }
                    DeleteSidecarsBestEffort(rollbackPath);
                    PruneOldBackups(_connectionFactory.BackupDirectory, "mindtrack-pre-restore-*.db", keepCount: 5);
                    return true;
                }
                catch
                {
                    SqliteConnection.ClearAllPools();
                    if (replacedExisting && File.Exists(rollbackPath))
                    {
                        try
                        {
                            File.Move(rollbackPath, dbPath, overwrite: true);
                            DeleteSidecarsBestEffort(dbPath);
                            DeleteSidecarsBestEffort(rollbackPath);
                        }
                        catch (Exception rbEx)
                        {
                            MindTrackLogger.Error("Database", "RestoreRollback", "Failed rolling back live DB after restore failure.", rbEx);
                        }
                    }
                    throw;
                }
            }
            finally
            {
                try { if (File.Exists(stagedPath)) File.Delete(stagedPath); } catch { /* ignore */ }
                DeleteSidecarsBestEffort(stagedPath);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task<long> GetDatabaseSizeBytesAsync(CancellationToken ct = default)
    {
        var path = _connectionFactory.DatabasePath;
        if (!File.Exists(path))
            return Task.FromResult(0L);

        var total = new FileInfo(path).Length;
        var walPath = path + "-wal";
        if (File.Exists(walPath))
            total += new FileInfo(walPath).Length;

        return Task.FromResult(total);
    }

    private static AppRecord ReadAppRecord(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        ExecutableName = reader.GetString(1),
        DisplayName = reader.GetString(2),
        ExecutablePath = reader.IsDBNull(3) ? null : reader.GetString(3),
        IdentityKey = reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
        Category = (AppCategory)reader.GetInt32(5),
        IsCategoryUserAssigned = reader.GetInt32(6) == 1,
        IsExcluded = reader.GetInt32(7) == 1,
        FirstSeenUtc = DateTimeOffset.Parse(reader.GetString(8), CultureInfo.InvariantCulture),
        LastSeenUtc = DateTimeOffset.Parse(reader.GetString(9), CultureInfo.InvariantCulture)
    };
}
