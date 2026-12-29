using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;
using MindTrack.Data.Database;
using MindTrack.Data.Migrations;
using MindTrack.Data.Repositories;
using MindTrack.Intelligence;
using MindTrack.Tracking.ForegroundMonitor;
using MindTrack.Tracking.ProcessMonitor;
using MindTrack.Tracking.SessionManager;
using MindTrack.Tracking.WindowsIntegration;
using Xunit;
using Xunit.Abstractions;

namespace MindTrack.Tests;

public sealed class ProductionHardeningTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ITestOutputHelper _output;

    public ProductionHardeningTests(ITestOutputHelper output)
    {
        _output = output;
        _tempDir = Path.Combine(Path.GetTempPath(), $"MindTrackHardening_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void SessionTimeAccumulator_AdvanceMonotonic_IsImmuneToBackwardWallClockShift()
    {
        var acc = new SessionTimeAccumulator(maxStepGap: TimeSpan.FromSeconds(30));
        var app = new AppRecord { Id = 1, ExecutableName = "code.exe", DisplayName = "VS Code" };

        var t0Wall = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);
        long t0Mono = 1_000_000;
        long tenSecondsMono = t0Mono + (10 * Stopwatch.Frequency);

        acc.AdvanceMonotonic(t0Wall, t0Mono, TrackingState.Active, app);

        // Simulate wall clock shifting backward by 2 hours while monotonic clock moved +10s
        var backwardWall = t0Wall.AddHours(-2);
        acc.AdvanceMonotonic(backwardWall, tenSecondsMono, TrackingState.Active, app);

        var items = acc.SnapshotForFlush();
        Assert.Single(items);
        Assert.Equal(10, items[0].Snapshot.ActiveSeconds);
    }

    [Fact]
    public void SessionTimeAccumulator_AdvanceMonotonic_ClampsLongSleepGapWithoutDoubleCounting()
    {
        var acc = new SessionTimeAccumulator(maxStepGap: TimeSpan.FromSeconds(15));
        var app = new AppRecord { Id = 1, ExecutableName = "code.exe", DisplayName = "VS Code" };

        var t0Wall = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        long mono = 10_000;

        acc.AdvanceMonotonic(t0Wall, mono, TrackingState.Active, app);

        // Jump +300 seconds monotonically (simulates wake before OS suspend notification) -> capped to 15s
        mono += 300 * Stopwatch.Frequency;
        acc.AdvanceMonotonic(t0Wall.AddMinutes(5), mono, TrackingState.Active, app);

        var firstFlush = acc.SnapshotForFlush();
        Assert.Single(firstFlush);
        Assert.Equal(15, firstFlush[0].Snapshot.ActiveSeconds);
        acc.MarkFlushed(firstFlush);

        // Next 5s tick -> cumulative slice reaches 20s (never 305s) and live unflushed delta equals 5s
        mono += 5 * Stopwatch.Frequency;
        acc.AdvanceMonotonic(t0Wall.AddMinutes(5).AddSeconds(5), mono, TrackingState.Active, app);

        var today = DateOnly.FromDateTime(t0Wall.ToLocalTime().DateTime);
        var deltas = acc.GetUnflushedLiveDeltas(today);
        var delta = Assert.Single(deltas);
        Assert.Equal(5, delta.ActiveSeconds);

        var secondFlush = acc.SnapshotForFlush();
        Assert.Single(secondFlush);
        Assert.Equal(20, secondFlush[0].Snapshot.ActiveSeconds);
        acc.MarkFlushed(secondFlush);
        Assert.Empty(acc.GetUnflushedLiveDeltas(today));
    }

    [Fact]
    public void SessionTimeAccumulator_MidnightTransition_SplitsAcrossTwoLocalDates()
    {
        var acc = new SessionTimeAccumulator(TimeZoneInfo.Utc, TimeSpan.FromSeconds(30));
        var app = new AppRecord { Id = 1, ExecutableName = "rider64.exe", DisplayName = "Rider" };

        var beforeMidnightUtc = new DateTimeOffset(2026, 12, 22, 23, 59, 50, TimeSpan.Zero);
        long mono = 50_000;

        acc.AdvanceMonotonic(beforeMidnightUtc, mono, TrackingState.Active, app);

        mono += 20 * Stopwatch.Frequency;
        acc.AdvanceMonotonic(beforeMidnightUtc.AddSeconds(20), mono, TrackingState.Active, app);

        var items = acc.SnapshotForFlush();
        Assert.Equal(2, items.Count);
        Assert.Contains(items, x => x.Snapshot.LocalDate == "2026-12-22" && x.Snapshot.LocalHour == 23 && x.Snapshot.ActiveSeconds == 10);
        Assert.Contains(items, x => x.Snapshot.LocalDate == "2026-12-23" && x.Snapshot.LocalHour == 0 && x.Snapshot.ActiveSeconds == 10);
    }

    [Fact]
    public async Task UsageTrackingEngine_FaultedPrimaryHook_ReportsRecoveringWhileReconciling()
    {
        var repo = new FlakyUsageRepository();
        var settingsRepo = new InMemorySettingsRepository();
        var fg = new FaultedHookForegroundMonitor();
        var idle = new ConstantIdleDetector();
        var sys = new StubSystemEventMonitor();

        await using var engine = new UsageTrackingEngine(
            fg,
            idle,
            sys,
            repo,
            settingsRepo,
            new Milestone1InsightsService());

        // When primary Win32 hook fails TryStart, engine starts cleanly in fallback mode and reports Recovering
        await engine.StartAsync();
        Assert.Equal(TrackingState.Recovering, engine.CurrentState);

        await Task.Delay(1100);
        await engine.StopAsync();
        Assert.True(repo.PersistedCount >= 1);
    }

    [Fact]
    public async Task UsageTrackingEngine_TransitionsThroughRecoveringAndError_OnFlushFailures()
    {
        var repo = new FlakyUsageRepository { ShouldFailPersist = true };
        var settingsRepo = new InMemorySettingsRepository();
        var fg = new HealthyForegroundMonitor();
        var idle = new ConstantIdleDetector();
        var sys = new StubSystemEventMonitor();

        await using var engine = new UsageTrackingEngine(
            fg,
            idle,
            sys,
            repo,
            settingsRepo,
            new Milestone1InsightsService());

        await engine.StartAsync();
        Assert.Equal(TrackingState.Active, engine.CurrentState);

        await Task.Delay(1100);
        fg.RaiseChanged(new ForegroundAppInfo(78, "wt.exe", "Terminal", null, DateTimeOffset.UtcNow));
        await Task.Delay(100);
        await engine.FlushPendingAsync();
        Assert.Equal(TrackingState.Recovering, engine.CurrentState);

        await engine.FlushPendingAsync();
        Assert.Equal(TrackingState.Recovering, engine.CurrentState);

        await engine.FlushPendingAsync();
        Assert.Equal(TrackingState.Error, engine.CurrentState);

        // Recover DB and verify flush succeeds and state clears upon re-evaluation
        repo.ShouldFailPersist = false;
        await engine.FlushPendingAsync();
        fg.RaiseChanged(new ForegroundAppInfo(88, "notepad.exe", "Notepad", null, DateTimeOffset.UtcNow));
        await Task.Delay(100);

        Assert.Equal(TrackingState.Active, engine.CurrentState);
        Assert.True(repo.PersistedCount >= 1);
    }

    [Fact]
    public async Task BrowserBridge_RejectsOversizedMalformedAndMissingTypePayloads_AndClearsHistory()
    {
        var options = new DatabaseOptions(Path.Combine(_tempDir, "bridge.db"), Path.Combine(_tempDir, "backups"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var websiteRepo = new SqliteWebsiteRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);

        await usageRepo.InitializeAsync();
        await using var bridge = new BrowserBridgeServer(
            websiteRepo,
            settingsRepo,
            wellbeingRepo,
            new DummyTracker(),
            new DummyFocusManager());

        // > 64 KB rejected
        var oversized = new string('a', 70_000);
        using (var doc = JsonDocument.Parse(await bridge.ProcessIncomingMessageJsonAsync(oversized)))
        {
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("message_too_large_or_empty", doc.RootElement.GetProperty("reason").GetString());
        }

        // Malformed JSON
        using (var doc = JsonDocument.Parse(await bridge.ProcessIncomingMessageJsonAsync("{bad json")))
        {
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("invalid_json", doc.RootElement.GetProperty("reason").GetString());
        }

        // Wrong top-level JSON type
        using (var doc = JsonDocument.Parse(await bridge.ProcessIncomingMessageJsonAsync("[1,2,3]")))
        {
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("invalid_payload_type", doc.RootElement.GetProperty("reason").GetString());
        }

        // Missing type property
        using (var doc = JsonDocument.Parse(await bridge.ProcessIncomingMessageJsonAsync("""{"domain":"github.com"}""")))
        {
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("missing_type", doc.RootElement.GetProperty("reason").GetString());
        }

        // Enable, record website + verify ClearWebsiteHistoryAsync
        await bridge.ProcessIncomingMessageJsonAsync("""{"type":"set_enabled","enabled":true}""");
        await bridge.ProcessIncomingMessageJsonAsync("""{"type":"heartbeat","domain":"docs.microsoft.com","activeSeconds":45,"visitDelta":1}""");

        var today = DateOnly.FromDateTime(DateTime.Now);
        Assert.NotEmpty(await websiteRepo.GetDailyWebsiteUsageAsync(today));

        await websiteRepo.ClearWebsiteHistoryAsync();
        Assert.Empty(await websiteRepo.GetDailyWebsiteUsageAsync(today));
    }

    [Fact]
    public async Task SqliteUsageRepository_PreservesCorruptedDb_AndRestoresFromValidBackup()
    {
        var dbPath = Path.Combine(_tempDir, "corrupt_with_backup.db");
        var backupDir = Path.Combine(_tempDir, "corrupt_backups");
        var options = new DatabaseOptions(dbPath, backupDir);
        var factory = new SqliteConnectionFactory(options);
        var repo = new SqliteUsageRepository(factory);

        await repo.InitializeAsync();
        var t0 = DateTimeOffset.UtcNow;
        var app = await repo.UpsertApplicationAsync("notepad.exe", "Notepad", null, AppCategory.Productive, t0);
        var todayStr = DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd");
        await repo.PersistSessionsBatchAsync([
            new UsageSession
            {
                SessionGroupId = Guid.NewGuid().ToString("N"),
                AppId = app.Id,
                StartUtc = t0.AddMinutes(-2),
                EndUtc = t0,
                LocalDate = todayStr,
                LocalHour = DateTime.Now.Hour,
                ActiveSeconds = 120,
                EndReason = SessionEndReason.AppSwitched
            }
        ]);

        var backupPath = await repo.CreateDatabaseBackupAsync(backupDir);
        Assert.True(File.Exists(backupPath));

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.WriteAllText(dbPath, "THIS IS CORRUPTED BINARY GARBAGE NOT SQLITE");

        var recoveredRepo = new SqliteUsageRepository(new SqliteConnectionFactory(options));
        await recoveredRepo.InitializeAsync();

        Assert.False(string.IsNullOrWhiteSpace(recoveredRepo.RecoveryNotice));
        Assert.Single(Directory.GetFiles(_tempDir, "corrupt_with_backup.corrupt.*.db"));

        var restored = await recoveredRepo.GetDailyUsageAsync(DateOnly.FromDateTime(DateTime.Now));
        Assert.Contains(restored, d => d.ExecutableName == "notepad.exe" && d.TotalActiveSeconds == 120);
    }

    [Fact]
    public async Task SqliteUsageRepository_PreservesCorruptedDb_AndCreatesFreshDbWhenNoBackupExists()
    {
        var dbPath = Path.Combine(_tempDir, "corrupt_no_backup.db");
        var backupDir = Path.Combine(_tempDir, "empty_backups");
        var options = new DatabaseOptions(dbPath, backupDir);

        File.WriteAllText(dbPath, "CORRUPT HEADER BYTES");

        var repo = new SqliteUsageRepository(new SqliteConnectionFactory(options));
        await repo.InitializeAsync();

        Assert.False(string.IsNullOrWhiteSpace(repo.RecoveryNotice));
        Assert.Single(Directory.GetFiles(_tempDir, "corrupt_no_backup.corrupt.*.db"));

        var app = await repo.UpsertApplicationAsync("calc.exe", "Calculator", null, AppCategory.Neutral, DateTimeOffset.UtcNow);
        Assert.True(app.Id > 0);
    }

    [Fact]
    public async Task SqliteUsageRepository_ConcurrentWritesAndReads_SucceedWithoutLockErrors()
    {
        var options = new DatabaseOptions(Path.Combine(_tempDir, "concurrent.db"), Path.Combine(_tempDir, "concurrent_bak"));
        var factory = new SqliteConnectionFactory(options);
        var repo = new SqliteUsageRepository(factory);
        await repo.InitializeAsync();

        var now = DateTimeOffset.UtcNow;
        var app = await repo.UpsertApplicationAsync("wt.exe", "Windows Terminal", null, AppCategory.Productive, now);
        var localNow = DateTime.Now;
        var dateStr = DateOnly.FromDateTime(localNow).ToString("yyyy-MM-dd");

        var tasks = Enumerable.Range(0, 12).Select(async i =>
        {
            await repo.PersistSessionsBatchAsync([
                new UsageSession
                {
                    SessionGroupId = $"grp-{i}",
                    AppId = app.Id,
                    StartUtc = now,
                    EndUtc = now.AddSeconds(10),
                    LocalDate = dateStr,
                    LocalHour = localNow.Hour,
                    ActiveSeconds = 10,
                    EndReason = SessionEndReason.AppSwitched
                }
            ]);

            _ = await repo.GetDailyUsageAsync(DateOnly.FromDateTime(localNow));
        });

        await Task.WhenAll(tasks);

        var summary = await repo.GetDailyUsageAsync(DateOnly.FromDateTime(localNow));
        Assert.Single(summary);
        Assert.Equal(120, summary[0].TotalActiveSeconds);
        Assert.Equal(12, summary[0].SessionCount);
    }

    [Fact]
    public void MindTrackLogger_SanitizeMessage_RedactsUrlsAndLineBreaks()
    {
        var sanitized = MindTrackLogger.SanitizeMessage(
            "User visited https://example.com/private/path?token=secret\r\nand http://localhost:8080/auth");

        Assert.DoesNotContain("example.com", sanitized);
        Assert.DoesNotContain("token=secret", sanitized);
        Assert.DoesNotContain("localhost", sanitized);
        Assert.DoesNotContain("\r", sanitized);
        Assert.DoesNotContain("\n", sanitized);
        Assert.Contains("[redacted-url]", sanitized);
    }

    [Fact]
    public void SessionTimeAccumulator_DstSpringForwardAndFallBack_AttributesDurationsCleanly()
    {
        var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        var app = new AppRecord { Id = 1, ExecutableName = "code.exe", DisplayName = "VS Code" };

        // 1. Spring forward: 2026-03-08 01:59:55 -05:00 (06:59:55Z) -> +10s -> 03:00:05 -04:00 (07:00:05Z)
        var springAcc = new SessionTimeAccumulator(eastern, TimeSpan.FromSeconds(30));
        long mono = 100_000;
        var springStartUtc = new DateTimeOffset(2026, 3, 8, 6, 59, 55, TimeSpan.Zero);
        springAcc.AdvanceMonotonic(springStartUtc, mono, TrackingState.Active, app);
        mono += 10 * Stopwatch.Frequency;
        springAcc.AdvanceMonotonic(springStartUtc.AddSeconds(10), mono, TrackingState.Active, app);

        var springFlush = springAcc.SnapshotForFlush();
        Assert.Equal(2, springFlush.Count);
        Assert.Contains(springFlush, s => s.Snapshot.LocalHour == 1 && s.Snapshot.ActiveSeconds == 5);
        Assert.Contains(springFlush, s => s.Snapshot.LocalHour == 3 && s.Snapshot.ActiveSeconds == 5);

        // 2. Fall back: 2026-11-01 01:59:55 -04:00 (05:59:55Z) -> +10s -> 01:00:05 -05:00 (06:00:05Z)
        var fallAcc = new SessionTimeAccumulator(eastern, TimeSpan.FromSeconds(30));
        var fallStartUtc = new DateTimeOffset(2026, 11, 1, 5, 59, 55, TimeSpan.Zero);
        fallAcc.AdvanceMonotonic(fallStartUtc, mono, TrackingState.Active, app);
        mono += 10 * Stopwatch.Frequency;
        fallAcc.AdvanceMonotonic(fallStartUtc.AddSeconds(10), mono, TrackingState.Active, app);

        var fallFlush = fallAcc.SnapshotForFlush();
        var bucket = Assert.Single(fallFlush);
        Assert.Equal(1, bucket.Snapshot.LocalHour);
        Assert.Equal(10, bucket.Snapshot.ActiveSeconds);
    }

    [Fact]
    public void SessionTimeAccumulator_ForceCloseCurrentMonotonic_SurvivesBackwardWallClockJump()
    {
        var acc = new SessionTimeAccumulator(TimeZoneInfo.Utc, TimeSpan.FromSeconds(30));
        var app = new AppRecord { Id = 1, ExecutableName = "wt.exe", DisplayName = "Terminal" };

        var t0Wall = new DateTimeOffset(2026, 12, 22, 15, 0, 0, TimeSpan.Zero);
        long mono = 500_000;
        acc.AdvanceMonotonic(t0Wall, mono, TrackingState.Active, app);

        // User shifts system clock back 30 minutes right before app exits after 8 real seconds
        mono += 8 * Stopwatch.Frequency;
        acc.ForceCloseCurrent(t0Wall.AddMinutes(-30), mono, SessionEndReason.Shutdown);

        var items = acc.SnapshotForFlush();
        var item = Assert.Single(items);
        Assert.Equal(8, item.Snapshot.ActiveSeconds);
        Assert.Equal(SessionEndReason.Shutdown, item.Snapshot.EndReason);
    }

    [Fact]
    public async Task Win32EventHost_ConcurrentStartStopAndDispose_CompletesSafelyWithoutLeaks()
    {
        var host = new Win32EventHost(new WindowProcessResolver());

        // Stress concurrent Start / Stop cycles
        for (var i = 0; i < 3; i++)
        {
            var t1 = Task.Run(() => host.TryStart(out _));
            var t2 = Task.Run(() => host.Stop());
            await Task.WhenAll(t1, t2);
        }

        host.Stop();
        host.Dispose();
        host.Dispose(); // Idempotent dispose

        Assert.False(host.IsHookActive);
        Assert.False(host.TryStart(out _));
    }

    [Fact]
    public async Task UsageTrackingEngine_MidRunHookFaultAndRapidEvents_TransitionsAndDisposesSafely()
    {
        var repo = new FlakyUsageRepository();
        var settingsRepo = new InMemorySettingsRepository();
        var fg = new HealthyForegroundMonitor();
        var idle = new ConstantIdleDetector();
        var sys = new StubSystemEventMonitor();

        await using var engine = new UsageTrackingEngine(
            fg,
            idle,
            sys,
            repo,
            settingsRepo,
            new Milestone1InsightsService());

        await engine.StartAsync();
        Assert.Equal(TrackingState.Active, engine.CurrentState);

        // Rapid event burst
        for (var i = 0; i < 15; i++)
        {
            fg.RaiseChanged(new ForegroundAppInfo(100 + i, $"app{i}.exe", $"App {i}", null, DateTimeOffset.UtcNow));
        }

        // Simulate unexpected mid-run Win32 hook termination
        fg.IsHookActive = false;
        fg.RaiseHookFaulted("Simulated unexpected message loop exit");
        await Task.Delay(150);

        Assert.Equal(TrackingState.Recovering, engine.CurrentState);

        // Dispose directly while events may still have queued safely
        await engine.DisposeAsync();
        Assert.Equal(TrackingState.Stopped, engine.CurrentState);
    }

    [Fact]
    public async Task SqliteUsageRepository_SkipsInvalidBackups_AndRestoresOlderValidBackup()
    {
        var dbPath = Path.Combine(_tempDir, "invalid_backup_test.db");
        var backupDir = Path.Combine(_tempDir, "invalid_backup_dir");
        var options = new DatabaseOptions(dbPath, backupDir);
        var repo = new SqliteUsageRepository(new SqliteConnectionFactory(options));

        await repo.InitializeAsync();
        var app = await repo.UpsertApplicationAsync("firefox.exe", "Firefox", null, AppCategory.Neutral, DateTimeOffset.UtcNow);
        var today = DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd");
        await repo.PersistSessionsBatchAsync([
            new UsageSession
            {
                SessionGroupId = "valid-session",
                AppId = app.Id,
                StartUtc = DateTimeOffset.UtcNow.AddMinutes(-1),
                EndUtc = DateTimeOffset.UtcNow,
                LocalDate = today,
                LocalHour = DateTime.Now.Hour,
                ActiveSeconds = 60,
                EndReason = SessionEndReason.AppSwitched
            }
        ]);

        var validBackup = await repo.CreateDatabaseBackupAsync(backupDir);
        File.SetLastWriteTimeUtc(validBackup, DateTime.UtcNow.AddMinutes(-10));

        // Newer backup file #1: schema-less empty SQLite database
        var emptySqliteBackup = Path.Combine(backupDir, "mindtrack-backup-20990101-010101.db");
        await using (var emptyConn = new SqliteConnection($"Data Source={emptySqliteBackup};Pooling=false"))
        {
            await emptyConn.OpenAsync();
            await using var cmd = emptyConn.CreateCommand();
            cmd.CommandText = "CREATE TABLE RandomOtherTable (X INTEGER);";
            await cmd.ExecuteNonQueryAsync();
        }
        File.SetLastWriteTimeUtc(emptySqliteBackup, DateTime.UtcNow.AddMinutes(-2));

        // Newer backup file #2: corrupted bytes
        var corruptBackup = Path.Combine(backupDir, "mindtrack-backup-20990102-010101.db");
        File.WriteAllText(corruptBackup, "INVALID GARBAGE BACKUP");
        File.SetLastWriteTimeUtc(corruptBackup, DateTime.UtcNow.AddMinutes(-1));

        SqliteConnection.ClearAllPools();
        File.WriteAllText(dbPath, "PRIMARY DB CORRUPTED");

        var recovered = new SqliteUsageRepository(new SqliteConnectionFactory(options));
        await recovered.InitializeAsync();

        Assert.NotNull(recovered.RecoveryNotice);
        Assert.Contains(Path.GetFileName(validBackup), recovered.RecoveryNotice);
        var rows = await recovered.GetDailyUsageAsync(DateOnly.FromDateTime(DateTime.Now));
        Assert.Contains(rows, r => r.ExecutableName == "firefox.exe" && r.TotalActiveSeconds == 60);
    }

    [Fact]
    public async Task SqliteUsageRepository_ExclusiveLock_DoesNotDeleteOrCorruptExistingDatabase()
    {
        var dbPath = Path.Combine(_tempDir, "locked.db");
        var options = new DatabaseOptions(dbPath, Path.Combine(_tempDir, "locked_bak"));
        var repo = new SqliteUsageRepository(new SqliteConnectionFactory(options));
        await repo.InitializeAsync();
        await repo.UpsertApplicationAsync("keepme.exe", "KeepMe", null, AppCategory.Productive, DateTimeOffset.UtcNow);

        // Switch DB to rollback journal temporarily so BEGIN EXCLUSIVE blocks another reader connection cleanly
        SqliteConnection.ClearAllPools();
        await using var lockConn = new SqliteConnection($"Data Source={dbPath};Pooling=false");
        await lockConn.OpenAsync();
        await using (var pragmaCmd = lockConn.CreateCommand())
        {
            pragmaCmd.CommandText = "PRAGMA journal_mode = DELETE;";
            await pragmaCmd.ExecuteNonQueryAsync();
        }
        await using (var tx = (SqliteTransaction)await lockConn.BeginTransactionAsync())
        {
            await using var lockCmd = lockConn.CreateCommand();
            lockCmd.Transaction = tx;
            lockCmd.CommandText = "UPDATE Applications SET DisplayName = 'KeepMe';";
            await lockCmd.ExecuteNonQueryAsync();

            var repo2 = new SqliteUsageRepository(new SqliteConnectionFactory(options));
            var ex = await Assert.ThrowsAsync<SqliteException>(() => repo2.InitializeAsync());
            Assert.True(ex.SqliteErrorCode is 5 or 6); // SQLITE_BUSY / SQLITE_LOCKED
            Assert.Empty(Directory.GetFiles(_tempDir, "locked.corrupt.*.db"));
        }
        await lockConn.CloseAsync();

        // After lock releases, original data remains 100% intact
        var verifyRepo = new SqliteUsageRepository(new SqliteConnectionFactory(options));
        await verifyRepo.InitializeAsync();
        var apps = await verifyRepo.GetAllApplicationsAsync();
        Assert.Contains(apps, a => a.ExecutableName == "keepme.exe");
    }

    [Fact]
    public async Task SqliteUsageRepository_InterruptedBackup_LeavesNoPartialBackupOrTempFiles()
    {
        var options = new DatabaseOptions(Path.Combine(_tempDir, "interrupt.db"), Path.Combine(_tempDir, "interrupt_bak"));
        var repo = new SqliteUsageRepository(new SqliteConnectionFactory(options));
        await repo.InitializeAsync();

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => repo.CreateDatabaseBackupAsync(options.BackupDirectory, cts.Token));

        Assert.Empty(Directory.GetFiles(options.BackupDirectory, "mindtrack-backup-*.db"));
        Assert.Empty(Directory.GetFiles(options.BackupDirectory, "*.tmp"));
    }

    [Fact]
    public async Task DatabaseMigrator_MigrationFailure_RollsBackAtomicallyWithoutLosingExistingData()
    {
        var dbPath = Path.Combine(_tempDir, "mig_fail.db");
        await using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=false");
        await conn.OpenAsync();

        // Create V1 schema manually and insert existing user app record, then inject a conflicting column so V2 fails
        await using (var setupCmd = conn.CreateCommand())
        {
            setupCmd.CommandText = """
                CREATE TABLE SchemaMigrations (Version INTEGER PRIMARY KEY, Name TEXT NOT NULL, AppliedAtUtc TEXT NOT NULL);
                INSERT INTO SchemaMigrations (Version, Name, AppliedAtUtc) VALUES (1, '001_InitialCoreSchema', '2026-01-01T00:00:00Z');
                CREATE TABLE Applications (Id INTEGER PRIMARY KEY AUTOINCREMENT, ExecutableName TEXT NOT NULL UNIQUE, DisplayName TEXT NOT NULL, ExecutablePath TEXT NULL, Category INTEGER NOT NULL DEFAULT 0, IsCategoryUserAssigned INTEGER NOT NULL DEFAULT 0, IsExcluded INTEGER NOT NULL DEFAULT 0, FirstSeenUtc TEXT NOT NULL, LastSeenUtc TEXT NOT NULL);
                INSERT INTO Applications (ExecutableName, DisplayName, FirstSeenUtc, LastSeenUtc) VALUES ('important.exe', 'Important App', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
                CREATE TABLE FocusSessions (Id INTEGER PRIMARY KEY AUTOINCREMENT, LocalDate TEXT NOT NULL, StartUtc TEXT NOT NULL, EndUtc TEXT NULL, PlannedSeconds INTEGER NOT NULL, CompletedSeconds INTEGER NOT NULL DEFAULT 0, Objective TEXT NULL, Status INTEGER NOT NULL DEFAULT 0, Mode INTEGER NOT NULL DEFAULT 0);
                """;
            await setupCmd.ExecuteNonQueryAsync();
        }

        // Migration 2 tries to ALTER TABLE FocusSessions ADD COLUMN Mode -> fails with SQLITE_ERROR (duplicate column)
        await Assert.ThrowsAsync<SqliteException>(() => DatabaseMigrator.MigrateAsync(conn));

        // Verify transaction rolled back cleanly (V2 not recorded) and user's table & row are preserved
        await using (var checkCmd = conn.CreateCommand())
        {
            checkCmd.CommandText = "SELECT COUNT(*) FROM Applications WHERE ExecutableName = 'important.exe';";
            Assert.Equal(1L, (long)(await checkCmd.ExecuteScalarAsync())!);
        }
        await using (var verCmd = conn.CreateCommand())
        {
            verCmd.CommandText = "SELECT MAX(Version) FROM SchemaMigrations;";
            Assert.Equal(1L, (long)(await verCmd.ExecuteScalarAsync())!);
        }
    }

    [Fact]
    public void WebsiteCategorizer_NormalizeDomain_RejectsCredentialsFragmentsAndInvalidHosts()
    {
        Assert.Equal("github.com", WebsiteCategorizer.NormalizeDomain("https://user:pass@www.github.com/org/repo?token=xyz#hash"));
        Assert.Equal("github.com", WebsiteCategorizer.NormalizeDomain("user:secret@github.com/secret?a=1#frag"));
        Assert.Equal("example.org", WebsiteCategorizer.NormalizeDomain("example.org#section"));
        Assert.Equal(string.Empty, WebsiteCategorizer.NormalizeDomain("javascript:alert(1)"));
        Assert.Equal(string.Empty, WebsiteCategorizer.NormalizeDomain("not a host with spaces"));
        Assert.Equal(string.Empty, WebsiteCategorizer.NormalizeDomain("localhost"));
        Assert.Equal(string.Empty, WebsiteCategorizer.NormalizeDomain("user@"));
    }

    [Fact]
    public void BrowserBridgeServer_IsValidChromiumExtensionId_ValidatesStrictFormat()
    {
        Assert.True(BrowserBridgeServer.IsValidChromiumExtensionId(BrowserBridgeServer.DefaultPinnedExtensionId));
        Assert.False(BrowserBridgeServer.IsValidChromiumExtensionId("too-short"));
        Assert.False(BrowserBridgeServer.IsValidChromiumExtensionId("lhhbeldiebmhccdjinllhfbbdeehochq")); // 'q' outside [a-p]
        Assert.False(BrowserBridgeServer.IsValidChromiumExtensionId("*"));
        Assert.False(BrowserBridgeServer.IsValidChromiumExtensionId("lhhbeldiebmhccdjinllhfbbdeehoch*"));
    }

    [Fact]
    public async Task UsageTrackingEngine_ImmediateFlushRecovery_RestoresActiveState()
    {
        var repo = new FlakyUsageRepository { ShouldFailPersist = true };
        var settingsRepo = new InMemorySettingsRepository();
        var fg = new HealthyForegroundMonitor();
        var idle = new ConstantIdleDetector();
        var sys = new StubSystemEventMonitor();

        await using var engine = new UsageTrackingEngine(
            fg,
            idle,
            sys,
            repo,
            settingsRepo,
            new Milestone1InsightsService());

        await engine.StartAsync();
        await Task.Delay(1100);
        fg.RaiseChanged(new ForegroundAppInfo(111, "code.exe", "VS Code", null, DateTimeOffset.UtcNow));
        await Task.Delay(100);

        await engine.FlushPendingAsync();
        await engine.FlushPendingAsync();
        await engine.FlushPendingAsync();
        Assert.Equal(TrackingState.Error, engine.CurrentState);

        repo.ShouldFailPersist = false;
        await engine.FlushPendingAsync();
        Assert.Equal(TrackingState.Active, engine.CurrentState);
        Assert.True(repo.PersistedCount >= 1);
    }

    [Fact]
    public async Task SqliteUsageRepository_DeleteAllUsageHistory_ClearsBreaksAndWellbeingScoresToo()
    {
        var dbPath = Path.Combine(_tempDir, "wipe.db");
        var options = new DatabaseOptions(dbPath, Path.Combine(_tempDir, "wipe_bak"));
        var factory = new SqliteConnectionFactory(options);
        var repo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);

        await repo.InitializeAsync();
        await settingsRepo.SaveSettingsAsync(new UserSettings { DailyGoalMinutes = 180 });
        var app = await repo.UpsertApplicationAsync("vlc.exe", "VLC", null, AppCategory.Entertainment, DateTimeOffset.UtcNow);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var todayStr = today.ToString("yyyy-MM-dd");

        await repo.PersistSessionsBatchAsync([
            new UsageSession
            {
                SessionGroupId = "wipe-1",
                AppId = app.Id,
                StartUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
                EndUtc = DateTimeOffset.UtcNow,
                LocalDate = todayStr,
                LocalHour = DateTime.Now.Hour,
                ActiveSeconds = 300,
                EndReason = SessionEndReason.AppSwitched
            }
        ]);
        await wellbeingRepo.RecordBreakActionAsync(new BreakHistoryRecord
        {
            BreakKind = BreakKind.EyeCare,
            Title = "Eye Care",
            LocalDate = todayStr,
            TriggeredUtc = DateTimeOffset.UtcNow,
            ActionTaken = BreakActionTaken.Completed,
            DurationSeconds = 20
        });
        await wellbeingRepo.SaveDailyWellbeingScoreAsync(new WellbeingScoreRecord
        {
            LocalDate = todayStr,
            Score = 88,
            GoalAdherencePoints = 25,
            ProductivityPoints = 20,
            FocusPoints = 15,
            BreakPoints = 15,
            RoutinePoints = 13,
            Explanation = "Good day",
            ComputedUtc = DateTimeOffset.UtcNow
        });

        await repo.DeleteAllUsageHistoryAsync();

        Assert.Empty(await repo.GetDailyUsageAsync(today));
        Assert.Empty(await wellbeingRepo.GetBreakHistoryRangeAsync(today, today));
        Assert.Empty(await wellbeingRepo.GetWellbeingScoreHistoryAsync(today, today));
        Assert.Equal(180, (await settingsRepo.GetSettingsAsync()).DailyGoalMinutes);
    }

    [Fact]
    public async Task BrowserBridge_RealNamedPipe_ProcessesConcurrentClientsAndDrainsCleanly()
    {
        var options = new DatabaseOptions(Path.Combine(_tempDir, "realpipe.db"), Path.Combine(_tempDir, "realpipe_bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var websiteRepo = new SqliteWebsiteRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);
        await usageRepo.InitializeAsync();

        var pipeName = $"MindTrack_TestPipe_{Guid.NewGuid():N}";
        await using var bridge = new BrowserBridgeServer(
            websiteRepo,
            settingsRepo,
            wellbeingRepo,
            new DummyTracker(),
            new DummyFocusManager(),
            pipeName,
            settingsService: null,
            chromeKeyPathOverride: null,
            edgeKeyPathOverride: null,
            nativeHostExePathOverride: null,
            manifestDirectoryOverride: null,
            ipcSecretPathOverride: Path.Combine(_tempDir, "realpipe_ipc-secret.key"));

        await bridge.StartAsync();

        await settingsRepo.SaveSettingsAsync(new UserSettings { WebsiteTrackingEnabled = true });

        var clientTasks = Enumerable.Range(0, 4).Select(async idx =>
        {
            await using var client = new global::MindTrack.NativeHost.Program.PersistentPipeBridgeClient(
                pipeName,
                bridge.IpcSecretPathForTest);

            var line = await client.ForwardAsync(
                $$"""{"type":"heartbeat","domain":"site{{idx}}.com","browser":"Microsoft Edge","activeSeconds":15,"visitDelta":1}""");
            Assert.False(string.IsNullOrWhiteSpace(line));
            using var doc = JsonDocument.Parse(line);
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        });

        await Task.WhenAll(clientTasks);
        await bridge.StopAsync();

        var today = DateOnly.FromDateTime(DateTime.Now);
        var byDomain = await websiteRepo.GetTodayActiveSecondsByDomainAsync(today);
        Assert.Equal(15, byDomain["site0.com"]);
        Assert.Equal(15, byDomain["site3.com"]);
    }

    [Fact]
    public async Task SqliteUsageRepository_Realistic30DayWorkload_RemainsCompact()
    {
        var dbPath = Path.Combine(_tempDir, "workload.db");
        var options = new DatabaseOptions(dbPath, Path.Combine(_tempDir, "workload_bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var websiteRepo = new SqliteWebsiteRepository(factory);

        await usageRepo.InitializeAsync();
        var now = DateTimeOffset.UtcNow;

        var apps = new List<AppRecord>(25);
        for (var a = 0; a < 25; a++)
        {
            apps.Add(await usageRepo.UpsertApplicationAsync(
                $"app{a}.exe", $"Application {a}", $@"C:\Apps\app{a}.exe", (AppCategory)(a % 7), now));
        }

        var batch = new List<UsageSession>(500);
        for (var s = 0; s < 500; s++)
        {
            var d = DateOnly.FromDateTime(DateTime.Now).AddDays(-(s % 30));
            var app = apps[s % 25];
            batch.Add(new UsageSession
            {
                SessionGroupId = $"sim-{s}",
                AppId = app.Id,
                StartUtc = now.AddMinutes(-5),
                EndUtc = now,
                LocalDate = d.ToString("yyyy-MM-dd"),
                LocalHour = (s % 16) + 7,
                ActiveSeconds = 300,
                IdleSeconds = 15,
                EndReason = SessionEndReason.AppSwitched
            });
        }
        await usageRepo.PersistSessionsBatchAsync(batch);

        for (var w = 0; w < 20; w++)
        {
            var site = await websiteRepo.UpsertWebsiteAsync($"site{w}.example.com", AppCategory.Productive, now);
            await websiteRepo.RecordWebsiteActivityAsync(
                site.Id, DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd"), 10, 180, 3, now);
        }

        await using (var conn = await factory.OpenConnectionAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            await cmd.ExecuteNonQueryAsync();
        }

        var sizeBytes = await usageRepo.GetDatabaseSizeBytesAsync();
        _output.WriteLine($"WORKLOAD_DB_BYTES={sizeBytes}");
        Assert.InRange(sizeBytes, 4096, 512 * 1024);
    }

    [Fact]
    public async Task SettingsService_ConcurrentUpdatesAndWebsiteToggle_DoNotUndoEnginePause()
    {
        var dbPath = Path.Combine(_tempDir, "c1_settings.db");
        var options = new DatabaseOptions(dbPath, Path.Combine(_tempDir, "c1_bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var websiteRepo = new SqliteWebsiteRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);
        await usageRepo.InitializeAsync();

        using var settingsService = new SettingsService(settingsRepo);
        var fg = new HealthyForegroundMonitor();
        var idle = new ConstantIdleDetector();
        var sys = new StubSystemEventMonitor();

        await using var engine = new UsageTrackingEngine(
            fg, idle, sys, usageRepo, settingsRepo, new Milestone1InsightsService(), settingsService, websiteRepo);
        await using var bridge = new BrowserBridgeServer(
            websiteRepo, settingsRepo, wellbeingRepo, engine, new DummyFocusManager(),
            $"MindTrack_C1Pipe_{Guid.NewGuid():N}", settingsService);

        await engine.StartAsync();
        await engine.PauseAsync();
        Assert.True(engine.IsPaused);
        Assert.Equal(TrackingState.Paused, engine.CurrentState);

        // Simulate Settings changing goal & BrowserBridge changing website tracking while engine is paused.
        await settingsService.UpdateAsync(s => s.DailyGoalMinutes = 240);
        await bridge.ProcessIncomingMessageJsonAsync("""{"type":"set_enabled","enabled":true}""");

        var latest = await settingsService.GetCurrentAsync();
        Assert.False(latest.TrackingEnabled);
        Assert.Equal(240, latest.DailyGoalMinutes);
        Assert.True(latest.WebsiteTrackingEnabled);
        Assert.True(engine.IsPaused);
        Assert.Equal(TrackingState.Paused, engine.CurrentState);
    }

    [Fact]
    public async Task UsageTrackingEngine_BreakState_IsTransientAndDoesNotPersistPause()
    {
        var dbPath = Path.Combine(_tempDir, "c2_break.db");
        var options = new DatabaseOptions(dbPath, Path.Combine(_tempDir, "c2_bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        await usageRepo.InitializeAsync();

        using var settingsService = new SettingsService(settingsRepo);
        var fg = new HealthyForegroundMonitor();
        var idle = new ConstantIdleDetector();
        var sys = new StubSystemEventMonitor();

        await using var engine = new UsageTrackingEngine(
            fg, idle, sys, usageRepo, settingsRepo, new Milestone1InsightsService(), settingsService);
        await engine.StartAsync();
        Assert.Equal(TrackingState.Active, engine.CurrentState);

        await engine.StartBreakAsync(TimeSpan.FromSeconds(5));
        Assert.True(engine.IsOnBreak);
        Assert.False(engine.IsPaused);
        Assert.Equal(TrackingState.Paused, engine.CurrentState);

        // On disk, TrackingEnabled must remain true so restart/reboot after crash never leaves tracking paused.
        Assert.True((await settingsRepo.GetSettingsAsync()).TrackingEnabled);

        await engine.EndBreakAsync();
        Assert.False(engine.IsOnBreak);
        Assert.Equal(TrackingState.Active, engine.CurrentState);
    }

    [Fact]
    public async Task DeleteAllUsageHistoryAndClearWebsites_RemovesDomainAndAppLists_WithExplicitBackupChoice()
    {
        var dbPath = Path.Combine(_tempDir, "c3_delete.db");
        var backupDir = Path.Combine(_tempDir, "c3_bak");
        var options = new DatabaseOptions(dbPath, backupDir);
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var websiteRepo = new SqliteWebsiteRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);
        await usageRepo.InitializeAsync();

        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(DateTime.Now);
        var todayStr = today.ToString("yyyy-MM-dd");

        var app = await usageRepo.UpsertApplicationAsync("secretapp.exe", "Secret App", @"C:\Apps\secretapp.exe", AppCategory.Productive, now);
        await usageRepo.PersistSessionsBatchAsync([
            new UsageSession
            {
                SessionGroupId = Guid.NewGuid().ToString("N"),
                AppId = app.Id,
                StartUtc = now.AddMinutes(-5),
                EndUtc = now,
                LocalDate = todayStr,
                LocalHour = now.ToLocalTime().Hour,
                ActiveSeconds = 300,
                EndReason = SessionEndReason.AppSwitched
            }
        ]);

        var site = await websiteRepo.UpsertWebsiteAsync("example-private.org", AppCategory.Neutral, now);
        await websiteRepo.RecordWebsiteActivityAsync(site.Id, todayStr, now.ToLocalTime().Hour, 120, 1, now);
        await wellbeingRepo.UpsertLimitAsync(new UsageLimitRule
        {
            TargetType = LimitTargetType.Website,
            TargetKey = "example-private.org",
            DisplayName = "example-private.org",
            DailyLimitMinutes = 30,
            IsEnabled = true
        });

        var backupPath = await usageRepo.CreateDatabaseBackupAsync(backupDir);
        var corruptArtifact = Path.Combine(_tempDir, "c3_delete.corrupt.20261223-010101.db");
        await File.WriteAllBytesAsync(corruptArtifact, [1, 2, 3, 4]);

        // ClearWebsiteHistoryAsync must erase visited Websites rows too.
        await websiteRepo.ClearWebsiteHistoryAsync();
        Assert.Empty(await websiteRepo.GetAllWebsitesAsync());
        Assert.Empty(await websiteRepo.GetDailyWebsiteUsageAsync(today));

        // Re-seed domain, then test DeleteAllUsageHistoryAsync preserving backups & limits by default.
        await websiteRepo.UpsertWebsiteAsync("another-private.net", AppCategory.Social, now);
        await usageRepo.DeleteAllUsageHistoryAsync(deleteBackups: false, deleteLimits: false);

        Assert.Empty(await usageRepo.GetAllApplicationsAsync());
        Assert.Empty(await websiteRepo.GetAllWebsitesAsync());
        Assert.False(File.Exists(corruptArtifact));
        Assert.True(File.Exists(backupPath));
        Assert.Single(await wellbeingRepo.GetAllLimitsAsync());

        // Now test explicit deletion including backups & custom limits.
        await usageRepo.DeleteAllUsageHistoryAsync(deleteBackups: true, deleteLimits: true);
        Assert.False(File.Exists(backupPath));
        Assert.Empty(await wellbeingRepo.GetAllLimitsAsync());
    }

    [Fact]
    public async Task UsageTrackingEngine_MediaAwareIdle_RespectsKeepActiveDuringMediaSetting()
    {
        var dbPath = Path.Combine(_tempDir, "c6_media.db");
        var options = new DatabaseOptions(dbPath, Path.Combine(_tempDir, "c6_bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        await usageRepo.InitializeAsync();

        using var settingsService = new SettingsService(settingsRepo);
        var fg = new HealthyForegroundMonitor();
        var idle = new MediaAwareStubIdleDetector { SimulatedInputIdle = TimeSpan.FromSeconds(300), SimulatedMediaActive = true };
        var sys = new StubSystemEventMonitor();

        await using var engine = new UsageTrackingEngine(
            fg, idle, sys, usageRepo, settingsRepo, new Milestone1InsightsService(), settingsService);
        await engine.StartAsync();

        // Even after 300s without mouse/keyboard, media activity keeps state Active.
        Assert.Equal(TrackingState.Active, engine.CurrentState);

        // Disabling KeepActiveDuringMedia transitions cleanly to Idle on re-evaluation.
        await settingsService.UpdateAsync(s => s.KeepActiveDuringMedia = false);
        await Task.Delay(120);
        Assert.Equal(TrackingState.Idle, engine.CurrentState);

        // Real Windows hardware probe sanity check (must not throw in any Windows session).
        var realDetector = new MindTrack.Tracking.IdleDetection.Win32IdleDetector();
        _ = realDetector.IsIdle(TimeSpan.FromSeconds(1), keepActiveDuringMedia: true, Environment.ProcessId, "testhost.exe");
    }

    [Fact]
    public void SessionTimeAccumulator_MarkFlushed_PreservesDeltaAccruedBeforeClose()
    {
        var acc = new SessionTimeAccumulator(TimeZoneInfo.Utc, maxStepGap: TimeSpan.FromSeconds(60));
        var app1 = new AppRecord { Id = 1, ExecutableName = "code.exe", DisplayName = "VS Code" };
        var app2 = new AppRecord { Id = 2, ExecutableName = "chrome.exe", DisplayName = "Chrome" };

        var t0 = new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);
        long mono = 10_000_000;

        acc.AdvanceMonotonic(t0, mono, TrackingState.Active, app1);
        mono += 10 * Stopwatch.Frequency;
        acc.AdvanceMonotonic(t0.AddSeconds(10), mono, TrackingState.Active, app1);

        // Snapshot taken while slice is open at 10s
        var firstSnapshot = acc.SnapshotForFlush();
        Assert.Single(firstSnapshot);
        Assert.Equal(10, firstSnapshot[0].Snapshot.ActiveSeconds);

        // Slice grows by another 10s and closes when switching to app2 BEFORE MarkFlushed runs
        mono += 10 * Stopwatch.Frequency;
        acc.AdvanceMonotonic(t0.AddSeconds(20), mono, TrackingState.Active, app2);

        // Old MarkFlushed would have deleted the closed slice leaving 10s unpersisted; verify slice remains!
        acc.MarkFlushed(firstSnapshot);
        var secondSnapshot = acc.SnapshotForFlush();
        Assert.Single(secondSnapshot);
        Assert.Equal(20, secondSnapshot[0].Snapshot.ActiveSeconds);

        acc.MarkFlushed(secondSnapshot);
        Assert.Empty(acc.SnapshotForFlush());
    }

    [Fact]
    public void SessionTimeAccumulator_RapidSubSecondSwitches_CarryRemainderAccurately()
    {
        var acc = new SessionTimeAccumulator(TimeZoneInfo.Utc, maxStepGap: TimeSpan.FromSeconds(30));
        var app1 = new AppRecord { Id = 1, ExecutableName = "code.exe", DisplayName = "VS Code" };
        var app2 = new AppRecord { Id = 2, ExecutableName = "chrome.exe", DisplayName = "Chrome" };

        var wall = new DateTimeOffset(2026, 12, 23, 11, 0, 0, TimeSpan.Zero);
        long mono = 1_000_000;
        var stepTicks = (long)(1.9 * Stopwatch.Frequency);

        acc.AdvanceMonotonic(wall, mono, TrackingState.Active, app1);
        for (var i = 0; i < 10; i++)
        {
            wall = wall.AddSeconds(1.9);
            mono += stepTicks;
            var nextApp = i % 2 == 0 ? app2 : app1;
            acc.AdvanceMonotonic(wall, mono, TrackingState.Active, nextApp);
        }
        acc.ForceCloseCurrent(wall, mono, SessionEndReason.Shutdown);

        var items = acc.SnapshotForFlush();
        var totalActive = items.Sum(i => i.Snapshot.ActiveSeconds);
        Assert.Equal(19, totalActive);
    }

    [Fact]
    public async Task WellbeingMonitorService_ResetsBreakAfterLongAbsence_AndFiresPostMidnightBedtimeOnce()
    {
        var dbPath = Path.Combine(_tempDir, "m2_m5_wb.db");
        var options = new DatabaseOptions(dbPath, Path.Combine(_tempDir, "m2_m5_bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var websiteRepo = new SqliteWebsiteRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);
        await usageRepo.InitializeAsync();

        using var settingsService = new SettingsService(settingsRepo);
        await settingsService.UpdateAsync(s =>
        {
            s.BedtimeHour = 23;
            s.BedtimeMinute = 0;
            s.WakeUpHour = 7;
            s.WakeUpMinute = 0;
            s.BedtimeRemindersEnabled = true;
            s.ShowBreakReminders = true;
        });

        var tracker = new MutableStateTracker();
        var notifications = new RecordingNotificationService();
        // Choose 01:30 AM local time cleanly via DateTimeOffset.Now offset calculation.
        var localOffset = DateTimeOffset.Now.Offset;
        var fakeUtc = new DateTimeOffset(2026, 12, 24, 1, 30, 0, localOffset).ToUniversalTime();

        await using var monitor = new WellbeingMonitorService(
            tracker, websiteRepo, wellbeingRepo, wellbeingRepo, settingsRepo, notifications, settingsService, () => fakeUtc);
        await monitor.ReloadRulesAsync();

        var eyeRule = (await wellbeingRepo.GetAllBreakRulesAsync()).First();

        // Advance active ticks past 01:30 -> bedtime fires once even though clock is after midnight!
        await monitor.EvaluateTickAsync();
        Assert.Single(notifications.Messages);
        Assert.Contains("Bedtime", notifications.Messages[0].Title);

        // Second tick at 01:35 -> bedtime does not duplicate on same sleep night.
        fakeUtc = fakeUtc.AddMinutes(5);
        await monitor.EvaluateTickAsync();
        Assert.Single(notifications.Messages);

        // Accumulate break active seconds near interval, then simulate 3 minutes away (Locked), then return Active.
        for (var i = 0; i < (eyeRule.IntervalMinutes * 4) - 2; i++)
        {
            fakeUtc = fakeUtc.AddSeconds(15);
            await monitor.EvaluateTickAsync();
        }
        var remainingBeforeAbsence = monitor.GetBreakSecondsRemainingSnapshot()[eyeRule.Id];
        Assert.True(remainingBeforeAbsence < eyeRule.IntervalMinutes * 60);

        tracker.State = TrackingState.Locked;
        fakeUtc = fakeUtc.AddSeconds(5);
        await monitor.EvaluateTickAsync();

        fakeUtc = fakeUtc.AddMinutes(3);
        tracker.State = TrackingState.Active;
        await monitor.EvaluateTickAsync();

        var remainingAfterAbsence = monitor.GetBreakSecondsRemainingSnapshot()[eyeRule.Id];
        Assert.Equal(eyeRule.IntervalMinutes * 60, remainingAfterAbsence);
    }

    [Fact]
    public async Task FocusSessionManager_HandlesRapidStartStopRace_AndSystemLockPause()
    {
        var dbPath = Path.Combine(_tempDir, "m7_m8_focus.db");
        var options = new DatabaseOptions(dbPath, Path.Combine(_tempDir, "m7_m8_bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);
        await usageRepo.InitializeAsync();

        using var settingsService = new SettingsService(settingsRepo);
        var fg = new HealthyForegroundMonitor();
        var sys = new ToggleableSystemEventMonitor();
        var blocker = new NoOpWindowBlocker();
        var notify = new RecordingNotificationService();

        await using var manager = new FocusSessionManager(fg, blocker, wellbeingRepo, settingsRepo, notify, sys, settingsService);

        for (var i = 0; i < 15; i++)
        {
            await manager.StartFocusAsync(new FocusSessionConfig { DurationMinutes = 25, BreakMinutes = 0, Objective = $"Sprint {i}" });
            await manager.StopFocusAsync(completed: false);
        }

        await manager.StartFocusAsync(new FocusSessionConfig { DurationMinutes = 25, BreakMinutes = 0, Objective = "Lock Test" });
        Assert.True(manager.CurrentState.IsRunning);
        Assert.False(manager.CurrentState.IsPaused);

        sys.RaiseLock(true);
        Assert.True(manager.CurrentState.IsPaused);

        sys.RaiseLock(false);
        Assert.False(manager.CurrentState.IsPaused);
        await manager.StopFocusAsync(completed: false);
    }

    [Fact]
    public async Task LimitsBrowserDatesBackupRestoreAndWellbeingFixes_WorkEndToEnd()
    {
        // M3 + Minor: www normalization and raising limit re-arms alerts
        Assert.Equal("youtube.com", WebsiteCategorizer.NormalizeDomain("https://www.YouTube.com/watch?v=123"));

        var dbPath = Path.Combine(_tempDir, "stage2_e2e.db");
        var backupDir = Path.Combine(_tempDir, "stage2_bak");
        var options = new DatabaseOptions(dbPath, backupDir);
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var websiteRepo = new SqliteWebsiteRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);
        await usageRepo.InitializeAsync();

        using var settingsService = new SettingsService(settingsRepo);
        await settingsService.UpdateAsync(s => s.WebsiteTrackingEnabled = true);

        // Raising limit resets WarningStateToday
        var rule = await wellbeingRepo.UpsertLimitAsync(new UsageLimitRule
        {
            TargetType = LimitTargetType.Website,
            TargetKey = "youtube.com",
            DisplayName = "youtube.com",
            DailyLimitMinutes = 30,
            IsEnabled = true
        });
        await wellbeingRepo.UpdateLimitStateAsync(rule.Id, DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd"), 0, LimitWarningState.Reached100);

        var raised = await wellbeingRepo.UpsertLimitAsync(new UsageLimitRule
        {
            TargetType = LimitTargetType.Website,
            TargetKey = "youtube.com",
            DisplayName = "youtube.com",
            DailyLimitMinutes = 90,
            IsEnabled = true
        });
        Assert.Equal(LimitWarningState.None, raised.WarningStateToday);

        // M11: queued browser heartbeat uses observedAtUtc day/hour instead of arrival time
        await using var bridge = new BrowserBridgeServer(
            websiteRepo, settingsRepo, wellbeingRepo, new DummyTracker(), new DummyFocusManager(),
            $"MindTrack_M11Pipe_{Guid.NewGuid():N}", settingsService);
        var yesterday = DateOnly.FromDateTime(DateTime.Now).AddDays(-1);
        var yesterdayUtc = new DateTimeOffset(yesterday.Year, yesterday.Month, yesterday.Day, 15, 0, 0, DateTimeOffset.Now.Offset).ToUniversalTime();
        var msg = JsonSerializer.Serialize(new
        {
            type = "heartbeat",
            domain = "youtube.com",
            browser = "Google Chrome",
            activeSeconds = 60,
            visitDelta = 1,
            observedAtUtc = yesterdayUtc.ToString("O")
        });
        await bridge.ProcessIncomingMessageJsonAsync(msg);
        var yesterdaySites = await websiteRepo.GetDailyWebsiteUsageAsync(yesterday);
        Assert.Single(yesterdaySites);
        Assert.Equal(60, yesterdaySites[0].TotalActiveSeconds);

        // M14: Backup & Restore
        var validBackup = await usageRepo.CreateDatabaseBackupAsync(backupDir);
        await websiteRepo.ClearWebsiteHistoryAsync();
        Assert.Empty(await websiteRepo.GetDailyWebsiteUsageAsync(yesterday));
        Assert.True(await usageRepo.RestoreFromBackupAsync(validBackup));
        Assert.Single(await websiteRepo.GetDailyWebsiteUsageAsync(yesterday));

        var corruptBackup = Path.Combine(_tempDir, "not_a_db.db");
        await File.WriteAllTextAsync(corruptBackup, "corrupt content");
        Assert.False(await usageRepo.RestoreFromBackupAsync(corruptBackup));

        // M18: Zero activity score = 0 and Goal Keeper excludes incomplete today
        var emptyScore = MindTrack.Intelligence.WellbeingScore.WellbeingScoreCalculator.ComputeDailyScore(
            DateOnly.FromDateTime(DateTime.Now), 0, 21600, 0, 0, 0, 5400, 0, 0, 0);
        Assert.Equal(0, emptyScore.Score);

        var today = DateOnly.FromDateTime(DateTime.Now);
        var todayApp = await usageRepo.UpsertApplicationAsync("code.exe", "Visual Studio Code", null, AppCategory.Productive, DateTimeOffset.UtcNow);
        await usageRepo.PersistSessionsBatchAsync([
            new UsageSession
            {
                SessionGroupId = Guid.NewGuid().ToString("N"),
                AppId = todayApp.Id,
                StartUtc = DateTimeOffset.UtcNow.AddMinutes(-15),
                EndUtc = DateTimeOffset.UtcNow,
                LocalDate = today.ToString("yyyy-MM-dd"),
                LocalHour = DateTimeOffset.Now.Hour,
                ActiveSeconds = 900,
                EndReason = SessionEndReason.AppSwitched
            }
        ]);
        var gamification = new MindTrack.Intelligence.WellbeingScore.GamificationService(wellbeingRepo, usageRepo, wellbeingRepo);
        var (achievements, _, _) = await gamification.EvaluateAsync(today, await settingsService.GetCurrentAsync());
        Assert.Equal(0, achievements.First(a => a.Key == "reduced_screen_time").ProgressCurrent);
    }

    [Fact]
    public async Task UsageTrackingEngine_DashboardSnapshot_EnrichesNeutralBrowserCategoriesWithoutChangingTotal()
    {
        var dbPath = Path.Combine(_tempDir, "m10_browser_cat.db");
        var options = new DatabaseOptions(dbPath, Path.Combine(_tempDir, "m10_bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var websiteRepo = new SqliteWebsiteRepository(factory);
        await usageRepo.InitializeAsync();

        var today = DateOnly.FromDateTime(DateTime.Now);
        var todayStr = today.ToString("yyyy-MM-dd");
        var now = DateTimeOffset.UtcNow;

        var chrome = await usageRepo.UpsertApplicationAsync("chrome.exe", "Google Chrome", null, AppCategory.Neutral, now);
        await usageRepo.PersistSessionsBatchAsync([
            new UsageSession
            {
                SessionGroupId = Guid.NewGuid().ToString("N"),
                AppId = chrome.Id,
                StartUtc = now.AddMinutes(-30),
                EndUtc = now,
                LocalDate = todayStr,
                LocalHour = now.ToLocalTime().Hour,
                ActiveSeconds = 1800,
                EndReason = SessionEndReason.AppSwitched
            }
        ]);

        var yt = await websiteRepo.UpsertWebsiteAsync("youtube.com", AppCategory.Entertainment, now);
        var gh = await websiteRepo.UpsertWebsiteAsync("github.com", AppCategory.Productive, now);
        await websiteRepo.RecordWebsiteActivityAsync(yt.Id, todayStr, now.ToLocalTime().Hour, 600, 1, now);
        await websiteRepo.RecordWebsiteActivityAsync(gh.Id, todayStr, now.ToLocalTime().Hour, 600, 1, now);

        using var settingsService = new SettingsService(settingsRepo);
        await using var engine = new UsageTrackingEngine(
            new HealthyForegroundMonitor(),
            new ConstantIdleDetector(),
            new StubSystemEventMonitor(),
            usageRepo,
            settingsRepo,
            new Milestone1InsightsService(),
            settingsService,
            websiteRepo);

        var snap = await engine.GetDashboardSnapshotAsync(today);
        Assert.Equal(1800, snap.TotalActiveSeconds);
        Assert.Equal(600, snap.EntertainmentSeconds);
        Assert.Equal(600, snap.ProductiveSeconds);
        Assert.Equal(600, snap.NeutralSeconds);
    }

    [Fact]
    public async Task FirstRunOnboardingConsent_DefaultsFalseForNewInstall_TrueForUpgradesAndSettingsReset()
    {
        var freshDbPath = Path.Combine(_tempDir, "onboarding_fresh.db");
        var freshFactory = new SqliteConnectionFactory(new DatabaseOptions(freshDbPath, Path.Combine(_tempDir, "ob_bak1")));
        var freshUsage = new SqliteUsageRepository(freshFactory);
        var freshSettingsRepo = new SqliteSettingsRepository(freshFactory);
        await freshUsage.InitializeAsync();

        // Brand-new database must require explicit first-run consent before tracking starts.
        var freshSettings = await freshSettingsRepo.GetSettingsAsync();
        Assert.False(freshSettings.HasCompletedOnboarding);

        // Saving consent completes onboarding and resetting settings later preserves consent.
        using var service = new SettingsService(freshSettingsRepo);
        await service.UpdateAsync(s => s.HasCompletedOnboarding = true);
        var afterReset = await service.ResetToDefaultsAsync();
        Assert.True(afterReset.HasCompletedOnboarding);

        // Existing database with prior tracked Applications (upgrade path) does not force re-onboarding.
        var upgradeDbPath = Path.Combine(_tempDir, "onboarding_upgrade.db");
        var upgradeFactory = new SqliteConnectionFactory(new DatabaseOptions(upgradeDbPath, Path.Combine(_tempDir, "ob_bak2")));
        var upgradeUsage = new SqliteUsageRepository(upgradeFactory);
        var upgradeSettingsRepo = new SqliteSettingsRepository(upgradeFactory);
        await upgradeUsage.InitializeAsync();
        await upgradeUsage.UpsertApplicationAsync("notepad.exe", "Notepad", null, AppCategory.Neutral, DateTimeOffset.UtcNow);

        var upgradedSettings = await upgradeSettingsRepo.GetSettingsAsync();
        Assert.True(upgradedSettings.HasCompletedOnboarding);
    }

    public void Dispose()
    {
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup locks in test teardown.
        }
    }

    private sealed class FaultedHookForegroundMonitor : IForegroundMonitor
    {
        public event EventHandler<ForegroundAppInfo?>? ForegroundChanged { add { } remove { } }
        public bool IsHookActive => false;
        public string? LastError => "Simulated hook failure";
        public bool TryStart(out string? error)
        {
            error = "Simulated hook failure";
            return false;
        }
        public ForegroundAppInfo? GetCurrentForegroundApp()
            => new(77, "devenv.exe", "Visual Studio", null, DateTimeOffset.UtcNow);
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class HealthyForegroundMonitor : IForegroundMonitor
    {
        private ForegroundAppInfo? _current = new(77, "devenv.exe", "Visual Studio", null, DateTimeOffset.UtcNow);
        public event EventHandler<ForegroundAppInfo?>? ForegroundChanged;
        public event EventHandler<string>? HookFaulted;
        public bool IsHookActive { get; set; } = true;
        public string? LastError => IsHookActive ? null : "Hook faulted";
        public bool TryStart(out string? error) { error = null; IsHookActive = true; return true; }
        public ForegroundAppInfo? GetCurrentForegroundApp() => _current;
        public void RaiseChanged(ForegroundAppInfo? app) { _current = app; ForegroundChanged?.Invoke(this, app); }
        public void RaiseHookFaulted(string reason) => HookFaulted?.Invoke(this, reason);
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class ConstantIdleDetector : IIdleDetector
    {
        public TimeSpan GetTimeSinceLastInput() => TimeSpan.Zero;
        public bool IsIdle(TimeSpan threshold) => false;
    }

    private sealed class StubSystemEventMonitor : ISystemEventMonitor
    {
        public event EventHandler<bool>? SessionLockChanged { add { } remove { } }
        public event EventHandler<bool>? PowerStateChanged { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class InMemorySettingsRepository : ISettingsRepository
    {
        private UserSettings _settings = new() { TrackingEnabled = true, IdleThresholdSeconds = 120 };
        public Task<UserSettings> GetSettingsAsync(CancellationToken ct = default) => Task.FromResult(_settings);
        public Task SaveSettingsAsync(UserSettings settings, CancellationToken ct = default) { _settings = settings; return Task.CompletedTask; }
        public Task ResetAllAsync(CancellationToken ct = default) { _settings = new UserSettings(); return Task.CompletedTask; }
    }

    private sealed class FlakyUsageRepository : IUsageRepository
    {
        private readonly Dictionary<string, AppRecord> _apps = new(StringComparer.OrdinalIgnoreCase);
        public bool ShouldFailPersist { get; set; }
        public int PersistedCount { get; private set; }

        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<AppRecord> UpsertApplicationAsync(
            string executableName,
            string displayName,
            string? executablePath,
            AppCategory defaultCategory,
            DateTimeOffset seenUtc,
            CancellationToken ct = default)
        {
            if (!_apps.TryGetValue(executableName, out var app))
            {
                app = new AppRecord
                {
                    Id = _apps.Count + 1,
                    ExecutableName = executableName,
                    DisplayName = displayName,
                    ExecutablePath = executablePath,
                    Category = defaultCategory,
                    FirstSeenUtc = seenUtc,
                    LastSeenUtc = seenUtc
                };
                _apps[executableName] = app;
            }
            return Task.FromResult(app);
        }

        public Task PersistSessionsBatchAsync(IReadOnlyList<UsageSession> sessions, CancellationToken ct = default)
        {
            if (ShouldFailPersist)
                throw new IOException("Simulated disk write failure.");

            PersistedCount += sessions.Count;
            return Task.CompletedTask;
        }

        public Task UpdateApplicationCategoryAsync(long appId, AppCategory category, bool userAssigned, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateApplicationExclusionAsync(long appId, bool isExcluded, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<AppRecord>> GetAllApplicationsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<AppRecord>>(_apps.Values.ToList());
        public Task<IReadOnlyList<DailyUsageSummary>> GetDailyUsageAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DailyUsageSummary>>([]);
        public Task<IReadOnlyList<DailyUsageSummary>> GetUsageRangeAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DailyUsageSummary>>([]);
        public Task<IReadOnlyList<DailyUsageSummary>> GetApplicationDailyHistoryAsync(long appId, DateOnly fromDate, DateOnly toDate, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DailyUsageSummary>>([]);
        public Task<IReadOnlyList<UsageSession>> GetSessionsForDateAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<UsageSession>>([]);
        public Task<IReadOnlyList<HourlyActivityPoint>> GetHourlyActivityAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<HourlyActivityPoint>>([]);
        public Task<FocusSummarySnapshot> GetFocusSummaryAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult(new FocusSummarySnapshot(0, 0, 0, 5400));
        public Task<FocusSummarySnapshot> GetFocusSummaryRangeAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default) => Task.FromResult(new FocusSummarySnapshot(0, 0, 0, 5400));
        public Task<string> CreateDatabaseBackupAsync(string destinationDirectory, CancellationToken ct = default) => Task.FromResult(string.Empty);
        public Task PurgeHistoryOlderThanAsync(DateOnly cutoffDate, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAllUsageHistoryAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<long> GetDatabaseSizeBytesAsync(CancellationToken ct = default) => Task.FromResult(0L);
    }

    private sealed class DummyTracker : IUsageTracker
    {
        public TrackingState CurrentState => TrackingState.Active;
        public ForegroundAppInfo? CurrentApp => null;
        public bool IsPaused => false;
        public event EventHandler<TrackingState>? TrackingStateChanged { add { } remove { } }
        public event EventHandler<ForegroundAppInfo?>? CurrentAppChanged { add { } remove { } }
        public event EventHandler? UsageDataFlushed { add { } remove { } }
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task PauseAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ResumeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task FlushPendingAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void ReloadSettings(UserSettings settings) { }
        public void InvalidateAppCache() { }
        public Task<DashboardSnapshot> GetDashboardSnapshotAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult(new DashboardSnapshot { Date = date });
        public Task<IReadOnlyDictionary<string, long>> GetTodayActiveSecondsByAppAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DummyFocusManager : IFocusManager
    {
        public FocusRuntimeState CurrentState => new(false, false, false, 0, 0, 0, "", FocusEnforcementMode.Flexible, 0, [], []);
        public event EventHandler<FocusRuntimeState>? StateChanged { add { } remove { } }
        public event EventHandler<string>? DistractionDetected { add { } remove { } }
        public Task StartFocusAsync(FocusSessionConfig config, CancellationToken ct = default) => Task.CompletedTask;
        public void PauseFocus() { }
        public void ResumeFocus() { }
        public Task StopFocusAsync(bool completed = false, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class MediaAwareStubIdleDetector : IIdleDetector
    {
        public TimeSpan SimulatedInputIdle { get; set; }
        public bool SimulatedMediaActive { get; set; }
        public TimeSpan GetTimeSinceLastInput() => SimulatedInputIdle;
        public bool IsIdle(TimeSpan threshold) => SimulatedInputIdle >= threshold;
        public bool IsIdle(TimeSpan threshold, bool keepActiveDuringMedia, int foregroundPid, string? foregroundExe)
            => SimulatedInputIdle >= threshold && !(keepActiveDuringMedia && SimulatedMediaActive);
    }

    private sealed class MutableStateTracker : IUsageTracker
    {
        public TrackingState State { get; set; } = TrackingState.Active;
        public TrackingState CurrentState => State;
        public ForegroundAppInfo? CurrentApp => null;
        public bool IsPaused => State == TrackingState.Paused;
        public event EventHandler<TrackingState>? TrackingStateChanged { add { } remove { } }
        public event EventHandler<ForegroundAppInfo?>? CurrentAppChanged { add { } remove { } }
        public event EventHandler? UsageDataFlushed { add { } remove { } }
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task PauseAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ResumeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task FlushPendingAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void ReloadSettings(UserSettings settings) { }
        public void InvalidateAppCache() { }
        public Task<DashboardSnapshot> GetDashboardSnapshotAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult(new DashboardSnapshot { Date = date });
        public Task<IReadOnlyDictionary<string, long>> GetTodayActiveSecondsByAppAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingNotificationService : INotificationService
    {
        public List<(string Title, string Message, bool IsWarning)> Messages { get; } = [];
        public void ShowNotification(string title, string message, bool isWarning = false) => Messages.Add((title, message, isWarning));
    }

    private sealed class ToggleableSystemEventMonitor : ISystemEventMonitor
    {
        public event EventHandler<bool>? SessionLockChanged;
        public event EventHandler<bool>? PowerStateChanged;
        public void RaiseLock(bool locked) => SessionLockChanged?.Invoke(this, locked);
        public void RaisePower(bool suspended) => PowerStateChanged?.Invoke(this, suspended);
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class NoOpWindowBlocker : IWindowBlocker
    {
        public bool TryMinimizeForegroundWindow(int expectedProcessId, string executableName) => true;
    }
}
