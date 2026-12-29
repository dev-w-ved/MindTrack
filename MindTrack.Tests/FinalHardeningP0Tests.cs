using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;
using MindTrack.Data.Database;
using MindTrack.Data.Migrations;
using MindTrack.Data.Repositories;
using MindTrack.Intelligence;
using MindTrack.Tracking.ProcessMonitor;
using MindTrack.Tracking.SessionManager;
using Xunit;

namespace MindTrack.Tests;

public sealed class FinalHardeningP0Tests : IDisposable
{
    private readonly string _tempDir;

    public FinalHardeningP0Tests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"MindTrackFinalP0_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void Resolver_DifferentPathsWithSameExecutableName_RemainDistinct()
    {
        var probe = new FakeWindowProcessProbe()
            .WithWindow(new IntPtr(1001), 501, @"C:\TeamA\Tools\utility.exe", "Utility A")
            .WithWindow(new IntPtr(1002), 502, @"D:\VendorB\Suite\utility.exe", "Utility B")
            .WithWindow(new IntPtr(1003), 503, @"c:/TeamA/Tools/sub/../Utility.exe", "Utility A");

        var resolver = new WindowProcessResolver(probe);

        var first = resolver.ResolveFromWindow(new IntPtr(1001));
        var second = resolver.ResolveFromWindow(new IntPtr(1002));
        var firstVariant = resolver.ResolveFromWindow(new IntPtr(1003));

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotNull(firstVariant);

        Assert.Equal("utility.exe", first!.ExecutableName);
        Assert.Equal("utility.exe", second!.ExecutableName);
        Assert.NotEqual(first.EffectiveIdentityKey, second.EffectiveIdentityKey);
        Assert.NotEqual(first.ExecutablePath, second.ExecutablePath, StringComparer.OrdinalIgnoreCase);

        // Equivalent Windows path with differing casing, slashes, and dot segments resolves to same identity.
        Assert.Equal(first.EffectiveIdentityKey, firstVariant!.EffectiveIdentityKey);
        Assert.Equal(first.ExecutablePath, firstVariant.ExecutablePath, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Resolver_MissingOrInvalidExecutablePath_UsesSafeFallback()
    {
        var probe = new FakeWindowProcessProbe()
            .WithWindow(new IntPtr(2001), 601, null, null, fallbackName: "ElevatedHost.exe")
            .WithWindow(new IntPtr(2002), 602, "relative\\badtool.exe", null, fallbackName: "badtool.exe")
            .WithWindow(new IntPtr(2003), 603, "not:valid\0path\\ghost.exe", null, fallbackName: null)
            .WithWindow(new IntPtr(2004), 604, "not:valid|bad.exe", null, fallbackName: "safeproc.exe");

        var resolver = new WindowProcessResolver(probe);

        var noPath = resolver.ResolveFromWindow(new IntPtr(2001));
        var relativePath = resolver.ResolveFromWindow(new IntPtr(2002));
        var bothMissingOrInvalid = resolver.ResolveFromWindow(new IntPtr(2003));
        var invalidPathWithFallback = resolver.ResolveFromWindow(new IntPtr(2004));

        Assert.NotNull(noPath);
        Assert.Equal("elevatedhost.exe", noPath!.ExecutableName);
        Assert.Null(noPath.ExecutablePath);
        Assert.Equal("name:elevatedhost.exe", noPath.EffectiveIdentityKey);

        Assert.NotNull(relativePath);
        Assert.Equal("badtool.exe", relativePath!.ExecutableName);
        Assert.Null(relativePath.ExecutablePath);
        Assert.Equal("name:badtool.exe", relativePath.EffectiveIdentityKey);

        // When both executable path and process fallback lookup fail, resolver returns null rather than throwing.
        Assert.Null(bothMissingOrInvalid);

        Assert.NotNull(invalidPathWithFallback);
        Assert.Equal("safeproc.exe", invalidPathWithFallback!.ExecutableName);
        Assert.Null(invalidPathWithFallback.ExecutablePath);
        Assert.Equal("name:safeproc.exe", invalidPathWithFallback.EffectiveIdentityKey);
    }

    [Fact]
    public async Task Repository_DifferentApplicationsWithSameExecutableName_AreStoredSeparately()
    {
        var repo = await CreateRepositoryAsync("distinct_paths.db");
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(now.ToLocalTime().DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var appA = await repo.UpsertApplicationAsync(
            "runner.exe",
            "Build Runner",
            @"C:\CompanyA\Runner\runner.exe",
            AppCategory.Productive,
            now);

        var appB = await repo.UpsertApplicationAsync(
            "runner.exe",
            "Game Runner",
            @"D:\Games\Arcade\runner.exe",
            AppCategory.Gaming,
            now);

        var appNoPath = await repo.UpsertApplicationAsync(
            "runner.exe",
            "Unknown Runner",
            null,
            AppCategory.Neutral,
            now);

        Assert.NotEqual(appA.Id, appB.Id);
        Assert.NotEqual(appA.Id, appNoPath.Id);
        Assert.NotEqual(appB.Id, appNoPath.Id);

        await repo.PersistSessionsBatchAsync(
        [
            new UsageSession
            {
                SessionGroupId = Guid.NewGuid().ToString("N"),
                AppId = appA.Id,
                ExecutableName = appA.ExecutableName,
                DisplayName = appA.DisplayName,
                ExecutablePath = appA.ExecutablePath,
                Category = appA.Category,
                StartUtc = now.AddSeconds(-300),
                EndUtc = now,
                LocalDate = today,
                LocalHour = now.ToLocalTime().Hour,
                ActiveSeconds = 300,
                EndReason = SessionEndReason.AppSwitched
            },
            new UsageSession
            {
                SessionGroupId = Guid.NewGuid().ToString("N"),
                AppId = appB.Id,
                ExecutableName = appB.ExecutableName,
                DisplayName = appB.DisplayName,
                ExecutablePath = appB.ExecutablePath,
                Category = appB.Category,
                StartUtc = now.AddSeconds(-120),
                EndUtc = now,
                LocalDate = today,
                LocalHour = now.ToLocalTime().Hour,
                ActiveSeconds = 120,
                EndReason = SessionEndReason.AppSwitched
            }
        ]);

        var allApps = await repo.GetAllApplicationsAsync();
        Assert.Equal(3, allApps.Count(a => a.ExecutableName == "runner.exe"));

        var daily = await repo.GetDailyUsageAsync(DateOnly.ParseExact(today, "yyyy-MM-dd", CultureInfo.InvariantCulture));
        Assert.Equal(300, daily.Single(r => r.AppId == appA.Id).TotalActiveSeconds);
        Assert.Equal(120, daily.Single(r => r.AppId == appB.Id).TotalActiveSeconds);
    }

    [Fact]
    public async Task Repository_ApplicationIdentity_IsStableAcrossRepeatedUpserts()
    {
        var repo = await CreateRepositoryAsync("stable_identity.db");
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-10);

        var first = await repo.UpsertApplicationAsync(
            "Studio.EXE",
            "My Studio",
            @"C:\Tools\MyStudio\Studio.EXE",
            AppCategory.Productive,
            t0);

        // User customizes category & exclusion; subsequent equivalent path formats must keep exact same AppId & flags.
        await repo.UpdateApplicationCategoryAsync(first.Id, AppCategory.Education, userAssigned: true);
        await repo.UpdateApplicationExclusionAsync(first.Id, isExcluded: true);

        var second = await repo.UpsertApplicationAsync(
            "studio.exe",
            "Renamed Ignored",
            @"c:/tools/mystudio/./bin/../Studio.exe",
            AppCategory.Gaming,
            t0.AddMinutes(5));

        var third = await repo.UpsertApplicationAsync(
            "studio.exe",
            "Another Name",
            @"\\?\C:\Tools\MyStudio\studio.exe",
            AppCategory.Social,
            t0.AddMinutes(8));

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(first.Id, third.Id);
        Assert.Equal(first.EffectiveIdentityKey, second.EffectiveIdentityKey);
        Assert.Equal(first.EffectiveIdentityKey, third.EffectiveIdentityKey);
        Assert.Equal(AppCategory.Education, third.Category);
        Assert.True(third.IsCategoryUserAssigned);
        Assert.True(third.IsExcluded);
    }

    [Fact]
    public async Task Repository_Migration_PreservesHistoricalUsageRecords()
    {
        var dbPath = Path.Combine(_tempDir, "legacy_v4.db");
        var options = new DatabaseOptions(dbPath, Path.Combine(_tempDir, "backups_legacy"));
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(now.ToLocalTime().DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // Build an authentic pre-v5 (schema v1..v4) database with legacy unique constraint on ExecutableName.
        await using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False;Foreign Keys=True"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE SchemaMigrations (
                    Version INTEGER PRIMARY KEY,
                    Name TEXT NOT NULL,
                    AppliedAtUtc TEXT NOT NULL
                );
                CREATE TABLE Applications (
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
                CREATE TABLE UsageSessions (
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
                CREATE TABLE DailyUsage (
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
                CREATE TABLE FocusSessions (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    LocalDate TEXT NOT NULL,
                    StartUtc TEXT NOT NULL,
                    EndUtc TEXT NULL,
                    PlannedSeconds INTEGER NOT NULL,
                    CompletedSeconds INTEGER NOT NULL DEFAULT 0,
                    Objective TEXT NULL,
                    Status INTEGER NOT NULL DEFAULT 0,
                    Mode INTEGER NOT NULL DEFAULT 0,
                    BlockedAttempts INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE UserSettings (
                    Key TEXT PRIMARY KEY,
                    Value TEXT NOT NULL,
                    UpdatedUtc TEXT NOT NULL
                );
                CREATE TABLE UsageLimits (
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
                CREATE TABLE BreakRules (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Kind INTEGER NOT NULL DEFAULT 0,
                    Title TEXT NOT NULL,
                    Message TEXT NOT NULL,
                    IntervalMinutes INTEGER NOT NULL DEFAULT 20,
                    BreakDurationSeconds INTEGER NOT NULL DEFAULT 20,
                    IsEnabled INTEGER NOT NULL DEFAULT 1
                );
                CREATE TABLE BreakHistory (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    RuleId INTEGER NULL,
                    BreakKind INTEGER NOT NULL,
                    Title TEXT NOT NULL,
                    LocalDate TEXT NOT NULL,
                    TriggeredUtc TEXT NOT NULL,
                    ActionTaken INTEGER NOT NULL,
                    DurationSeconds INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE Websites (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Domain TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    DisplayName TEXT NOT NULL,
                    Category INTEGER NOT NULL DEFAULT 0,
                    IsCategoryUserAssigned INTEGER NOT NULL DEFAULT 0,
                    FirstSeenUtc TEXT NOT NULL,
                    LastSeenUtc TEXT NOT NULL
                );
                CREATE TABLE WebsiteSessions (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    SessionGroupId TEXT NOT NULL,
                    WebsiteId INTEGER NOT NULL,
                    BrowserName TEXT NOT NULL,
                    StartUtc TEXT NOT NULL,
                    EndUtc TEXT NOT NULL,
                    LocalDate TEXT NOT NULL,
                    LocalHour INTEGER NOT NULL,
                    ActiveSeconds INTEGER NOT NULL DEFAULT 0,
                    VisitCount INTEGER NOT NULL DEFAULT 0,
                    FOREIGN KEY (WebsiteId) REFERENCES Websites(Id) ON DELETE CASCADE,
                    UNIQUE (SessionGroupId, LocalDate, LocalHour)
                );
                CREATE TABLE DailyWebsiteUsage (
                    LocalDate TEXT NOT NULL,
                    WebsiteId INTEGER NOT NULL,
                    TotalActiveSeconds INTEGER NOT NULL DEFAULT 0,
                    VisitCount INTEGER NOT NULL DEFAULT 0,
                    LastVisitedUtc TEXT NOT NULL,
                    PRIMARY KEY (LocalDate, WebsiteId),
                    FOREIGN KEY (WebsiteId) REFERENCES Websites(Id) ON DELETE CASCADE
                );
                CREATE TABLE DailyWellbeingScores (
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
                CREATE TABLE Achievements (
                    Key TEXT PRIMARY KEY,
                    Title TEXT NOT NULL,
                    Description TEXT NOT NULL,
                    UnlockedUtc TEXT NULL,
                    ProgressCurrent INTEGER NOT NULL DEFAULT 0,
                    ProgressTarget INTEGER NOT NULL DEFAULT 1
                );

                INSERT INTO SchemaMigrations (Version, Name, AppliedAtUtc) VALUES
                    (1, '001_InitialCoreSchema', $now),
                    (2, '002_Milestone3FocusLimitsBreaks', $now),
                    (3, '003_Milestone4BrowserWebsites', $now),
                    (4, '004_Milestone5InsightsWellbeingRoutines', $now);

                INSERT INTO Applications (Id, ExecutableName, DisplayName, ExecutablePath, Category, IsCategoryUserAssigned, IsExcluded, FirstSeenUtc, LastSeenUtc)
                VALUES
                    (10, 'code.exe', 'Visual Studio Code', 'C:\Users\Dev\VSCode\Code.exe', 1, 1, 0, $now, $now),
                    (25, 'daemon.exe', 'Elevated Daemon', NULL, 0, 0, 0, $now, $now);

                INSERT INTO UsageSessions (SessionGroupId, AppId, StartUtc, EndUtc, LocalDate, LocalHour, ActiveSeconds, IdleSeconds, EndReason)
                VALUES
                    ('hist-1', 10, $now, $now, $today, 10, 1800, 30, 0),
                    ('hist-2', 25, $now, $now, $today, 11, 600, 0, 0);

                INSERT INTO DailyUsage (LocalDate, AppId, TotalActiveSeconds, TotalIdleSeconds, SessionCount, LongestSessionSeconds, LastUsedUtc)
                VALUES
                    ($today, 10, 1800, 30, 1, 1800, $now),
                    ($today, 25, 600, 0, 1, 600, $now);
                """;
            cmd.Parameters.AddWithValue("$now", now.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$today", today);
            await cmd.ExecuteNonQueryAsync();
        }

        // Run repository initialization (executes Migration 005)
        var factory = new SqliteConnectionFactory(options);
        var repo = new SqliteUsageRepository(factory);
        await repo.InitializeAsync();

        var apps = await repo.GetAllApplicationsAsync();
        var migratedCode = Assert.Single(apps, a => a.Id == 10);
        var migratedDaemon = Assert.Single(apps, a => a.Id == 25);

        Assert.Equal(@"path:c:\users\dev\vscode\code.exe", migratedCode.EffectiveIdentityKey);
        Assert.True(migratedCode.IsCategoryUserAssigned);
        Assert.Equal("name:daemon.exe", migratedDaemon.EffectiveIdentityKey);

        var dailyDate = DateOnly.ParseExact(today, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var daily = await repo.GetDailyUsageAsync(dailyDate);
        Assert.Equal(1800, daily.Single(d => d.AppId == 10).TotalActiveSeconds);
        Assert.Equal(600, daily.Single(d => d.AppId == 25).TotalActiveSeconds);

        var sessions = await repo.GetSessionsForDateAsync(dailyDate);
        Assert.Equal(2, sessions.Count);

        // Historical app resolves back to AppId 10; a separate installation with same executable name gets a NEW AppId > 25!
        var sameCode = await repo.UpsertApplicationAsync("code.exe", "Visual Studio Code", @"c:/users/dev/vscode/Code.exe", AppCategory.Neutral, now.AddMinutes(1));
        var otherCode = await repo.UpsertApplicationAsync("code.exe", "Other Code Editor", @"D:\OtherIDE\code.exe", AppCategory.Productive, now.AddMinutes(1));

        Assert.Equal(10, sameCode.Id);
        Assert.True(otherCode.Id > 25);
        Assert.NotEqual(sameCode.Id, otherCode.Id);
    }

    [Fact]
    public void Accumulator_DirectSwitchBetweenSameExecutableDifferentPaths_SplitsSessions()
    {
        var acc = new SessionTimeAccumulator();
        var t0 = new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);
        var m0 = 1_000_000L;
        var freq = Stopwatch.Frequency;

        var app1 = new AppRecord { Id = 1, ExecutableName = "tool.exe", DisplayName = "Tool A", ExecutablePath = @"C:\Alpha\tool.exe" };
        var app2 = new AppRecord { Id = 2, ExecutableName = "tool.exe", DisplayName = "Tool B", ExecutablePath = @"D:\Beta\tool.exe" };

        acc.AdvanceMonotonic(t0, m0, TrackingState.Active, app1);
        acc.AdvanceMonotonic(t0.AddSeconds(30), m0 + 30 * freq, TrackingState.Active, app2);
        acc.ForceCloseCurrent(t0.AddSeconds(50), m0 + 50 * freq, SessionEndReason.Shutdown);

        var items = acc.SnapshotForFlush();
        Assert.Equal(2, items.Count);
        Assert.Equal(1, items[0].Snapshot.AppId);
        Assert.Equal(30, items[0].Snapshot.ActiveSeconds);
        Assert.Equal(SessionEndReason.AppSwitched, items[0].Snapshot.EndReason);
        Assert.Equal(2, items[1].Snapshot.AppId);
        Assert.Equal(20, items[1].Snapshot.ActiveSeconds);
        Assert.NotEqual(items[0].Snapshot.SessionGroupId, items[1].Snapshot.SessionGroupId);
    }

    [Fact]
    public async Task EvaluationQueue_WhenFull_NeverSilentlyDropsCriticalBoundaryEvent()
    {
        var innerRepo = await CreateRepositoryAsync("queue_critical_preserve.db");
        var settingsRepo = CreateSettingsRepo("queue_critical_preserve.db");

        var blockerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upsertGateRepo = new InterceptingUsageRepository(innerRepo)
        {
            OnUpsertAsync = async (exe, _) =>
            {
                if (string.Equals(exe, "stall.exe", StringComparison.OrdinalIgnoreCase))
                {
                    blockerEntered.TrySetResult();
                    await releaseBlocker.Task;
                }
            }
        };

        var fg = new TestForegroundMonitor
        {
            Current = new ForegroundAppInfo(10, "init.exe", "Init", @"C:\Init\init.exe", DateTimeOffset.UtcNow)
        };
        var sys = new TestSystemMonitor();
        await using var engine = new UsageTrackingEngine(
            fg, new AlwaysActiveTestIdleDetector(), sys, upsertGateRepo, settingsRepo, new Milestone1InsightsService());

        await engine.StartAsync();

        // Stall the consumer thread deterministically.
        fg.Raise(new ForegroundAppInfo(11, "stall.exe", "Stall", @"C:\Stall\stall.exe", DateTimeOffset.UtcNow));
        await blockerEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Enqueue 65 critical boundary events interspersed with 100 ordinary periodic updates while stalled.
        var criticalTasks = new List<Task>();
        var baseNow = DateTimeOffset.UtcNow;
        var baseMono = Stopwatch.GetTimestamp();

        for (var i = 0; i < 65; i++)
        {
            criticalTasks.Add(engine.EnqueueEvaluateForTestAsync(
                baseNow.AddMilliseconds(i * 10),
                baseMono + i * 1000,
                hasAppOverride: false,
                appOverride: null,
                flushImmediately: i == 64,
                isBoundary: true));

            criticalTasks.Add(engine.EnqueueEvaluateForTestAsync(
                baseNow.AddMilliseconds(i * 10 + 5),
                baseMono + i * 1000 + 500,
                hasAppOverride: false,
                appOverride: null,
                flushImmediately: false,
                isBoundary: false));
        }

        Assert.True(engine.PendingEvalQueueCountForTest >= 65);
        Assert.True(engine.DroppedNonCriticalEvalCountForTest > 0);

        releaseBlocker.TrySetResult();
        await Task.WhenAll(criticalTasks).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, engine.CriticalOverflowEvalCountForTest);
        await engine.StopWithResultAsync();
    }

    [Fact]
    public async Task EvaluationQueue_FailedEvaluationOrFlush_PropagatesFailureToCompletionTask()
    {
        var innerRepo = await CreateRepositoryAsync("queue_fail_prop.db");
        var settingsRepo = CreateSettingsRepo("queue_fail_prop.db");
        var failUpsert = false;
        var failPersist = false;

        var faultRepo = new InterceptingUsageRepository(innerRepo)
        {
            OnUpsertAsync = (_, _) =>
            {
                if (failUpsert)
                    throw new InvalidOperationException("Simulated upsert corruption failure.");
                return Task.CompletedTask;
            },
            OnPersistBatchAsync = _ =>
            {
                if (failPersist)
                    throw new FakePermanentSqliteException(13, "database or disk is full (SQLITE_FULL)");
                return Task.CompletedTask;
            }
        };

        var fg = new TestForegroundMonitor
        {
            Current = new ForegroundAppInfo(20, "app1.exe", "App 1", @"C:\Apps\app1.exe", DateTimeOffset.UtcNow)
        };
        await using var engine = new UsageTrackingEngine(
            fg,
            new AlwaysActiveTestIdleDetector(),
            new TestSystemMonitor(),
            faultRepo,
            settingsRepo,
            new Milestone1InsightsService(),
            flushRetryBaseDelay: TimeSpan.FromMilliseconds(2));

        await engine.StartAsync();

        // Case 1: Evaluation throws -> awaited completion task MUST fault instead of returning success.
        failUpsert = true;
        var app2 = new ForegroundAppInfo(21, "app2.exe", "App 2", @"C:\Apps\app2.exe", DateTimeOffset.UtcNow);
        var evalFailTask = engine.EnqueueEvaluateForTestAsync(
            DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), hasAppOverride: true, appOverride: app2, flushImmediately: false, isBoundary: true);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await evalFailTask.WaitAsync(TimeSpan.FromSeconds(3)));

        // Case 2: Flush fails permanently during Pause/FlushImmediately -> completion task MUST fault.
        failUpsert = false;
        var t0 = DateTimeOffset.UtcNow;
        var m0 = Stopwatch.GetTimestamp();
        await engine.EnqueueEvaluateForTestAsync(t0, m0, hasAppOverride: true, appOverride: fg.Current, flushImmediately: false, isBoundary: true);

        failPersist = true;
        var flushFailTask = engine.EnqueueEvaluateForTestAsync(
            t0.AddSeconds(2),
            m0 + 2 * Stopwatch.Frequency,
            hasAppOverride: false,
            appOverride: null,
            flushImmediately: true,
            isBoundary: true);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await flushFailTask.WaitAsync(TimeSpan.FromSeconds(3)));

        failPersist = false;
        await engine.StopWithResultAsync();
    }

    [Fact]
    public async Task EvaluationQueue_PreservesSessionBoundaryOrderingUnderSaturation()
    {
        var innerRepo = await CreateRepositoryAsync("queue_boundary_order.db");
        var settingsRepo = CreateSettingsRepo("queue_boundary_order.db");

        var stallEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var trace = new List<string>();
        var traceLock = new object();

        var interceptRepo = new InterceptingUsageRepository(innerRepo)
        {
            OnUpsertAsync = async (exe, path) =>
            {
                lock (traceLock) trace.Add($"upsert:{exe}");
                if (string.Equals(exe, "stall_order.exe", StringComparison.OrdinalIgnoreCase))
                {
                    stallEntered.TrySetResult();
                    await releaseStall.Task;
                }
            },
            OnPersistBatchAsync = sessions =>
            {
                lock (traceLock)
                {
                    foreach (var s in sessions)
                        trace.Add($"persist:{s.ExecutableName}:{s.EndReason}:{s.ActiveSeconds}");
                }
                return Task.CompletedTask;
            }
        };

        var appInit = new ForegroundAppInfo(100, "init_order.exe", "Init", @"C:\Apps\init_order.exe", DateTimeOffset.UtcNow);
        var fg = new TestForegroundMonitor { Current = appInit };
        var sys = new TestSystemMonitor();
        await using var engine = new UsageTrackingEngine(
            fg, new AlwaysActiveTestIdleDetector(), sys, interceptRepo, settingsRepo, new Milestone1InsightsService());

        await engine.StartAsync();

        // Stall queue consumer on stall_order.exe
        var stallApp = new ForegroundAppInfo(101, "stall_order.exe", "Stall", @"C:\Apps\stall_order.exe", DateTimeOffset.UtcNow);
        var stallTask = engine.EnqueueEvaluateForTestAsync(
            DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), hasAppOverride: true, appOverride: stallApp, flushImmediately: false, isBoundary: true);
        await stallEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Saturate queue with 80 ordinary updates
        var now = DateTimeOffset.UtcNow;
        var mono = Stopwatch.GetTimestamp();
        for (var i = 0; i < 80; i++)
        {
            _ = engine.EnqueueEvaluateForTestAsync(
                now.AddMilliseconds(i),
                mono + i,
                hasAppOverride: false,
                appOverride: null,
                flushImmediately: false,
                isBoundary: false);
        }

        // Enqueue Boundary 1 (Pause/Flush at +5s while active on first_phase.exe) -> Boundary 2 (Resume at +6s onto second_phase.exe)
        var firstPhaseApp = new ForegroundAppInfo(102, "first_phase.exe", "First", @"C:\Apps\first_phase.exe", now.AddSeconds(1));
        var secondPhaseApp = new ForegroundAppInfo(103, "second_phase.exe", "Second", @"C:\Apps\second_phase.exe", now.AddSeconds(6));

        var b1 = engine.EnqueueEvaluateForTestAsync(
            now.AddSeconds(1),
            mono + Stopwatch.Frequency,
            hasAppOverride: true,
            appOverride: firstPhaseApp,
            flushImmediately: false,
            isBoundary: true);

        var b2 = engine.EnqueueEvaluateForTestAsync(
            now.AddSeconds(5),
            mono + 5 * Stopwatch.Frequency,
            hasAppOverride: true,
            appOverride: secondPhaseApp,
            flushImmediately: true,
            isBoundary: true);

        releaseStall.TrySetResult();
        await Task.WhenAll(stallTask, b1, b2).WaitAsync(TimeSpan.FromSeconds(5));
        await engine.StopWithResultAsync();

        var firstIdx = trace.FindIndex(x => x == "upsert:first_phase.exe");
        var secondIdx = trace.FindIndex(x => x == "upsert:second_phase.exe");
        Assert.True(firstIdx >= 0 && secondIdx > firstIdx, "Session boundaries were reordered or dropped under saturation.");
    }

    [Fact]
    public async Task EvaluationQueue_Saturation_DoesNotDeadlockAndUpdatesDiagnostics()
    {
        var innerRepo = await CreateRepositoryAsync("queue_saturation_diag.db");
        var settingsRepo = CreateSettingsRepo("queue_saturation_diag.db");

        var stallEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var stallRepo = new InterceptingUsageRepository(innerRepo)
        {
            OnUpsertAsync = async (exe, _) =>
            {
                if (string.Equals(exe, "wedge.exe", StringComparison.OrdinalIgnoreCase))
                {
                    stallEntered.TrySetResult();
                    await releaseStall.Task;
                }
            }
        };

        var fg = new TestForegroundMonitor
        {
            Current = new ForegroundAppInfo(301, "base.exe", "Base", @"C:\Apps\base.exe", DateTimeOffset.UtcNow)
        };
        await using var engine = new UsageTrackingEngine(
            fg, new AlwaysActiveTestIdleDetector(), new TestSystemMonitor(), stallRepo, settingsRepo, new Milestone1InsightsService());

        await engine.StartAsync();
        fg.Raise(new ForegroundAppInfo(302, "wedge.exe", "Wedge", @"C:\Apps\wedge.exe", DateTimeOffset.UtcNow));
        await stallEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Drive 300 mixed + critical events beyond hard cap (64 + 192 = 256) across parallel producers.
        var allTasks = new List<Task>();
        var now = DateTimeOffset.UtcNow;
        var mono = Stopwatch.GetTimestamp();
        for (var i = 0; i < 300; i++)
        {
            var t = engine.EnqueueEvaluateForTestAsync(
                now.AddMilliseconds(i),
                mono + i * 100,
                hasAppOverride: false,
                appOverride: null,
                flushImmediately: i % 2 == 0,
                isBoundary: true);
            allTasks.Add(t);
        }

        // Non-blocking invariant: queue stays strictly bounded and overflow counters record saturation without deadlocking.
        Assert.InRange(engine.PendingEvalQueueCountForTest, 1, 256);
        Assert.True(engine.CriticalOverflowEvalCountForTest > 0);

        // Drain gracefully and confirm overflow tasks failed cleanly while admitted tasks complete.
        releaseStall.TrySetResult();
        var whenAllTask = Task.WhenAll(allTasks);
        var finishedInTime = await Task.WhenAny(whenAllTask, Task.Delay(TimeSpan.FromSeconds(5))) == whenAllTask;
        Assert.True(finishedInTime, "Producer/consumer deadlocked or hung while draining saturated queue.");
        Assert.Contains(allTasks, t => t.IsFaulted);

        await engine.StopWithResultAsync();
    }

    [Fact]
    public void Accumulator_ForwardWallClockJump_DoesNotInflateDuration()
    {
        var acc = new SessionTimeAccumulator(TimeZoneInfo.Utc, TimeSpan.FromSeconds(120));
        var app1 = new AppRecord { Id = 1, ExecutableName = "code.exe", DisplayName = "VS Code", ExecutablePath = @"C:\Apps\code.exe" };
        var app2 = new AppRecord { Id = 2, ExecutableName = "wt.exe", DisplayName = "Terminal", ExecutablePath = @"C:\Apps\wt.exe" };

        var t0 = new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);
        var m0 = 1_000_000L;
        var freq = Stopwatch.Frequency;

        acc.AdvanceMonotonic(t0, m0, TrackingState.Active, app1);

        // System clock jumps forward +4 hours while only 12s of monotonic time elapse.
        var jumpedWall = t0.AddHours(4).AddSeconds(12);
        var m1 = m0 + 12 * freq;
        acc.AdvanceMonotonic(jumpedWall, m1, TrackingState.Active, app1);

        // Next 8s tick on same app continues accumulating accurately without inflation.
        var m2 = m1 + 8 * freq;
        acc.AdvanceMonotonic(jumpedWall.AddSeconds(8), m2, TrackingState.Active, app1);

        // Switch app on new wall clock, verify new session cleanly picks up new wall anchor without losing old duration.
        var m3 = m2 + 5 * freq;
        acc.AdvanceMonotonic(jumpedWall.AddSeconds(13), m3, TrackingState.Active, app2);
        acc.ForceCloseCurrent(jumpedWall.AddSeconds(18), m3 + 5 * freq, SessionEndReason.Shutdown);

        var flushed = acc.SnapshotForFlush();
        var app1Total = flushed.Where(x => x.Snapshot.AppId == 1).Sum(x => x.Snapshot.ActiveSeconds);
        var app2Total = flushed.Where(x => x.Snapshot.AppId == 2).Sum(x => x.Snapshot.ActiveSeconds);

        Assert.Equal(25, app1Total);
        Assert.Equal(5, app2Total);
        Assert.All(flushed, s => Assert.True(s.Snapshot.EndUtc >= s.Snapshot.StartUtc));
    }

    [Fact]
    public void Accumulator_BackwardWallClockJump_PreservesElapsedDurationWithoutCorruption()
    {
        var acc = new SessionTimeAccumulator(TimeZoneInfo.Utc, TimeSpan.FromSeconds(120));
        var app = new AppRecord { Id = 1, ExecutableName = "rider64.exe", DisplayName = "Rider", ExecutablePath = @"C:\Apps\rider64.exe" };

        var t0 = new DateTimeOffset(2026, 12, 27, 0, 5, 0, TimeSpan.Zero);
        var m0 = 5_000_000L;
        var freq = Stopwatch.Frequency;

        acc.AdvanceMonotonic(t0, m0, TrackingState.Active, app);

        var m1 = m0 + 25 * freq;
        acc.AdvanceMonotonic(t0.AddSeconds(25), m1, TrackingState.Active, app);

        // NTP/manual clock shifts BACKWARD by 2 hours across midnight while +15 monotonic seconds pass.
        var backWall = t0.AddHours(-2).AddSeconds(40);
        var m2 = m1 + 15 * freq;
        acc.AdvanceMonotonic(backWall, m2, TrackingState.Active, app);
        acc.ForceCloseCurrent(backWall.AddSeconds(10), m2 + 10 * freq, SessionEndReason.Shutdown);

        var flushed = acc.SnapshotForFlush();
        Assert.Equal(50, flushed.Sum(x => x.Snapshot.ActiveSeconds));
        // Active session stays monotonically coherent on 2026-12-27 rather than corrupting previous date backwards.
        Assert.All(flushed, item =>
        {
            Assert.Equal("2026-12-27", item.Snapshot.LocalDate);
            Assert.Equal(0, item.Snapshot.LocalHour);
            Assert.True(item.Snapshot.EndUtc >= item.Snapshot.StartUtc);
        });
    }

    [Fact]
    public void Accumulator_MidnightBoundary_SplitsIntoTwoLocalDates()
    {
        var tokyo = TimeZoneInfo.CreateCustomTimeZone("JST_Test", TimeSpan.FromHours(9), "JST", "JST");
        var acc = new SessionTimeAccumulator(tokyo, TimeSpan.FromSeconds(120));
        var app = new AppRecord { Id = 1, ExecutableName = "code.exe", DisplayName = "VS Code", ExecutablePath = @"C:\Apps\code.exe" };

        // 2026-12-26 23:59:20 +09:00 == 2026-12-26 14:59:20Z
        var t0 = new DateTimeOffset(2026, 12, 26, 14, 59, 20, TimeSpan.Zero);
        var m0 = 2_000_000L;
        var freq = Stopwatch.Frequency;

        acc.AdvanceMonotonic(t0, m0, TrackingState.Active, app);
        acc.AdvanceMonotonic(t0.AddSeconds(70), m0 + 70 * freq, TrackingState.Active, app);
        acc.ForceCloseCurrent(t0.AddSeconds(70), m0 + 70 * freq, SessionEndReason.Shutdown);

        var flushed = acc.SnapshotForFlush();
        Assert.Equal(2, flushed.Count);
        Assert.Equal("2026-12-26", flushed[0].Snapshot.LocalDate);
        Assert.Equal(23, flushed[0].Snapshot.LocalHour);
        Assert.Equal(40, flushed[0].Snapshot.ActiveSeconds);
        Assert.Equal(SessionEndReason.MidnightSplit, flushed[0].Snapshot.EndReason);

        Assert.Equal("2026-12-27", flushed[1].Snapshot.LocalDate);
        Assert.Equal(0, flushed[1].Snapshot.LocalHour);
        Assert.Equal(30, flushed[1].Snapshot.ActiveSeconds);
        Assert.Equal(flushed[0].Snapshot.SessionGroupId, flushed[1].Snapshot.SessionGroupId);
    }

    [Fact]
    public void Accumulator_DstTransitionAndTimeZoneChange_AttributesTimeAccurately()
    {
        var freq = Stopwatch.Frequency;
        var app = new AppRecord { Id = 1, ExecutableName = "code.exe", DisplayName = "VS Code", ExecutablePath = @"C:\Apps\code.exe" };

        // 1. Custom half-hour DST spring-forward at 01:30 (+10:30 -> +11:00) on 2026-10-04
        var adjustment = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            new DateTime(2026, 1, 1),
            new DateTime(2026, 12, 31),
            TimeSpan.FromMinutes(30),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 1, 30, 0), 10, 1, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday));
        var halfHourDstTz = TimeZoneInfo.CreateCustomTimeZone(
            "HalfHourDst", TimeSpan.FromHours(10.5), "HalfHour", "HalfHour Std", "HalfHour Dst", [adjustment]);

        var springAcc = new SessionTimeAccumulator(halfHourDstTz, TimeSpan.FromSeconds(120));
        // 2026-10-04 01:29:40 +10:30 == 2026-10-03 14:59:40Z; after 20s -> 01:30:00 jumps to 02:00:00 +11:00!
        var springUtc = new DateTimeOffset(2026, 10, 3, 14, 59, 40, TimeSpan.Zero);
        long mono = 10_000_000;
        springAcc.AdvanceMonotonic(springUtc, mono, TrackingState.Active, app);
        springAcc.AdvanceMonotonic(springUtc.AddSeconds(50), mono + 50 * freq, TrackingState.Active, app);
        springAcc.ForceCloseCurrent(springUtc.AddSeconds(50), mono + 50 * freq, SessionEndReason.Shutdown);

        var springFlushed = springAcc.SnapshotForFlush();
        Assert.Equal(2, springFlushed.Count);
        Assert.Equal(1, springFlushed[0].Snapshot.LocalHour);
        Assert.Equal(20, springFlushed[0].Snapshot.ActiveSeconds);
        Assert.Equal(2, springFlushed[1].Snapshot.LocalHour);
        Assert.Equal(30, springFlushed[1].Snapshot.ActiveSeconds);

        // 2. Runtime timezone change mid-session (UTC -> UTC-05:00) splits cleanly into new local hour without losing time
        var activeTz = TimeZoneInfo.Utc;
        var tzSwitchAcc = new SessionTimeAccumulator(maxStepGap: TimeSpan.FromSeconds(120), timeZoneProvider: () => activeTz);
        var switchUtc = new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);
        mono = 20_000_000;

        tzSwitchAcc.AdvanceMonotonic(switchUtc, mono, TrackingState.Active, app);
        tzSwitchAcc.AdvanceMonotonic(switchUtc.AddSeconds(15), mono + 15 * freq, TrackingState.Active, app);

        activeTz = TimeZoneInfo.CreateCustomTimeZone("EST_Test", TimeSpan.FromHours(-5), "EST", "EST");
        tzSwitchAcc.AdvanceMonotonic(switchUtc.AddSeconds(30), mono + 30 * freq, TrackingState.Active, app);
        tzSwitchAcc.ForceCloseCurrent(switchUtc.AddSeconds(30), mono + 30 * freq, SessionEndReason.Shutdown);

        var switched = tzSwitchAcc.SnapshotForFlush();
        Assert.Equal(2, switched.Count);
        Assert.Contains(switched, s => s.Snapshot.LocalHour == 10 && s.Snapshot.ActiveSeconds == 15);
        Assert.Contains(switched, s => s.Snapshot.LocalHour == 5 && s.Snapshot.ActiveSeconds == 15);
    }

    [Fact]
    public async Task RecoveryJournal_ModifiedContentWithIdenticalAggregates_IsNotDeduplicated()
    {
        var dbDir = Path.Combine(_tempDir, "journal_dedup_hash");
        var options = new DatabaseOptions(Path.Combine(dbDir, "dedup.db"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        await usageRepo.InitializeAsync();

        var fg = new TestForegroundMonitor
        {
            Current = new ForegroundAppInfo(10, "a.exe", "App A", @"C:\Apps\a.exe", DateTimeOffset.UtcNow)
        };
        var recoveryDir = Path.Combine(_tempDir, "recovery_hash");
        await using var engine = new UsageTrackingEngine(
            fg, new AlwaysActiveTestIdleDetector(), new TestSystemMonitor(), usageRepo, settingsRepo, new Milestone1InsightsService(),
            recoveryDirectory: recoveryDir);

        var now = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var batch1 = new[]
        {
            new UsageSession
            {
                SessionGroupId = "g1",
                AppId = 1,
                ExecutableName = "a.exe",
                DisplayName = "App A",
                ExecutablePath = @"C:\Apps\a.exe",
                Category = AppCategory.Productive,
                StartUtc = now.AddSeconds(-60),
                EndUtc = now,
                LocalDate = "2026-12-26",
                LocalHour = 12,
                ActiveSeconds = 60,
                IdleSeconds = 10,
                EndReason = SessionEndReason.AppSwitched
            },
            new UsageSession
            {
                SessionGroupId = "g2",
                AppId = 2,
                ExecutableName = "b.exe",
                DisplayName = "App B",
                ExecutablePath = @"C:\Apps\b.exe",
                Category = AppCategory.Neutral,
                StartUtc = now.AddSeconds(-40),
                EndUtc = now,
                LocalDate = "2026-12-26",
                LocalHour = 12,
                ActiveSeconds = 40,
                IdleSeconds = 5,
                EndReason = SessionEndReason.Checkpoint
            }
        };

        // Batch 2 has IDENTICAL (Count=2, Sum(Active)=100, Sum(Idle)=15, MaxEndUtc=now) aggregate tuple,
        // but different breakdown and different second application!
        var batch2 = new[]
        {
            new UsageSession
            {
                SessionGroupId = "g1",
                AppId = 1,
                ExecutableName = "a.exe",
                DisplayName = "App A",
                ExecutablePath = @"C:\Apps\a.exe",
                Category = AppCategory.Productive,
                StartUtc = now.AddSeconds(-60),
                EndUtc = now,
                LocalDate = "2026-12-26",
                LocalHour = 12,
                ActiveSeconds = 50,
                IdleSeconds = 12,
                EndReason = SessionEndReason.AppSwitched,
                AllowMetricOverwrite = true
            },
            new UsageSession
            {
                SessionGroupId = "g3",
                AppId = 3,
                ExecutableName = "c.exe",
                DisplayName = "App C",
                ExecutablePath = @"C:\Apps\c.exe",
                Category = AppCategory.Education,
                StartUtc = now.AddSeconds(-50),
                EndUtc = now,
                LocalDate = "2026-12-26",
                LocalHour = 12,
                ActiveSeconds = 50,
                IdleSeconds = 3,
                EndReason = SessionEndReason.Checkpoint
            }
        };

        var res1 = engine.PersistRuntimeFailureJournalForTest(batch1);
        Assert.True(res1.JournaledToDisk);

        var res2 = engine.PersistRuntimeFailureJournalForTest(batch2);
        Assert.True(res2.JournaledToDisk);

        var journal = new SessionRecoveryJournal(recoveryDir);
        var (entries, preservedInvalid) = journal.LoadForRecovery();
        Assert.False(preservedInvalid);
        Assert.Contains(entries, e => e.SessionGroupId == "g3" && e.ExecutableName == "c.exe" && e.ActiveSeconds == 50);
        Assert.Equal(50, entries.Single(e => e.SessionGroupId == "g1").ActiveSeconds);
    }

    private async Task<SqliteUsageRepository> CreateRepositoryAsync(string dbName)
    {
        var dbPath = Path.Combine(_tempDir, dbName);
        var options = new DatabaseOptions(dbPath, Path.Combine(_tempDir, "backups"));
        var factory = new SqliteConnectionFactory(options);
        var repo = new SqliteUsageRepository(factory);
        await repo.InitializeAsync();
        return repo;
    }

    private SqliteSettingsRepository CreateSettingsRepo(string dbName)
    {
        var dbPath = Path.Combine(_tempDir, dbName);
        var options = new DatabaseOptions(dbPath, Path.Combine(_tempDir, "backups"));
        return new SqliteSettingsRepository(new SqliteConnectionFactory(options));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private sealed class FakeWindowProcessProbe : IWindowProcessSystemProbe
    {
        private readonly Dictionary<IntPtr, (uint Pid, string? Path, string? FileDesc, string? FallbackName, string? Pfn)> _windows = [];

        public FakeWindowProcessProbe WithWindow(
            IntPtr hwnd,
            uint pid,
            string? path,
            string? fileDesc,
            string? fallbackName = null,
            string? pfn = null)
        {
            _windows[hwnd] = (pid, path, fileDesc, fallbackName, pfn);
            return this;
        }

        public bool IsValidWindow(IntPtr hwnd) => _windows.ContainsKey(hwnd);

        public uint GetWindowProcessId(IntPtr hwnd) =>
            _windows.TryGetValue(hwnd, out var info) ? info.Pid : 0;

        public string? TryGetExecutablePath(uint pid) =>
            _windows.Values.FirstOrDefault(v => v.Pid == pid).Path;

        public string? TryGetPackageFamilyName(uint pid) =>
            _windows.Values.FirstOrDefault(v => v.Pid == pid).Pfn;

        public string? TryGetFallbackProcessName(uint pid) =>
            _windows.Values.FirstOrDefault(v => v.Pid == pid).FallbackName;

        public uint ResolveUwpChildProcessId(IntPtr parentHwnd, uint hostPid, int ownProcessId) => 0;

        public string? GetFileDescription(string? exePath) =>
            _windows.Values.FirstOrDefault(v => string.Equals(v.Path, exePath, StringComparison.OrdinalIgnoreCase)).FileDesc;
    }

    private sealed class TestForegroundMonitor : IForegroundMonitor
    {
        public ForegroundAppInfo? Current { get; set; }
        public event EventHandler<ForegroundAppInfo?>? ForegroundChanged;
        public ForegroundAppInfo? GetCurrentForegroundApp() => Current;
        public void Start() { }
        public void Stop() { }
        public void Raise(ForegroundAppInfo? app)
        {
            Current = app;
            ForegroundChanged?.Invoke(this, app);
        }
        public void Dispose() { }
    }

    private sealed class AlwaysActiveTestIdleDetector : IIdleDetector
    {
        public TimeSpan GetTimeSinceLastInput() => TimeSpan.Zero;
        public bool IsIdle(TimeSpan threshold) => false;
    }

    private sealed class TestSystemMonitor : ISystemEventMonitor
    {
        public event EventHandler<bool>? SessionLockChanged;
        public event EventHandler<bool>? PowerStateChanged;
        public void RaiseLock(bool locked) => SessionLockChanged?.Invoke(this, locked);
        public void RaisePower(bool suspended) => PowerStateChanged?.Invoke(this, suspended);
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class FakePermanentSqliteException(int sqliteCode, string message) : DbException(message)
    {
        public int SqliteErrorCode { get; } = sqliteCode;
    }

    private sealed class InterceptingUsageRepository : IUsageRepository
    {
        private readonly SqliteUsageRepository _inner;

        public InterceptingUsageRepository(SqliteUsageRepository inner)
        {
            _inner = inner;
        }

        public Func<string, string?, Task>? OnUpsertAsync { get; set; }
        public Func<IReadOnlyList<UsageSession>, Task>? OnPersistBatchAsync { get; set; }

        public string? DatabaseDirectory => _inner.DatabaseDirectory;
        public Task InitializeAsync(CancellationToken ct = default) => _inner.InitializeAsync(ct);

        public async Task<AppRecord> UpsertApplicationAsync(
            string executableName,
            string displayName,
            string? executablePath,
            AppCategory defaultCategory,
            DateTimeOffset seenUtc,
            CancellationToken ct = default)
        {
            if (OnUpsertAsync is not null)
                await OnUpsertAsync(executableName, executablePath).ConfigureAwait(false);
            return await _inner.UpsertApplicationAsync(executableName, displayName, executablePath, defaultCategory, seenUtc, ct).ConfigureAwait(false);
        }

        public async Task<AppRecord> UpsertApplicationAsync(
            string executableName,
            string displayName,
            string? executablePath,
            AppCategory defaultCategory,
            DateTimeOffset seenUtc,
            string? packageFamilyName,
            CancellationToken ct = default)
        {
            if (OnUpsertAsync is not null)
                await OnUpsertAsync(executableName, executablePath).ConfigureAwait(false);
            return await _inner.UpsertApplicationAsync(executableName, displayName, executablePath, defaultCategory, seenUtc, packageFamilyName, ct).ConfigureAwait(false);
        }

        public Task UpdateApplicationCategoryAsync(long appId, AppCategory category, bool userAssigned, CancellationToken ct = default)
            => _inner.UpdateApplicationCategoryAsync(appId, category, userAssigned, ct);
        public Task UpdateApplicationExclusionAsync(long appId, bool isExcluded, CancellationToken ct = default)
            => _inner.UpdateApplicationExclusionAsync(appId, isExcluded, ct);
        public Task<IReadOnlyList<AppRecord>> GetAllApplicationsAsync(CancellationToken ct = default)
            => _inner.GetAllApplicationsAsync(ct);

        public async Task PersistSessionsBatchAsync(IReadOnlyList<UsageSession> sessions, CancellationToken ct = default)
        {
            if (OnPersistBatchAsync is not null)
                await OnPersistBatchAsync(sessions).ConfigureAwait(false);
            await _inner.PersistSessionsBatchAsync(sessions, ct).ConfigureAwait(false);
        }

        public Task<IReadOnlyList<DailyUsageSummary>> GetDailyUsageAsync(DateOnly date, CancellationToken ct = default)
            => _inner.GetDailyUsageAsync(date, ct);
        public Task<IReadOnlyList<DailyUsageSummary>> GetUsageRangeAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default)
            => _inner.GetUsageRangeAsync(fromDate, toDate, ct);
        public Task<IReadOnlyList<DailyUsageSummary>> GetApplicationDailyHistoryAsync(long appId, DateOnly fromDate, DateOnly toDate, CancellationToken ct = default)
            => _inner.GetApplicationDailyHistoryAsync(appId, fromDate, toDate, ct);
        public Task<IReadOnlyList<UsageSession>> GetSessionsForDateAsync(DateOnly date, CancellationToken ct = default)
            => _inner.GetSessionsForDateAsync(date, ct);
        public Task<IReadOnlyList<HourlyActivityPoint>> GetHourlyActivityAsync(DateOnly date, CancellationToken ct = default)
            => _inner.GetHourlyActivityAsync(date, ct);
        public Task<FocusSummarySnapshot> GetFocusSummaryAsync(DateOnly date, CancellationToken ct = default)
            => _inner.GetFocusSummaryAsync(date, ct);
        public Task<FocusSummarySnapshot> GetFocusSummaryRangeAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default)
            => _inner.GetFocusSummaryRangeAsync(fromDate, toDate, ct);
        public Task<string> CreateDatabaseBackupAsync(string destinationDirectory, CancellationToken ct = default)
            => _inner.CreateDatabaseBackupAsync(destinationDirectory, ct);
        public Task PurgeHistoryOlderThanAsync(DateOnly cutoffDate, CancellationToken ct = default)
            => _inner.PurgeHistoryOlderThanAsync(cutoffDate, ct);
        public Task DeleteAllUsageHistoryAsync(CancellationToken ct = default)
            => _inner.DeleteAllUsageHistoryAsync(ct);
        public Task<long> GetDatabaseSizeBytesAsync(CancellationToken ct = default)
            => _inner.GetDatabaseSizeBytesAsync(ct);
    }
}
