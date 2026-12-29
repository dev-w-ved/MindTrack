using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;
using MindTrack.Data.Database;
using MindTrack.Data.Migrations;
using MindTrack.Data.Repositories;
using MindTrack.Intelligence;
using MindTrack.Tracking.SessionManager;
using MindTrack.Tracking.WindowsIntegration;
using Xunit;
using Xunit.Abstractions;

namespace MindTrack.Tests;

public sealed class FinalHardeningDurabilityAndPerfTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ITestOutputHelper _output;

    public FinalHardeningDurabilityAndPerfTests(ITestOutputHelper output)
    {
        _output = output;
        _tempDir = Path.Combine(Path.GetTempPath(), $"MindTrackFinalDurability_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task SqliteRepository_ConcurrentRepositories_PreserveAllCommittedRecords()
    {
        var dbPath = Path.Combine(_tempDir, "concurrent_repos.db");
        var options = new DatabaseOptions(dbPath, Path.Combine(_tempDir, "bak"));
        var initRepo = new SqliteUsageRepository(new SqliteConnectionFactory(options));
        await initRepo.InitializeAsync();

        var date = DateOnly.FromDateTime(DateTime.Now);
        var dateStr = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var now = DateTimeOffset.UtcNow;

        // Spawn 4 independent SqliteUsageRepository + SqliteConnectionFactory instances writing concurrently.
        var workerTasks = Enumerable.Range(0, 4).Select(async workerIdx =>
        {
            var repo = new SqliteUsageRepository(new SqliteConnectionFactory(options));
            var app = await repo.UpsertApplicationAsync(
                $"workerapp.exe",
                $"Worker App {workerIdx}",
                $@"C:\Workers\W{workerIdx}\workerapp.exe",
                AppCategory.Productive,
                now);

            for (var iter = 0; iter < 15; iter++)
            {
                await repo.PersistSessionsBatchAsync(
                [
                    new UsageSession
                    {
                        SessionGroupId = $"w{workerIdx}-g{iter}",
                        AppId = app.Id,
                        ExecutableName = app.ExecutableName,
                        DisplayName = app.DisplayName,
                        ExecutablePath = app.ExecutablePath,
                        Category = app.Category,
                        StartUtc = now.AddSeconds(-(iter + 1) * 10),
                        EndUtc = now.AddSeconds(-iter * 10),
                        LocalDate = dateStr,
                        LocalHour = now.ToLocalTime().Hour,
                        ActiveSeconds = 10,
                        IdleSeconds = 0,
                        EndReason = SessionEndReason.AppSwitched
                    }
                ]);
            }
        });

        await Task.WhenAll(workerTasks);

        var rows = await initRepo.GetDailyUsageAsync(date);
        Assert.Equal(4, rows.Count);
        Assert.Equal(600, rows.Sum(r => r.TotalActiveSeconds));
        Assert.Equal(60, rows.Sum(r => r.SessionCount));
    }

    [Fact]
    public async Task Database_MigrationAndRestore_PreserveIntegrityUnderErrors()
    {
        var dbPath = Path.Combine(_tempDir, "mig_rollback.db");
        var options = new DatabaseOptions(dbPath, Path.Combine(_tempDir, "bak_mig"));
        var factory = new SqliteConnectionFactory(options);
        var repo = new SqliteUsageRepository(factory);
        await repo.InitializeAsync();

        var app = await repo.UpsertApplicationAsync("safe.exe", "Safe App", @"C:\Safe\safe.exe", AppCategory.Productive, DateTimeOffset.UtcNow);
        var today = DateOnly.FromDateTime(DateTime.Now);
        await repo.PersistSessionsBatchAsync(
        [
            new UsageSession
            {
                SessionGroupId = "g-safe",
                AppId = app.Id,
                ExecutableName = app.ExecutableName,
                DisplayName = app.DisplayName,
                ExecutablePath = app.ExecutablePath,
                Category = app.Category,
                StartUtc = DateTimeOffset.UtcNow.AddSeconds(-90),
                EndUtc = DateTimeOffset.UtcNow,
                LocalDate = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                LocalHour = DateTimeOffset.Now.Hour,
                ActiveSeconds = 90,
                EndReason = SessionEndReason.Shutdown
            }
        ]);

        // Attempt restore from corrupt file -> MUST return false and preserve existing live 90s record + no pre-restore corruption.
        var badBackup = Path.Combine(_tempDir, "corrupt_backup.db");
        await File.WriteAllBytesAsync(badBackup, [0x01, 0x02, 0x03, 0x04, 0xFF]);
        Assert.False(await repo.RestoreFromBackupAsync(badBackup));
        Assert.False(await repo.RestoreFromBackupAsync(Path.Combine(_tempDir, "does_not_exist.db")));

        var daily = await repo.GetDailyUsageAsync(today);
        var preserved = Assert.Single(daily);
        Assert.Equal(90, preserved.TotalActiveSeconds);

        // Simulate higher unknown future schema version -> MigrateAsync rejects without destroying user data.
        await using (var conn = await factory.OpenConnectionAsync())
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO SchemaMigrations (Version, Name, AppliedAtUtc) VALUES (999, '999_Future', $ts);";
            cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAsync<NotSupportedException>(() => repo.InitializeAsync());
    }

    [Fact]
    public async Task Engine_RepeatedStartStopRestartCycles_MaintainHealthyStateAndCounts()
    {
        var dbPath = Path.Combine(_tempDir, "restart_cycles.db");
        var options = new DatabaseOptions(dbPath, Path.Combine(_tempDir, "bak_restart"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);

        var fg = new LocalStubForegroundMonitor
        {
            Current = new ForegroundAppInfo(401, "editor.exe", "Editor", @"C:\Tools\editor.exe", DateTimeOffset.UtcNow)
        };
        var idle = new LocalActiveIdleDetector();
        var sys = new LocalSystemMonitor();

        for (var cycle = 0; cycle < 4; cycle++)
        {
            await using var engine = new UsageTrackingEngine(
                fg, idle, sys, usageRepo, settingsRepo, new Milestone1InsightsService());

            await engine.StartAsync();
            var m0 = Stopwatch.GetTimestamp();
            var t0 = DateTimeOffset.UtcNow;

            await engine.EnqueueEvaluateForTestAsync(
                t0, m0, hasAppOverride: true, appOverride: fg.Current, flushImmediately: false, isBoundary: true);
            await engine.EnqueueEvaluateForTestAsync(
                t0.AddSeconds(2), m0 + 2 * Stopwatch.Frequency, hasAppOverride: false, appOverride: null, flushImmediately: false, isBoundary: false);

            var stopRes = await engine.StopWithResultAsync();
            Assert.True(stopRes.IsSuccess || stopRes.Status == FlushStatus.Empty);
            Assert.Equal(TrackingState.Stopped, engine.CurrentState);
        }

        Assert.Equal(0, fg.StartBalance);
        Assert.Equal(0, sys.StartBalance);
    }

    [Fact]
    public async Task BrowserBridge_LockOrSuspendState_SuppressesLiveHeartbeats()
    {
        var dbDir = Path.Combine(_tempDir, "lock_suppress");
        var options = new DatabaseOptions(Path.Combine(dbDir, "bridge_lock.db"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var websiteRepo = new SqliteWebsiteRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);
        await usageRepo.InitializeAsync();
        await settingsRepo.SaveSettingsAsync(new UserSettings { WebsiteTrackingEnabled = true });

        var tracker = new ConfigurableStateTracker { CurrentState = TrackingState.Locked };
        await using var bridge = new BrowserBridgeServer(
            websiteRepo,
            settingsRepo,
            wellbeingRepo,
            tracker,
            new StubFocusMgr(),
            $"MindTrack_Lock_{Guid.NewGuid():N}",
            settingsService: null,
            chromeKeyPathOverride: null,
            edgeKeyPathOverride: null,
            nativeHostExePathOverride: null,
            manifestDirectoryOverride: null,
            ipcSecretPathOverride: Path.Combine(dbDir, "ipc-secret.key"));

        // Live heartbeat while desktop is Locked MUST NOT record active time or overwrite LastDomain.
        var lockedResp = JsonDocument.Parse(await bridge.ProcessIncomingMessageJsonAsync(
            """{"type":"heartbeat","domain":"distraction.com","browser":"Google Chrome","activeSeconds":30,"visitDelta":1}"""));
        Assert.True(lockedResp.RootElement.GetProperty("ok").GetBoolean());
        Assert.Empty(await websiteRepo.GetAllWebsitesAsync());

        // Pre-lock catchup heartbeat (observed 20s before lock) IS allowed to drain buffered pre-lock seconds.
        var preLockTs = DateTimeOffset.UtcNow.AddSeconds(-20).ToString("O", CultureInfo.InvariantCulture);
        await bridge.ProcessIncomingMessageJsonAsync(
            $$"""{"type":"heartbeat","domain":"docs.microsoft.com","browser":"Google Chrome","activeSeconds":15,"visitDelta":1,"observedAtUtc":"{{preLockTs}}"}""");
        var today = DateOnly.FromDateTime(DateTime.Now);
        var rows = await websiteRepo.GetDailyWebsiteUsageAsync(today);
        Assert.Single(rows, r => r.Domain == "docs.microsoft.com" && r.TotalActiveSeconds == 15);
    }

    [Fact]
    public async Task TrackingEngine_DiagnosticsSnapshot_ReflectsQueueAndPersistenceMetrics()
    {
        var dbDir = Path.Combine(_tempDir, "diag_snapshot");
        var options = new DatabaseOptions(Path.Combine(dbDir, "diag.db"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);

        await using var engine = new UsageTrackingEngine(
            new LocalStubForegroundMonitor { Current = new ForegroundAppInfo(1, "app.exe", "App", @"C:\app.exe", DateTimeOffset.UtcNow) },
            new LocalActiveIdleDetector(),
            new LocalSystemMonitor(),
            usageRepo,
            settingsRepo,
            new Milestone1InsightsService());

        await engine.StartAsync();
        var diag = engine.GetDiagnosticsSnapshot();
        Assert.True(diag.IsStarted);
        Assert.True(diag.PersistenceHealth.IsDatabaseHealthy);
        Assert.Equal(0, diag.CriticalOverflowEvalCount);
        Assert.Equal(0, diag.ConsecutiveFlushFailures);
        await engine.StopWithResultAsync();
    }

    [Fact]
    public async Task Performance_Benchmark_AccumulatorAndSqliteBatchThroughput()
    {
        var dbDir = Path.Combine(_tempDir, "perf_bench");
        var options = new DatabaseOptions(Path.Combine(dbDir, "perf.db"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var repo = new SqliteUsageRepository(factory);
        await repo.InitializeAsync();

        var apps = new AppRecord[10];
        for (var i = 0; i < apps.Length; i++)
        {
            apps[i] = await repo.UpsertApplicationAsync(
                $"bench{i}.exe",
                $"Bench App {i}",
                $@"C:\Bench\App{i}\bench{i}.exe",
                AppCategory.Productive,
                DateTimeOffset.UtcNow);
        }

        // 1. Measure 1,000 monotonic state transitions & slice accumulation
        var acc = new SessionTimeAccumulator(TimeZoneInfo.Utc, TimeSpan.FromSeconds(120));
        var t0 = new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);
        var m0 = 1_000_000L;
        var freq = Stopwatch.Frequency;

        var memBefore = GC.GetTotalMemory(forceFullCollection: true);
        var swEval = Stopwatch.StartNew();
        for (var i = 0; i < 1000; i++)
        {
            acc.AdvanceMonotonic(
                t0.AddSeconds(i * 5),
                m0 + (i * 5L * freq),
                TrackingState.Active,
                apps[i % apps.Length]);
        }
        acc.ForceCloseCurrent(t0.AddSeconds(5000), m0 + (5000L * freq), SessionEndReason.Shutdown);
        swEval.Stop();

        var slices = acc.SnapshotForFlush().Select(x => x.Snapshot).ToList();

        // 2. Measure SQLite WAL transactional persistence in chunks of 50 slices
        var swDb = Stopwatch.StartNew();
        foreach (var chunk in slices.Chunk(50))
        {
            await repo.PersistSessionsBatchAsync(chunk);
        }
        swDb.Stop();

        var memAfter = GC.GetTotalMemory(forceFullCollection: true);
        var dbBytes = await repo.GetDatabaseSizeBytesAsync();

        _output.WriteLine($"[PerfBenchmark] 1000 state transitions elapsed={swEval.ElapsedMilliseconds}ms, generatedSlices={slices.Count}");
        _output.WriteLine($"[PerfBenchmark] {slices.Count} SQLite WAL batch commits elapsed={swDb.ElapsedMilliseconds}ms, dbSizeBytes={dbBytes}, managedDeltaBytes={memAfter - memBefore}");

        Assert.True(slices.Count >= 100);
        Assert.Equal(5000, slices.Sum(s => s.ActiveSeconds));
        Assert.True(swEval.Elapsed < TimeSpan.FromSeconds(10), $"Accumulator throughput unexpectedly slow: {swEval.Elapsed}");
        Assert.True(swDb.Elapsed < TimeSpan.FromSeconds(30), $"SQLite persistence throughput unexpectedly slow: {swDb.Elapsed}");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }
        catch { /* best-effort */ }
    }

    private sealed class LocalStubForegroundMonitor : IForegroundMonitor
    {
        public int StartBalance { get; private set; }
        public ForegroundAppInfo? Current { get; set; }
        public event EventHandler<ForegroundAppInfo?>? ForegroundChanged;
        public void RaiseChanged(ForegroundAppInfo? app) => ForegroundChanged?.Invoke(this, app);
        public ForegroundAppInfo? GetCurrentForegroundApp() => Current;
        public void Start() => StartBalance++;
        public void Stop() => StartBalance--;
        public void Dispose() { }
    }

    private sealed class LocalActiveIdleDetector : IIdleDetector
    {
        public TimeSpan GetTimeSinceLastInput() => TimeSpan.Zero;
        public bool IsIdle(TimeSpan threshold) => false;
    }

    private sealed class LocalSystemMonitor : ISystemEventMonitor
    {
        public int StartBalance { get; private set; }
        public event EventHandler<bool>? SessionLockChanged;
        public event EventHandler<bool>? PowerStateChanged;
        public void RaiseLock(bool locked) => SessionLockChanged?.Invoke(this, locked);
        public void RaisePower(bool suspended) => PowerStateChanged?.Invoke(this, suspended);
        public void Start() => StartBalance++;
        public void Stop() => StartBalance--;
        public void Dispose() { }
    }

    private sealed class ConfigurableStateTracker : IUsageTracker
    {
        public TrackingState CurrentState { get; set; } = TrackingState.Active;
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
        public Task<DashboardSnapshot> GetDashboardSnapshotAsync(DateOnly date, CancellationToken ct = default) =>
            Task.FromResult(new DashboardSnapshot { Date = date });
        public Task<IReadOnlyDictionary<string, long>> GetTodayActiveSecondsByAppAsync(DateOnly date, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubFocusMgr : IFocusManager
    {
        public FocusRuntimeState CurrentState => new(false, false, false, 0, 1500, 0, string.Empty, FocusEnforcementMode.Flexible, 0, [], []);
        public event EventHandler<FocusRuntimeState>? StateChanged { add { } remove { } }
        public event EventHandler<string>? DistractionDetected { add { } remove { } }
        public Task StartFocusAsync(FocusSessionConfig config, CancellationToken ct = default) => Task.CompletedTask;
        public void PauseFocus() { }
        public void ResumeFocus() { }
        public Task StopFocusAsync(bool completed = false, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
