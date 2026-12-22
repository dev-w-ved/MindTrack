using Microsoft.Data.Sqlite;

namespace MindTrack.Data.Migrations;

public static class DatabaseMigrator
{
    private sealed record Migration(int Version, string Name, string Sql);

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
            """)
    ];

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

        foreach (var migration in Migrations)
        {
            if (appliedVersions.Contains(migration.Version))
                continue;

            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            try
            {
                await using (var migCmd = connection.CreateCommand())
                {
                    migCmd.Transaction = transaction;
                    migCmd.CommandText = migration.Sql;
                    await migCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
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
                    recordCmd.Parameters.AddWithValue("$appliedAtUtc", DateTimeOffset.UtcNow.ToString("O"));
                    await recordCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(ct).ConfigureAwait(false);
                throw;
            }
        }
    }
}
