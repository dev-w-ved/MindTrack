using System.Globalization;
using Microsoft.Data.Sqlite;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Data.Database;
using MindTrack.Data.Migrations;

namespace MindTrack.Data.Repositories;

public sealed class SqliteUsageRepository : IUsageRepository
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public SqliteUsageRepository(SqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await DatabaseMigrator.MigrateAsync(conn, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<AppRecord> UpsertApplicationAsync(
        string executableName,
        string displayName,
        string? executablePath,
        AppCategory defaultCategory,
        DateTimeOffset seenUtc,
        CancellationToken ct = default)
    {
        var normalizedExe = executableName.Trim().ToLowerInvariant();
        var seenIso = seenUtc.ToUniversalTime().ToString("O");

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Applications (
                    ExecutableName, DisplayName, ExecutablePath, Category,
                    IsCategoryUserAssigned, IsExcluded, FirstSeenUtc, LastSeenUtc
                )
                VALUES ($exe, $display, $path, $cat, 0, 0, $seen, $seen)
                ON CONFLICT(ExecutableName) DO UPDATE SET
                    DisplayName = CASE
                        WHEN length(trim(Applications.DisplayName)) = 0 THEN excluded.DisplayName
                        ELSE Applications.DisplayName
                    END,
                    ExecutablePath = COALESCE(excluded.ExecutablePath, Applications.ExecutablePath),
                    Category = CASE
                        WHEN Applications.IsCategoryUserAssigned = 1 THEN Applications.Category
                        ELSE excluded.Category
                    END,
                    LastSeenUtc = excluded.LastSeenUtc
                RETURNING Id, ExecutableName, DisplayName, ExecutablePath, Category,
                          IsCategoryUserAssigned, IsExcluded, FirstSeenUtc, LastSeenUtc;
                """;
            cmd.Parameters.AddWithValue("$exe", normalizedExe);
            cmd.Parameters.AddWithValue("$display", displayName);
            cmd.Parameters.AddWithValue("$path", (object?)executablePath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$cat", (int)defaultCategory);
            cmd.Parameters.AddWithValue("$seen", seenIso);

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                throw new InvalidOperationException($"Failed to upsert application '{normalizedExe}'.");

            return ReadAppRecord(reader);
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
            SELECT Id, ExecutableName, DisplayName, ExecutablePath, Category,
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
            await using var transaction = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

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
                        ActiveSeconds = MAX(UsageSessions.ActiveSeconds, excluded.ActiveSeconds),
                        IdleSeconds = MAX(UsageSessions.IdleSeconds, excluded.IdleSeconds),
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

                foreach (var session in sessions)
                {
                    var active = Math.Max(0, session.ActiveSeconds);
                    var idle = Math.Max(0, session.IdleSeconds);
                    if (active == 0 && idle == 0)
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
                await transaction.RollbackAsync(ct).ConfigureAwait(false);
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

        return new FocusSummarySnapshot(completed, totalSeconds, streak, 5400);
    }

    public async Task<string> CreateDatabaseBackupAsync(string destinationDirectory, CancellationToken ct = default)
    {
        Directory.CreateDirectory(destinationDirectory);
        var fileName = $"mindtrack-backup-{DateTime.Now:yyyyMMdd-HHmmss}.db";
        var destPath = Path.Combine(destinationDirectory, fileName);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var sourceConn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            var destBuilder = new SqliteConnectionStringBuilder
            {
                DataSource = destPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            };
            await using var destConn = new SqliteConnection(destBuilder.ToString());
            await destConn.OpenAsync(ct).ConfigureAwait(false);
            sourceConn.BackupDatabase(destConn);
        }
        finally
        {
            _writeLock.Release();
        }

        // Retain at most 7 most recent backups automatically.
        var existingBackups = new DirectoryInfo(destinationDirectory)
            .GetFiles("mindtrack-backup-*.db")
            .OrderByDescending(f => f.CreationTimeUtc)
            .Skip(7);

        foreach (var oldBackup in existingBackups)
        {
            try { oldBackup.Delete(); } catch { /* ignore best-effort cleanup */ }
        }

        return destPath;
    }

    public async Task PurgeHistoryOlderThanAsync(DateOnly cutoffDate, CancellationToken ct = default)
    {
        var cutoffStr = cutoffDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var transaction = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            try
            {
                await using (var cmd1 = conn.CreateCommand())
                {
                    cmd1.Transaction = transaction;
                    cmd1.CommandText = "DELETE FROM UsageSessions WHERE LocalDate < $cutoff;";
                    cmd1.Parameters.AddWithValue("$cutoff", cutoffStr);
                    await cmd1.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await using (var cmd2 = conn.CreateCommand())
                {
                    cmd2.Transaction = transaction;
                    cmd2.CommandText = "DELETE FROM DailyUsage WHERE LocalDate < $cutoff;";
                    cmd2.Parameters.AddWithValue("$cutoff", cutoffStr);
                    await cmd2.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await using (var cmd3 = conn.CreateCommand())
                {
                    cmd3.Transaction = transaction;
                    cmd3.CommandText = "DELETE FROM WebsiteSessions WHERE LocalDate < $cutoff;";
                    cmd3.Parameters.AddWithValue("$cutoff", cutoffStr);
                    await cmd3.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await using (var cmd4 = conn.CreateCommand())
                {
                    cmd4.Transaction = transaction;
                    cmd4.CommandText = "DELETE FROM DailyWebsiteUsage WHERE LocalDate < $cutoff;";
                    cmd4.Parameters.AddWithValue("$cutoff", cutoffStr);
                    await cmd4.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(ct).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task DeleteAllUsageHistoryAsync(CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var transaction = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = """
                    DELETE FROM UsageSessions;
                    DELETE FROM DailyUsage;
                    DELETE FROM FocusSessions;
                    DELETE FROM WebsiteSessions;
                    DELETE FROM DailyWebsiteUsage;
                    """;
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(ct).ConfigureAwait(false);
                throw;
            }

            await using var vacuumCmd = conn.CreateCommand();
            vacuumCmd.CommandText = "VACUUM;";
            await vacuumCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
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
        Category = (AppCategory)reader.GetInt32(4),
        IsCategoryUserAssigned = reader.GetInt32(5) == 1,
        IsExcluded = reader.GetInt32(6) == 1,
        FirstSeenUtc = DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture),
        LastSeenUtc = DateTimeOffset.Parse(reader.GetString(8), CultureInfo.InvariantCulture)
    };
}
