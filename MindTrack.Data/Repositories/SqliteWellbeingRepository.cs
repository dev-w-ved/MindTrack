using System.Globalization;
using Microsoft.Data.Sqlite;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Data.Database;

namespace MindTrack.Data.Repositories;

public sealed class SqliteWellbeingRepository : IFocusRepository, ILimitsRepository, IBreaksRepository, IWellbeingDataRepository
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SemaphoreSlim _writeLock;

    public SqliteWellbeingRepository(SqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
        _writeLock = connectionFactory.DatabaseWriteGate;
    }

    public async Task<long> SaveFocusSessionAsync(FocusSessionRecord session, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO FocusSessions (
                    LocalDate, StartUtc, EndUtc, PlannedSeconds, CompletedSeconds,
                    Objective, Status, Mode, BlockedAttempts
                )
                VALUES (
                    $localDate, $startUtc, $endUtc, $planned, $completed,
                    $objective, $status, $mode, $blocked
                )
                RETURNING Id;
                """;
            cmd.Parameters.AddWithValue("$localDate", session.LocalDate);
            cmd.Parameters.AddWithValue("$startUtc", session.StartUtc.ToUniversalTime().ToString("O"));
            cmd.Parameters.AddWithValue("$endUtc", session.EndUtc.HasValue ? session.EndUtc.Value.ToUniversalTime().ToString("O") : DBNull.Value);
            cmd.Parameters.AddWithValue("$planned", Math.Max(0, session.PlannedSeconds));
            cmd.Parameters.AddWithValue("$completed", Math.Max(0, session.CompletedSeconds));
            cmd.Parameters.AddWithValue("$objective", session.Objective ?? string.Empty);
            cmd.Parameters.AddWithValue("$status", (int)session.Status);
            cmd.Parameters.AddWithValue("$mode", (int)session.Mode);
            cmd.Parameters.AddWithValue("$blocked", Math.Max(0, session.BlockedAttempts));

            var idObj = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return idObj is long id ? id : Convert.ToInt64(idObj, CultureInfo.InvariantCulture);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task UpdateFocusSessionAsync(FocusSessionRecord session, CancellationToken ct = default)
    {
        if (session.Id <= 0)
            return;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE FocusSessions
                SET EndUtc = $endUtc,
                    CompletedSeconds = $completed,
                    Status = $status,
                    BlockedAttempts = $blocked
                WHERE Id = $id;
                """;
            cmd.Parameters.AddWithValue("$endUtc", session.EndUtc.HasValue ? session.EndUtc.Value.ToUniversalTime().ToString("O") : DBNull.Value);
            cmd.Parameters.AddWithValue("$completed", Math.Max(0, session.CompletedSeconds));
            cmd.Parameters.AddWithValue("$status", (int)session.Status);
            cmd.Parameters.AddWithValue("$blocked", Math.Max(0, session.BlockedAttempts));
            cmd.Parameters.AddWithValue("$id", session.Id);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task DeleteFocusSessionAsync(long sessionId, CancellationToken ct = default)
    {
        if (sessionId <= 0)
            return;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM FocusSessions WHERE Id = $id AND Status = 0;";
            cmd.Parameters.AddWithValue("$id", sessionId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<int> RecoverInterruptedFocusSessionsAsync(CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var pruneCmd = conn.CreateCommand();
            pruneCmd.CommandText = """
                DELETE FROM FocusSessions
                WHERE Status = $activeStatus AND CompletedSeconds < 10;
                """;
            pruneCmd.Parameters.AddWithValue("$activeStatus", (int)FocusSessionStatus.Active);
            await pruneCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE FocusSessions
                SET Status = $cancelledStatus,
                    EndUtc = COALESCE(EndUtc, StartUtc)
                WHERE Status = $activeStatus;
                """;
            cmd.Parameters.AddWithValue("$cancelledStatus", (int)FocusSessionStatus.Cancelled);
            cmd.Parameters.AddWithValue("$activeStatus", (int)FocusSessionStatus.Active);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<FocusSessionRecord>> GetRecentFocusSessionsAsync(int count = 20, CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, LocalDate, StartUtc, EndUtc, PlannedSeconds, CompletedSeconds,
                   Objective, Status, Mode, BlockedAttempts
            FROM FocusSessions
            ORDER BY StartUtc DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(count, 1, 200));

        var list = new List<FocusSessionRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new FocusSessionRecord
            {
                Id = reader.GetInt64(0),
                LocalDate = reader.GetString(1),
                StartUtc = DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
                EndUtc = reader.IsDBNull(3) ? null : DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture),
                PlannedSeconds = reader.GetInt32(4),
                CompletedSeconds = reader.GetInt32(5),
                Objective = reader.IsDBNull(6) ? string.Empty : reader.GetString(6),
                Status = (FocusSessionStatus)reader.GetInt32(7),
                Mode = (FocusEnforcementMode)reader.GetInt32(8),
                BlockedAttempts = reader.GetInt32(9)
            });
        }

        return list;
    }

    public async Task<int> GetFocusStreakDaysAsync(DateOnly today, CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT DISTINCT LocalDate
            FROM FocusSessions
            WHERE Status = 1 AND LocalDate <= $today
            ORDER BY LocalDate DESC
            LIMIT 120;
            """;
        cmd.Parameters.AddWithValue("$today", today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        var dates = new HashSet<DateOnly>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (DateOnly.TryParseExact(reader.GetString(0), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                dates.Add(d);
        }

        var streak = 0;
        var cursor = dates.Contains(today) ? today : today.AddDays(-1);
        while (dates.Contains(cursor))
        {
            streak++;
            cursor = cursor.AddDays(-1);
        }

        return streak;
    }

    public async Task<IReadOnlyList<UsageLimitRule>> GetAllLimitsAsync(CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, TargetType, TargetKey, DisplayName, DailyLimitMinutes, IsEnabled,
                   ExtraMinutesToday, LastResetLocalDate, WarningStateToday, CreatedUtc
            FROM UsageLimits
            ORDER BY TargetType ASC, DisplayName ASC;
            """;

        var list = new List<UsageLimitRule>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(ReadLimitRule(reader));
        }
        return list;
    }

    public async Task<UsageLimitRule> UpsertLimitAsync(UsageLimitRule rule, CancellationToken ct = default)
    {
        var normalizedKey = rule.TargetKey.Trim().ToLowerInvariant();
        var today = string.IsNullOrWhiteSpace(rule.LastResetLocalDate)
            ? DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : rule.LastResetLocalDate;
        var createdIso = (rule.CreatedUtc == default ? DateTimeOffset.UtcNow : rule.CreatedUtc).ToUniversalTime().ToString("O");

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO UsageLimits (
                    TargetType, TargetKey, DisplayName, DailyLimitMinutes, IsEnabled,
                    ExtraMinutesToday, LastResetLocalDate, WarningStateToday, CreatedUtc
                )
                VALUES (
                    $type, $key, $display, $limitMin, $enabled,
                    $extra, $resetDate, $warnState, $createdUtc
                )
                ON CONFLICT(TargetType, TargetKey) DO UPDATE SET
                    DisplayName = excluded.DisplayName,
                    DailyLimitMinutes = excluded.DailyLimitMinutes,
                    IsEnabled = excluded.IsEnabled,
                    WarningStateToday = CASE
                        WHEN excluded.DailyLimitMinutes > UsageLimits.DailyLimitMinutes THEN 0
                        ELSE UsageLimits.WarningStateToday
                    END
                RETURNING Id, TargetType, TargetKey, DisplayName, DailyLimitMinutes, IsEnabled,
                          ExtraMinutesToday, LastResetLocalDate, WarningStateToday, CreatedUtc;
                """;
            cmd.Parameters.AddWithValue("$type", (int)rule.TargetType);
            cmd.Parameters.AddWithValue("$key", normalizedKey);
            cmd.Parameters.AddWithValue("$display", rule.DisplayName.Trim());
            cmd.Parameters.AddWithValue("$limitMin", Math.Clamp(rule.DailyLimitMinutes, 1, 1440));
            cmd.Parameters.AddWithValue("$enabled", rule.IsEnabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$extra", Math.Max(0, rule.ExtraMinutesToday));
            cmd.Parameters.AddWithValue("$resetDate", today);
            cmd.Parameters.AddWithValue("$warnState", (int)rule.WarningStateToday);
            cmd.Parameters.AddWithValue("$createdUtc", createdIso);

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                throw new InvalidOperationException("Failed to upsert usage limit.");

            return ReadLimitRule(reader);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task DeleteLimitAsync(long limitId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM UsageLimits WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", limitId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task UpdateLimitStateAsync(
        long limitId,
        string resetDate,
        int extraMinutesToday,
        LimitWarningState warningState,
        CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE UsageLimits
                SET LastResetLocalDate = $resetDate,
                    ExtraMinutesToday = $extra,
                    WarningStateToday = $warn
                WHERE Id = $id;
                """;
            cmd.Parameters.AddWithValue("$resetDate", resetDate);
            cmd.Parameters.AddWithValue("$extra", Math.Max(0, extraMinutesToday));
            cmd.Parameters.AddWithValue("$warn", (int)warningState);
            cmd.Parameters.AddWithValue("$id", limitId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task ResetDailyStatesIfNeededAsync(string todayLocalDate, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE UsageLimits
                SET ExtraMinutesToday = 0,
                    WarningStateToday = 0,
                    LastResetLocalDate = $today
                WHERE LastResetLocalDate <> $today;
                """;
            cmd.Parameters.AddWithValue("$today", todayLocalDate);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<BreakRule>> GetAllBreakRulesAsync(CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Kind, Title, Message, IntervalMinutes, BreakDurationSeconds, IsEnabled
            FROM BreakRules
            ORDER BY Id ASC;
            """;

        var list = new List<BreakRule>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new BreakRule
            {
                Id = reader.GetInt64(0),
                Kind = (BreakKind)reader.GetInt32(1),
                Title = reader.GetString(2),
                Message = reader.GetString(3),
                IntervalMinutes = reader.GetInt32(4),
                BreakDurationSeconds = reader.GetInt32(5),
                IsEnabled = reader.GetInt32(6) == 1
            });
        }

        return list;
    }

    public async Task<BreakRule> UpsertBreakRuleAsync(BreakRule rule, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();

            if (rule.Id > 0)
            {
                cmd.CommandText = """
                    UPDATE BreakRules
                    SET Kind = $kind,
                        Title = $title,
                        Message = $msg,
                        IntervalMinutes = $interval,
                        BreakDurationSeconds = $duration,
                        IsEnabled = $enabled
                    WHERE Id = $id
                    RETURNING Id, Kind, Title, Message, IntervalMinutes, BreakDurationSeconds, IsEnabled;
                    """;
                cmd.Parameters.AddWithValue("$id", rule.Id);
            }
            else
            {
                cmd.CommandText = """
                    INSERT INTO BreakRules (Kind, Title, Message, IntervalMinutes, BreakDurationSeconds, IsEnabled)
                    VALUES ($kind, $title, $msg, $interval, $duration, $enabled)
                    RETURNING Id, Kind, Title, Message, IntervalMinutes, BreakDurationSeconds, IsEnabled;
                    """;
            }

            cmd.Parameters.AddWithValue("$kind", (int)rule.Kind);
            cmd.Parameters.AddWithValue("$title", rule.Title.Trim());
            cmd.Parameters.AddWithValue("$msg", rule.Message.Trim());
            cmd.Parameters.AddWithValue("$interval", Math.Clamp(rule.IntervalMinutes, 1, 480));
            cmd.Parameters.AddWithValue("$duration", Math.Clamp(rule.BreakDurationSeconds, 5, 3600));
            cmd.Parameters.AddWithValue("$enabled", rule.IsEnabled ? 1 : 0);

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                throw new InvalidOperationException("Failed to upsert break rule.");

            return new BreakRule
            {
                Id = reader.GetInt64(0),
                Kind = (BreakKind)reader.GetInt32(1),
                Title = reader.GetString(2),
                Message = reader.GetString(3),
                IntervalMinutes = reader.GetInt32(4),
                BreakDurationSeconds = reader.GetInt32(5),
                IsEnabled = reader.GetInt32(6) == 1
            };
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task DeleteBreakRuleAsync(long ruleId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM BreakRules WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", ruleId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task RecordBreakActionAsync(BreakHistoryRecord record, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO BreakHistory (
                    RuleId, BreakKind, Title, LocalDate, TriggeredUtc, ActionTaken, DurationSeconds
                )
                VALUES ($ruleId, $kind, $title, $localDate, $triggered, $action, $duration);
                """;
            cmd.Parameters.AddWithValue("$ruleId", record.RuleId.HasValue ? record.RuleId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$kind", (int)record.BreakKind);
            cmd.Parameters.AddWithValue("$title", record.Title);
            cmd.Parameters.AddWithValue("$localDate", record.LocalDate);
            cmd.Parameters.AddWithValue("$triggered", record.TriggeredUtc.ToUniversalTime().ToString("O"));
            cmd.Parameters.AddWithValue("$action", (int)record.ActionTaken);
            cmd.Parameters.AddWithValue("$duration", Math.Max(0, record.DurationSeconds));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<BreakHistoryRecord>> GetRecentBreakHistoryAsync(int count = 30, CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, RuleId, BreakKind, Title, LocalDate, TriggeredUtc, ActionTaken, DurationSeconds
            FROM BreakHistory
            ORDER BY TriggeredUtc DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(count, 1, 200));

        var list = new List<BreakHistoryRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new BreakHistoryRecord
            {
                Id = reader.GetInt64(0),
                RuleId = reader.IsDBNull(1) ? null : reader.GetInt64(1),
                BreakKind = (BreakKind)reader.GetInt32(2),
                Title = reader.GetString(3),
                LocalDate = reader.GetString(4),
                TriggeredUtc = DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture),
                ActionTaken = (BreakActionTaken)reader.GetInt32(6),
                DurationSeconds = reader.GetInt32(7)
            });
        }

        return list;
    }

    public async Task SaveDailyWellbeingScoreAsync(WellbeingScoreRecord score, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO DailyWellbeingScores (
                    LocalDate, Score, GoalAdherencePoints, ProductivityPoints,
                    FocusPoints, BreakPoints, RoutinePoints, Explanation, ComputedUtc
                )
                VALUES (
                    $date, $score, $goalPts, $prodPts,
                    $focusPts, $breakPts, $routinePts, $expl, $computed
                )
                ON CONFLICT(LocalDate) DO UPDATE SET
                    Score = excluded.Score,
                    GoalAdherencePoints = excluded.GoalAdherencePoints,
                    ProductivityPoints = excluded.ProductivityPoints,
                    FocusPoints = excluded.FocusPoints,
                    BreakPoints = excluded.BreakPoints,
                    RoutinePoints = excluded.RoutinePoints,
                    Explanation = excluded.Explanation,
                    ComputedUtc = excluded.ComputedUtc;
                """;
            cmd.Parameters.AddWithValue("$date", score.LocalDate);
            cmd.Parameters.AddWithValue("$score", Math.Clamp(score.Score, 0, 100));
            cmd.Parameters.AddWithValue("$goalPts", score.GoalAdherencePoints);
            cmd.Parameters.AddWithValue("$prodPts", score.ProductivityPoints);
            cmd.Parameters.AddWithValue("$focusPts", score.FocusPoints);
            cmd.Parameters.AddWithValue("$breakPts", score.BreakPoints);
            cmd.Parameters.AddWithValue("$routinePts", score.RoutinePoints);
            cmd.Parameters.AddWithValue("$expl", score.Explanation ?? string.Empty);
            cmd.Parameters.AddWithValue("$computed", score.ComputedUtc.ToUniversalTime().ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<WellbeingScoreRecord>> GetWellbeingScoreHistoryAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT LocalDate, Score, GoalAdherencePoints, ProductivityPoints,
                   FocusPoints, BreakPoints, RoutinePoints, Explanation, ComputedUtc
            FROM DailyWellbeingScores
            WHERE LocalDate >= $from AND LocalDate <= $to
            ORDER BY LocalDate ASC;
            """;
        cmd.Parameters.AddWithValue("$from", fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$to", toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        var list = new List<WellbeingScoreRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new WellbeingScoreRecord
            {
                LocalDate = reader.GetString(0),
                Score = reader.GetInt32(1),
                GoalAdherencePoints = reader.GetInt32(2),
                ProductivityPoints = reader.GetInt32(3),
                FocusPoints = reader.GetInt32(4),
                BreakPoints = reader.GetInt32(5),
                RoutinePoints = reader.GetInt32(6),
                Explanation = reader.GetString(7),
                ComputedUtc = DateTimeOffset.Parse(reader.GetString(8), CultureInfo.InvariantCulture)
            });
        }
        return list;
    }

    public async Task<IReadOnlyList<AchievementRecord>> GetAllAchievementsAsync(CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Key, Title, Description, UnlockedUtc, ProgressCurrent, ProgressTarget
            FROM Achievements
            ORDER BY UnlockedUtc IS NULL, UnlockedUtc DESC, ProgressTarget ASC;
            """;

        var list = new List<AchievementRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new AchievementRecord
            {
                Key = reader.GetString(0),
                Title = reader.GetString(1),
                Description = reader.GetString(2),
                UnlockedUtc = reader.IsDBNull(3) ? null : DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture),
                ProgressCurrent = reader.GetInt32(4),
                ProgressTarget = reader.GetInt32(5)
            });
        }
        return list;
    }

    public async Task UpsertAchievementAsync(AchievementRecord achievement, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Achievements (Key, Title, Description, UnlockedUtc, ProgressCurrent, ProgressTarget)
                VALUES ($key, $title, $desc, $unlocked, $cur, $target)
                ON CONFLICT(Key) DO UPDATE SET
                    UnlockedUtc = COALESCE(Achievements.UnlockedUtc, excluded.UnlockedUtc),
                    ProgressCurrent = excluded.ProgressCurrent,
                    ProgressTarget = excluded.ProgressTarget;
                """;
            cmd.Parameters.AddWithValue("$key", achievement.Key);
            cmd.Parameters.AddWithValue("$title", achievement.Title);
            cmd.Parameters.AddWithValue("$desc", achievement.Description);
            cmd.Parameters.AddWithValue("$unlocked", achievement.UnlockedUtc.HasValue ? achievement.UnlockedUtc.Value.ToUniversalTime().ToString("O") : DBNull.Value);
            cmd.Parameters.AddWithValue("$cur", Math.Max(0, achievement.ProgressCurrent));
            cmd.Parameters.AddWithValue("$target", Math.Max(1, achievement.ProgressTarget));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<UsageSession>> GetSessionsRangeAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT s.Id, s.SessionGroupId, s.AppId, a.ExecutableName, a.DisplayName, a.ExecutablePath,
                   a.Category, s.StartUtc, s.EndUtc, s.LocalDate, s.LocalHour, s.ActiveSeconds, s.IdleSeconds, s.EndReason
            FROM UsageSessions s
            INNER JOIN Applications a ON a.Id = s.AppId
            WHERE s.LocalDate >= $from AND s.LocalDate <= $to
              AND a.IsExcluded = 0
            ORDER BY s.StartUtc ASC;
            """;
        cmd.Parameters.AddWithValue("$from", fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$to", toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        var list = new List<UsageSession>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new UsageSession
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
        return list;
    }

    public async Task<IReadOnlyList<BreakHistoryRecord>> GetBreakHistoryRangeAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, RuleId, BreakKind, Title, LocalDate, TriggeredUtc, ActionTaken, DurationSeconds
            FROM BreakHistory
            WHERE LocalDate >= $from AND LocalDate <= $to
            ORDER BY TriggeredUtc DESC;
            """;
        cmd.Parameters.AddWithValue("$from", fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$to", toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        var list = new List<BreakHistoryRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new BreakHistoryRecord
            {
                Id = reader.GetInt64(0),
                RuleId = reader.IsDBNull(1) ? null : reader.GetInt64(1),
                BreakKind = (BreakKind)reader.GetInt32(2),
                Title = reader.GetString(3),
                LocalDate = reader.GetString(4),
                TriggeredUtc = DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture),
                ActionTaken = (BreakActionTaken)reader.GetInt32(6),
                DurationSeconds = reader.GetInt32(7)
            });
        }
        return list;
    }

    public async Task<IReadOnlyList<FocusSessionRecord>> GetFocusSessionsRangeAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, LocalDate, StartUtc, EndUtc, PlannedSeconds, CompletedSeconds,
                   Objective, Status, Mode, BlockedAttempts
            FROM FocusSessions
            WHERE LocalDate >= $from AND LocalDate <= $to
            ORDER BY StartUtc DESC;
            """;
        cmd.Parameters.AddWithValue("$from", fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$to", toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        var list = new List<FocusSessionRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new FocusSessionRecord
            {
                Id = reader.GetInt64(0),
                LocalDate = reader.GetString(1),
                StartUtc = DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
                EndUtc = reader.IsDBNull(3) ? null : DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture),
                PlannedSeconds = reader.GetInt32(4),
                CompletedSeconds = reader.GetInt32(5),
                Objective = reader.IsDBNull(6) ? string.Empty : reader.GetString(6),
                Status = (FocusSessionStatus)reader.GetInt32(7),
                Mode = (FocusEnforcementMode)reader.GetInt32(8),
                BlockedAttempts = reader.GetInt32(9)
            });
        }
        return list;
    }

    private static UsageLimitRule ReadLimitRule(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        TargetType = (LimitTargetType)reader.GetInt32(1),
        TargetKey = reader.GetString(2),
        DisplayName = reader.GetString(3),
        DailyLimitMinutes = reader.GetInt32(4),
        IsEnabled = reader.GetInt32(5) == 1,
        ExtraMinutesToday = reader.GetInt32(6),
        LastResetLocalDate = reader.GetString(7),
        WarningStateToday = (LimitWarningState)reader.GetInt32(8),
        CreatedUtc = DateTimeOffset.Parse(reader.GetString(9), CultureInfo.InvariantCulture)
    };
}
