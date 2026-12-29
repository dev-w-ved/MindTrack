using System.Globalization;
using Microsoft.Data.Sqlite;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;
using MindTrack.Data.Database;

namespace MindTrack.Data.Repositories;

public sealed class SqliteWebsiteRepository : IWebsiteRepository
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SemaphoreSlim _writeLock;

    public SqliteWebsiteRepository(SqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
        _writeLock = connectionFactory.DatabaseWriteGate;
    }

    public async Task<WebsiteRecord> UpsertWebsiteAsync(
        string domain,
        AppCategory defaultCategory,
        DateTimeOffset seenUtc,
        CancellationToken ct = default)
    {
        var normalized = domain.Trim().ToLowerInvariant();
        var seenIso = seenUtc.ToUniversalTime().ToString("O");

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Websites (
                    Domain, Category, IsCategoryUserAssigned, IsExcluded, FirstSeenUtc, LastSeenUtc
                )
                VALUES ($domain, $cat, 0, 0, $seen, $seen)
                ON CONFLICT(Domain) DO UPDATE SET
                    Category = CASE
                        WHEN Websites.IsCategoryUserAssigned = 1 THEN Websites.Category
                        ELSE excluded.Category
                    END,
                    LastSeenUtc = CASE
                        WHEN excluded.LastSeenUtc > Websites.LastSeenUtc THEN excluded.LastSeenUtc
                        ELSE Websites.LastSeenUtc
                    END
                RETURNING Id, Domain, Category, IsCategoryUserAssigned, IsExcluded, FirstSeenUtc, LastSeenUtc;
                """;
            cmd.Parameters.AddWithValue("$domain", normalized);
            cmd.Parameters.AddWithValue("$cat", (int)defaultCategory);
            cmd.Parameters.AddWithValue("$seen", seenIso);

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                throw new InvalidOperationException($"Failed to upsert website '{normalized}'.");

            return ReadWebsiteRecord(reader);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task UpdateWebsiteCategoryAsync(long websiteId, AppCategory category, bool userAssigned, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE Websites
                SET Category = $cat,
                    IsCategoryUserAssigned = $userAssigned
                WHERE Id = $id;
                """;
            cmd.Parameters.AddWithValue("$cat", (int)category);
            cmd.Parameters.AddWithValue("$userAssigned", userAssigned ? 1 : 0);
            cmd.Parameters.AddWithValue("$id", websiteId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task UpdateWebsiteExclusionAsync(long websiteId, bool isExcluded, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE Websites SET IsExcluded = $excluded WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$excluded", isExcluded ? 1 : 0);
            cmd.Parameters.AddWithValue("$id", websiteId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<WebsiteRecord>> GetAllWebsitesAsync(CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Domain, Category, IsCategoryUserAssigned, IsExcluded, FirstSeenUtc, LastSeenUtc
            FROM Websites
            ORDER BY LastSeenUtc DESC;
            """;

        var list = new List<WebsiteRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(ReadWebsiteRecord(reader));
        }
        return list;
    }

    public async Task RecordWebsiteActivityAsync(
        long websiteId,
        string localDate,
        int localHour,
        int activeSeconds,
        int visitDelta,
        DateTimeOffset observedUtc,
        CancellationToken ct = default)
    {
        var safeActive = Math.Max(0, activeSeconds);
        var safeVisits = Math.Max(0, visitDelta);
        if (safeActive == 0 && safeVisits == 0)
            return;

        var safeHour = Math.Clamp(localHour, 0, 23);
        var observedIso = observedUtc.ToUniversalTime().ToString("O");

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var transaction = SqliteConnectionFactory.BeginImmediateTransaction(conn);
            try
            {
                await using (var sessionCmd = conn.CreateCommand())
                {
                    sessionCmd.Transaction = transaction;
                    sessionCmd.CommandText = """
                        INSERT INTO WebsiteSessions (
                            WebsiteId, LocalDate, LocalHour, ActiveSeconds, VisitCount, LastUpdatedUtc
                        )
                        VALUES ($siteId, $date, $hour, $sec, $visits, $obs)
                        ON CONFLICT(WebsiteId, LocalDate, LocalHour) DO UPDATE SET
                            ActiveSeconds = WebsiteSessions.ActiveSeconds + excluded.ActiveSeconds,
                            VisitCount = WebsiteSessions.VisitCount + excluded.VisitCount,
                            LastUpdatedUtc = excluded.LastUpdatedUtc;
                        """;
                    sessionCmd.Parameters.AddWithValue("$siteId", websiteId);
                    sessionCmd.Parameters.AddWithValue("$date", localDate);
                    sessionCmd.Parameters.AddWithValue("$hour", safeHour);
                    sessionCmd.Parameters.AddWithValue("$sec", safeActive);
                    sessionCmd.Parameters.AddWithValue("$visits", safeVisits);
                    sessionCmd.Parameters.AddWithValue("$obs", observedIso);
                    await sessionCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await using (var dailyCmd = conn.CreateCommand())
                {
                    dailyCmd.Transaction = transaction;
                    dailyCmd.CommandText = """
                        INSERT INTO DailyWebsiteUsage (
                            LocalDate, WebsiteId, TotalActiveSeconds, VisitCount, LastUsedUtc
                        )
                        SELECT
                            $date,
                            $siteId,
                            COALESCE(SUM(ActiveSeconds), 0),
                            COALESCE(SUM(VisitCount), 0),
                            COALESCE(MAX(LastUpdatedUtc), $obs)
                        FROM WebsiteSessions
                        WHERE LocalDate = $date AND WebsiteId = $siteId
                        ON CONFLICT(LocalDate, WebsiteId) DO UPDATE SET
                            TotalActiveSeconds = excluded.TotalActiveSeconds,
                            VisitCount = excluded.VisitCount,
                            LastUsedUtc = excluded.LastUsedUtc;
                        """;
                    dailyCmd.Parameters.AddWithValue("$date", localDate);
                    dailyCmd.Parameters.AddWithValue("$siteId", websiteId);
                    dailyCmd.Parameters.AddWithValue("$obs", observedIso);
                    await dailyCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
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

    public async Task<IReadOnlyList<DailyWebsiteSummary>> GetDailyWebsiteUsageAsync(DateOnly date, CancellationToken ct = default)
    {
        return await GetWebsiteUsageRangeAsync(date, date, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DailyWebsiteSummary>> GetWebsiteUsageRangeAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                d.LocalDate,
                d.WebsiteId,
                w.Domain,
                w.Category,
                d.TotalActiveSeconds,
                d.VisitCount,
                d.LastUsedUtc
            FROM DailyWebsiteUsage d
            INNER JOIN Websites w ON w.Id = d.WebsiteId
            WHERE d.LocalDate >= $fromDate AND d.LocalDate <= $toDate
              AND w.IsExcluded = 0
            ORDER BY d.TotalActiveSeconds DESC;
            """;
        cmd.Parameters.AddWithValue("$fromDate", fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$toDate", toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        var list = new List<DailyWebsiteSummary>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new DailyWebsiteSummary
            {
                LocalDate = reader.GetString(0),
                WebsiteId = reader.GetInt64(1),
                Domain = reader.GetString(2),
                Category = (AppCategory)reader.GetInt32(3),
                TotalActiveSeconds = reader.GetInt64(4),
                VisitCount = reader.GetInt32(5),
                LastUsedUtc = DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture)
            });
        }
        return list;
    }

    public async Task<IReadOnlyDictionary<string, long>> GetTodayActiveSecondsByDomainAsync(DateOnly date, CancellationToken ct = default)
    {
        var rows = await GetDailyWebsiteUsageAsync(date, ct).ConfigureAwait(false);
        var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows)
        {
            map[r.Domain] = map.GetValueOrDefault(r.Domain) + r.TotalActiveSeconds;
        }
        return map;
    }

    public Task ClearWebsiteHistoryAsync(CancellationToken ct = default) =>
        ClearWebsiteHistoryAsync(deleteBackups: false, ct);

    public async Task ClearWebsiteHistoryAsync(bool deleteBackups, CancellationToken ct = default)
    {
        var result = await ClearWebsiteHistoryWithResultAsync(deleteBackups, ct).ConfigureAwait(false);
        if (!result.Success && !string.IsNullOrWhiteSpace(result.ErrorMessage))
        {
            throw new InvalidOperationException(result.ErrorMessage);
        }
    }

    public async Task<DeleteHistoryResult> ClearWebsiteHistoryWithResultAsync(bool deleteBackups, CancellationToken ct = default)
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
                cmd.CommandText = """
                    DELETE FROM WebsiteSessions;
                    DELETE FROM DailyWebsiteUsage;
                    DELETE FROM Websites;
                    """;
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }

            await using var walCmd = conn.CreateCommand();
            walCmd.CommandText = """
                PRAGMA wal_checkpoint(TRUNCATE);
                VACUUM;
                PRAGMA wal_checkpoint(TRUNCATE);
                """;
            await walCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await conn.CloseAsync().ConfigureAwait(false);
            SqliteConnection.ClearAllPools();

            if (deleteBackups && Directory.Exists(_connectionFactory.BackupDirectory))
            {
                foreach (var pattern in new[] { "mindtrack-backup-*.db*", "mindtrack-pre-restore-*.db*", ".mindtrack-backup-*.tmp*", "mindtrack-pre-restore-*.tmp*" })
                {
                    foreach (var backupFile in Directory.GetFiles(_connectionFactory.BackupDirectory, pattern))
                    {
                        try
                        {
                            File.Delete(backupFile);
                            deletedCount++;
                        }
                        catch (Exception ex)
                        {
                            MindTrackLogger.Warning("Database", "ClearWebsiteBackups", $"Failed removing backup '{Path.GetFileName(backupFile)}'.", ex);
                            failures.Add(new BackupDeletionFailure(backupFile, ex.Message));
                        }
                    }
                }
            }

            return new DeleteHistoryResult(failures.Count == 0, deletedCount, failures);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static WebsiteRecord ReadWebsiteRecord(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        Domain = reader.GetString(1),
        Category = (AppCategory)reader.GetInt32(2),
        IsCategoryUserAssigned = reader.GetInt32(3) == 1,
        IsExcluded = reader.GetInt32(4) == 1,
        FirstSeenUtc = DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture),
        LastSeenUtc = DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture)
    };
}
