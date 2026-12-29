using System.Globalization;
using Microsoft.Data.Sqlite;
using MindTrack.Core.Services;
using MindTrack.Data.Database;

namespace MindTrack.Data.Migrations;

public static class DatabaseMigrator
{
    public const int MaxSupportedSchemaVersion = 5;

    private sealed record Migration(int Version, string Name, string Sql, bool DisableForeignKeysDuringRebuild = false);

    private static readonly Migration[] Migrations =
    [
        new Migration(
            1,
            "001_InitialCoreSchema",
            """
            CREATE TABLE IF NOT EXISTS Applications (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                ExecutableName TEXT NOT NULL UNIQUE COLLATE NOCASE,
                DisplayName TEXT NOT NULL,
                ExecutablePath TEXT NULL,
                Category INTEGER NOT NULL DEFAULT 0,
                IsCategoryUserAssigned INTEGER NOT NULL DEFAULT 0,
                IsExcluded INTEGER NOT NULL DEFAULT 0,
                FirstSeenUtc TEXT NOT NULL,
                LastSeenUtc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS UsageSessions (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                SessionGroupId TEXT NOT NULL,
                AppId INTEGER NOT NULL,
                StartUtc TEXT NOT NULL,
                EndUtc TEXT NOT NULL,
                LocalDate TEXT NOT NULL,
                LocalHour INTEGER NOT NULL,
                ActiveSeconds INTEGER NOT NULL DEFAULT 0,
                IdleSeconds INTEGER NOT NULL DEFAULT 0,
                EndReason INTEGER NOT NULL DEFAULT 0,
                FOREIGN KEY (AppId) REFERENCES Applications(Id) ON DELETE CASCADE,
                UNIQUE (SessionGroupId, LocalDate, LocalHour)
            );

            CREATE TABLE IF NOT EXISTS DailyUsage (
                LocalDate TEXT NOT NULL,
                AppId INTEGER NOT NULL,
                TotalActiveSeconds INTEGER NOT NULL DEFAULT 0,
                TotalIdleSeconds INTEGER NOT NULL DEFAULT 0,
                SessionCount INTEGER NOT NULL DEFAULT 0,
                LongestSessionSeconds INTEGER NOT NULL DEFAULT 0,
                LastUsedUtc TEXT NOT NULL,
                PRIMARY KEY (LocalDate, AppId),
                FOREIGN KEY (AppId) REFERENCES Applications(Id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS FocusSessions (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                LocalDate TEXT NOT NULL,
                StartUtc TEXT NOT NULL,
                EndUtc TEXT NULL,
                PlannedSeconds INTEGER NOT NULL,
                CompletedSeconds INTEGER NOT NULL DEFAULT 0,
                Objective TEXT NULL,
                Status INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS UserSettings (
                Key TEXT PRIMARY KEY,
                Value TEXT NOT NULL,
                UpdatedUtc TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS IX_Applications_ExecutableName ON Applications(ExecutableName);
            CREATE INDEX IF NOT EXISTS IX_UsageSessions_LocalDate ON UsageSessions(LocalDate);
            CREATE INDEX IF NOT EXISTS IX_UsageSessions_AppId_LocalDate ON UsageSessions(AppId, LocalDate);
            CREATE INDEX IF NOT EXISTS IX_UsageSessions_LocalDate_Hour ON UsageSessions(LocalDate, LocalHour);
            CREATE INDEX IF NOT EXISTS IX_DailyUsage_LocalDate ON DailyUsage(LocalDate);
            CREATE INDEX IF NOT EXISTS IX_FocusSessions_LocalDate ON FocusSessions(LocalDate);
            """),
        new Migration(
            2,
            "002_Milestone3FocusLimitsBreaks",
            """
            ALTER TABLE FocusSessions ADD COLUMN Mode INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE FocusSessions ADD COLUMN BlockedAttempts INTEGER NOT NULL DEFAULT 0;

            CREATE TABLE IF NOT EXISTS UsageLimits (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                TargetType INTEGER NOT NULL DEFAULT 0,
                TargetKey TEXT NOT NULL COLLATE NOCASE,
                DisplayName TEXT NOT NULL,
                DailyLimitMinutes INTEGER NOT NULL,
                IsEnabled INTEGER NOT NULL DEFAULT 1,
                ExtraMinutesToday INTEGER NOT NULL DEFAULT 0,
                LastResetLocalDate TEXT NOT NULL,
                WarningStateToday INTEGER NOT NULL DEFAULT 0,
                CreatedUtc TEXT NOT NULL,
                UNIQUE (TargetType, TargetKey)
            );

            CREATE TABLE IF NOT EXISTS BreakRules (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Kind INTEGER NOT NULL,
                Title TEXT NOT NULL,
                Message TEXT NOT NULL,
                IntervalMinutes INTEGER NOT NULL,
                BreakDurationSeconds INTEGER NOT NULL DEFAULT 20,
                IsEnabled INTEGER NOT NULL DEFAULT 1
            );

            CREATE TABLE IF NOT EXISTS BreakHistory (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                RuleId INTEGER NULL,
                BreakKind INTEGER NOT NULL,
                Title TEXT NOT NULL,
                LocalDate TEXT NOT NULL,
                TriggeredUtc TEXT NOT NULL,
                ActionTaken INTEGER NOT NULL DEFAULT 0,
                DurationSeconds INTEGER NOT NULL DEFAULT 0
            );

            CREATE INDEX IF NOT EXISTS IX_UsageLimits_TargetType ON UsageLimits(TargetType);
            CREATE INDEX IF NOT EXISTS IX_BreakHistory_LocalDate ON BreakHistory(LocalDate);

            INSERT INTO BreakRules (Kind, Title, Message, IntervalMinutes, BreakDurationSeconds, IsEnabled)
            SELECT 0, 'Eye Care (20-20-20)', 'Look at something 20 feet away for 20 seconds to relax your eyes.', 20, 20, 1
            WHERE NOT EXISTS (SELECT 1 FROM BreakRules);

            INSERT INTO BreakRules (Kind, Title, Message, IntervalMinutes, BreakDurationSeconds, IsEnabled)
            SELECT 1, 'Movement Break', 'Stand up, stretch your shoulders, and walk around for a couple of minutes.', 60, 120, 1
            WHERE (SELECT COUNT(*) FROM BreakRules) = 1;

            INSERT INTO BreakRules (Kind, Title, Message, IntervalMinutes, BreakDurationSeconds, IsEnabled)
            SELECT 2, 'Hydration Reminder', 'Drink a glass of water to stay refreshed and focused.', 45, 15, 1
            WHERE (SELECT COUNT(*) FROM BreakRules) = 2;

            INSERT INTO BreakRules (Kind, Title, Message, IntervalMinutes, BreakDurationSeconds, IsEnabled)
            SELECT 3, 'Long Session Warning', 'You have been actively working for 90 minutes straight. Take a real break.', 90, 300, 1
            WHERE (SELECT COUNT(*) FROM BreakRules) = 3;
            """),
        new Migration(
            3,
            "003_Milestone4Websites",
            """
            CREATE TABLE IF NOT EXISTS Websites (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Domain TEXT NOT NULL UNIQUE COLLATE NOCASE,
                Category INTEGER NOT NULL DEFAULT 0,
                IsCategoryUserAssigned INTEGER NOT NULL DEFAULT 0,
                IsExcluded INTEGER NOT NULL DEFAULT 0,
                FirstSeenUtc TEXT NOT NULL,
                LastSeenUtc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS WebsiteSessions (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                WebsiteId INTEGER NOT NULL,
                LocalDate TEXT NOT NULL,
                LocalHour INTEGER NOT NULL,
                ActiveSeconds INTEGER NOT NULL DEFAULT 0,
                VisitCount INTEGER NOT NULL DEFAULT 0,
                LastUpdatedUtc TEXT NOT NULL,
                FOREIGN KEY (WebsiteId) REFERENCES Websites(Id) ON DELETE CASCADE,
                UNIQUE (WebsiteId, LocalDate, LocalHour)
            );

            CREATE TABLE IF NOT EXISTS DailyWebsiteUsage (
                LocalDate TEXT NOT NULL,
                WebsiteId INTEGER NOT NULL,
                TotalActiveSeconds INTEGER NOT NULL DEFAULT 0,
                VisitCount INTEGER NOT NULL DEFAULT 0,
                LastUsedUtc TEXT NOT NULL,
                PRIMARY KEY (LocalDate, WebsiteId),
                FOREIGN KEY (WebsiteId) REFERENCES Websites(Id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS IX_Websites_Domain ON Websites(Domain);
            CREATE INDEX IF NOT EXISTS IX_WebsiteSessions_LocalDate ON WebsiteSessions(LocalDate);
            CREATE INDEX IF NOT EXISTS IX_DailyWebsiteUsage_LocalDate ON DailyWebsiteUsage(LocalDate);
            """),
        new Migration(
            4,
            "004_Milestone5InsightsWellbeingRoutines",
            """
            CREATE TABLE IF NOT EXISTS DailyWellbeingScores (
                LocalDate TEXT PRIMARY KEY,
                Score INTEGER NOT NULL,
                GoalAdherencePoints INTEGER NOT NULL,
                ProductivityPoints INTEGER NOT NULL,
                FocusPoints INTEGER NOT NULL,
                BreakPoints INTEGER NOT NULL,
                RoutinePoints INTEGER NOT NULL,
                Explanation TEXT NOT NULL,
                ComputedUtc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS Achievements (
                Key TEXT PRIMARY KEY,
                Title TEXT NOT NULL,
                Description TEXT NOT NULL,
                UnlockedUtc TEXT NULL,
                ProgressCurrent INTEGER NOT NULL DEFAULT 0,
                ProgressTarget INTEGER NOT NULL DEFAULT 1
            );

            INSERT OR IGNORE INTO Achievements (Key, Title, Description, UnlockedUtc, ProgressCurrent, ProgressTarget)
            VALUES
                ('first_focus', 'First Focus Session', 'Complete your first Focus Mode session.', NULL, 0, 1),
                ('five_hours_focus', '5 Hours of Focus', 'Accumulate 5 hours (300 minutes) of completed focus sessions.', NULL, 0, 300),
                ('seven_day_consistency', 'Seven-Day Consistency', 'Maintain a 7-day completed focus streak.', NULL, 0, 7),
                ('reduced_screen_time', 'Goal Keeper', 'Meet your daily screen-time goal on 3 separate tracked days.', NULL, 0, 3),
                ('break_champion', 'Break Champion', 'Complete 10 mindful break reminders.', NULL, 0, 10);
            """),
        new Migration(
            5,
            "005_StableApplicationIdentity",
            """
            CREATE TABLE Applications_v5 (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                ExecutableName TEXT NOT NULL COLLATE NOCASE,
                DisplayName TEXT NOT NULL,
                ExecutablePath TEXT NULL,
                IdentityKey TEXT NOT NULL UNIQUE COLLATE NOCASE,
                Category INTEGER NOT NULL DEFAULT 0,
                IsCategoryUserAssigned INTEGER NOT NULL DEFAULT 0,
                IsExcluded INTEGER NOT NULL DEFAULT 0,
                FirstSeenUtc TEXT NOT NULL,
                LastSeenUtc TEXT NOT NULL
            );
            """,
            DisableForeignKeysDuringRebuild: true)
    ];

    public static async Task<bool> HasPendingMigrationsAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var checkTable = connection.CreateCommand();
        checkTable.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'SchemaMigrations';";
        var exists = Convert.ToInt32(await checkTable.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture) > 0;
        if (!exists)
            return true;

        var applied = new HashSet<int>();
        await using var selectCmd = connection.CreateCommand();
        selectCmd.CommandText = "SELECT Version FROM SchemaMigrations;";
        await using var reader = await selectCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            applied.Add(reader.GetInt32(0));
        }

        if (applied.Count > 0 && applied.Max() > MaxSupportedSchemaVersion)
            return false;

        return Migrations.Any(m => !applied.Contains(m.Version));
    }

    public static async Task MigrateAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using (var createCmd = connection.CreateCommand())
        {
            createCmd.CommandText = """
                CREATE TABLE IF NOT EXISTS SchemaMigrations (
                    Version INTEGER PRIMARY KEY,
                    Name TEXT NOT NULL,
                    AppliedAtUtc TEXT NOT NULL
                );
                """;
            await createCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var appliedVersions = new HashSet<int>();
        await using (var selectCmd = connection.CreateCommand())
        {
            selectCmd.CommandText = "SELECT Version FROM SchemaMigrations;";
            await using var reader = await selectCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                appliedVersions.Add(reader.GetInt32(0));
            }
        }

        if (appliedVersions.Count > 0)
        {
            var maxAppliedVersion = appliedVersions.Max();
            if (maxAppliedVersion > MaxSupportedSchemaVersion)
            {
                throw new NotSupportedException(
                    $"Database schema version {maxAppliedVersion} is newer than this version of TYME supports (max supported: {MaxSupportedSchemaVersion}). Please upgrade TYME to prevent data loss.");
            }
        }

        foreach (var migration in Migrations)
        {
            if (appliedVersions.Contains(migration.Version))
                continue;

            var disabledForeignKeys = false;
            if (migration.DisableForeignKeysDuringRebuild)
            {
                await using var fkOffCmd = connection.CreateCommand();
                fkOffCmd.CommandText = "PRAGMA foreign_keys = OFF;";
                await fkOffCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                disabledForeignKeys = true;
            }

            try
            {
                await using var transaction = SqliteConnectionFactory.BeginImmediateTransaction(connection);
                try
                {
                    await using (var migCmd = connection.CreateCommand())
                    {
                        migCmd.Transaction = transaction;
                        migCmd.CommandText = migration.Sql;
                        await migCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }

                    if (migration.Version == 5)
                    {
                        await PopulateApplicationsV5Async(connection, transaction, ct).ConfigureAwait(false);
                    }

                    await using (var recordCmd = connection.CreateCommand())
                    {
                        recordCmd.Transaction = transaction;
                        recordCmd.CommandText = """
                            INSERT INTO SchemaMigrations (Version, Name, AppliedAtUtc)
                            VALUES ($version, $name, $appliedAtUtc);
                            """;
                        recordCmd.Parameters.AddWithValue("$version", migration.Version);
                        recordCmd.Parameters.AddWithValue("$name", migration.Name);
                        recordCmd.Parameters.AddWithValue("$appliedAtUtc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                        await recordCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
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
                if (disabledForeignKeys)
                {
                    await using var fkOnCmd = connection.CreateCommand();
                    fkOnCmd.CommandText = "PRAGMA foreign_keys = ON;";
                    await fkOnCmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }

            if (disabledForeignKeys)
            {
                await using var fkCheckCmd = connection.CreateCommand();
                fkCheckCmd.CommandText = "PRAGMA foreign_key_check;";
                await using var fkReader = await fkCheckCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (await fkReader.ReadAsync(ct).ConfigureAwait(false))
                {
                    throw new InvalidDataException($"Foreign key check failed after applying migration {migration.Version} ({migration.Name}).");
                }
            }
        }
    }

    private static async Task PopulateApplicationsV5Async(SqliteConnection connection, SqliteTransaction transaction, CancellationToken ct)
    {
        var existingRows = new List<(long Id, string ExeName, string DisplayName, string? ExePath, int Category, int UserAssigned, int Excluded, string FirstSeen, string LastSeen)>();

        await using (var readCmd = connection.CreateCommand())
        {
            readCmd.Transaction = transaction;
            readCmd.CommandText = """
                SELECT Id, ExecutableName, DisplayName, ExecutablePath, Category,
                       IsCategoryUserAssigned, IsExcluded, FirstSeenUtc, LastSeenUtc
                FROM Applications
                ORDER BY Id ASC;
                """;
            await using var reader = await readCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                existingRows.Add((
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetInt32(4),
                    reader.GetInt32(5),
                    reader.GetInt32(6),
                    reader.GetString(7),
                    reader.GetString(8)));
            }
        }

        var usedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var insertCmd = connection.CreateCommand())
        {
            insertCmd.Transaction = transaction;
            insertCmd.CommandText = """
                INSERT INTO Applications_v5 (
                    Id, ExecutableName, DisplayName, ExecutablePath, IdentityKey,
                    Category, IsCategoryUserAssigned, IsExcluded, FirstSeenUtc, LastSeenUtc
                )
                VALUES ($id, $exe, $display, $path, $identityKey, $cat, $userAssigned, $excluded, $firstSeen, $lastSeen);
                """;
            var pId = insertCmd.Parameters.Add("$id", SqliteType.Integer);
            var pExe = insertCmd.Parameters.Add("$exe", SqliteType.Text);
            var pDisplay = insertCmd.Parameters.Add("$display", SqliteType.Text);
            var pPath = insertCmd.Parameters.Add("$path", SqliteType.Text);
            var pIdentityKey = insertCmd.Parameters.Add("$identityKey", SqliteType.Text);
            var pCat = insertCmd.Parameters.Add("$cat", SqliteType.Integer);
            var pUser = insertCmd.Parameters.Add("$userAssigned", SqliteType.Integer);
            var pExcl = insertCmd.Parameters.Add("$excluded", SqliteType.Integer);
            var pFirst = insertCmd.Parameters.Add("$firstSeen", SqliteType.Text);
            var pLast = insertCmd.Parameters.Add("$lastSeen", SqliteType.Text);

            foreach (var row in existingRows)
            {
                var normalizedPath = AppIdentityHelper.NormalizeExecutablePath(row.ExePath);
                var normalizedExe = AppIdentityHelper.NormalizeExecutableName(row.ExeName, normalizedPath);
                var identityKey = AppIdentityHelper.ComputeIdentityKey(normalizedExe, normalizedPath);
                if (!usedKeys.Add(identityKey))
                {
                    identityKey = $"{identityKey}#legacy:{row.Id}";
                    usedKeys.Add(identityKey);
                }

                var displayName = string.IsNullOrWhiteSpace(row.DisplayName)
                    ? AppCategorizer.ResolveFriendlyName(normalizedExe, null)
                    : row.DisplayName;

                pId.Value = row.Id;
                pExe.Value = normalizedExe;
                pDisplay.Value = displayName;
                pPath.Value = (object?)normalizedPath ?? DBNull.Value;
                pIdentityKey.Value = identityKey;
                pCat.Value = row.Category;
                pUser.Value = row.UserAssigned;
                pExcl.Value = row.Excluded;
                pFirst.Value = row.FirstSeen;
                pLast.Value = row.LastSeen;
                await insertCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        long? prevSequence = null;
        await using (var seqRead = connection.CreateCommand())
        {
            seqRead.Transaction = transaction;
            seqRead.CommandText = """
                SELECT seq FROM sqlite_sequence
                WHERE EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'sqlite_sequence')
                  AND name = 'Applications';
                """;
            try
            {
                var seqObj = await seqRead.ExecuteScalarAsync(ct).ConfigureAwait(false);
                if (seqObj is not null && seqObj != DBNull.Value)
                    prevSequence = Convert.ToInt64(seqObj, CultureInfo.InvariantCulture);
            }
            catch
            {
                // sqlite_sequence does not exist when no AUTOINCREMENT row has been inserted yet.
            }
        }

        // Preserve sqlite_sequence for AUTOINCREMENT Applications table if present.
        await using (var finalizeCmd = connection.CreateCommand())
        {
            finalizeCmd.Transaction = transaction;
            finalizeCmd.CommandText = """
                DROP TABLE Applications;
                ALTER TABLE Applications_v5 RENAME TO Applications;
                CREATE INDEX IF NOT EXISTS IX_Applications_ExecutableName ON Applications(ExecutableName);
                CREATE INDEX IF NOT EXISTS IX_Applications_IdentityKey ON Applications(IdentityKey);
                """;
            await finalizeCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (prevSequence.HasValue && prevSequence.Value > 0)
        {
            await using var seqRestore = connection.CreateCommand();
            seqRestore.Transaction = transaction;
            seqRestore.CommandText = """
                UPDATE sqlite_sequence
                SET seq = CASE WHEN seq < $prevSeq THEN $prevSeq ELSE seq END
                WHERE name = 'Applications';
                """;
            seqRestore.Parameters.AddWithValue("$prevSeq", prevSequence.Value);
            try
            {
                await seqRestore.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                // Best effort when sqlite_sequence is absent.
            }
        }
    }
}
