using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using MindTrack.App;
using MindTrack.App.Services;
using MindTrack.App.ViewModels;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;
using MindTrack.Data.Database;
using MindTrack.Data.Repositories;
using MindTrack.Intelligence;
using MindTrack.Intelligence.Analytics;
using MindTrack.Intelligence.Predictions;
using MindTrack.Intelligence.WellbeingScore;
using MindTrack.Tracking.ForegroundMonitor;
using MindTrack.Tracking.ProcessMonitor;
using MindTrack.Tracking.SessionManager;
using Xunit;

namespace MindTrack.Tests;

public sealed class Phase3TrackingAndLifecycleTests : IDisposable
{
    private readonly string _tempDir;

    public Phase3TrackingAndLifecycleTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"MindTrackPhase3_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    // -------------------------------------------------------------------------
    // F-04: SessionTimeAccumulator scheduling delays vs confirmed suspension
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(5, GapClassification.NormalElapsed)]
    [InlineData(15, GapClassification.NormalElapsed)]
    [InlineData(30, GapClassification.SchedulingDelay)]
    [InlineData(60, GapClassification.SchedulingDelay)]
    public void F04_DefaultAccumulator_PreservesLegitimateSchedulingDelaysUpToMaxGap(
        int delaySeconds,
        GapClassification expectedClassification)
    {
        var acc = new SessionTimeAccumulator(TimeZoneInfo.Utc);
        var app = new AppRecord { Id = 1, ExecutableName = "code.exe", DisplayName = "VS Code" };
        var wall0 = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        long mono0 = 1_000_000;

        acc.AdvanceMonotonic(wall0, mono0, TrackingState.Active, app);

        var wall1 = wall0.AddSeconds(delaySeconds);
        var mono1 = mono0 + (delaySeconds * Stopwatch.Frequency);
        acc.AdvanceMonotonic(wall1, mono1, TrackingState.Active, app);
        acc.ForceCloseCurrent(wall1, mono1, SessionEndReason.Shutdown);

        Assert.Equal(expectedClassification, acc.LastGapClassification);
        Assert.Equal(0, acc.UnattributedGapSeconds);

        var snapshot = Assert.Single(acc.SnapshotForFlush());
        Assert.Equal(delaySeconds, snapshot.Snapshot.ActiveSeconds);
    }

    [Fact]
    public void F04_ConfirmedSleepAndResume_ZeroSleepDurationAndTracksUnknownLongGap()
    {
        var acc = new SessionTimeAccumulator(TimeZoneInfo.Utc);
        var app = new AppRecord { Id = 1, ExecutableName = "brave.exe", DisplayName = "Brave" };
        var wall = new DateTimeOffset(2026, 12, 25, 11, 0, 0, TimeSpan.Zero);
        long mono = 5_000_000;

        acc.AdvanceMonotonic(wall, mono, TrackingState.Active, app);

        wall = wall.AddSeconds(10);
        mono += 10 * Stopwatch.Frequency;
        acc.AdvanceMonotonic(wall, mono, TrackingState.Suspended, null);

        // 2 hours pass while Windows is suspended; on resume ResetMonotonicAnchor sets clean baseline
        wall = wall.AddHours(2);
        mono += 7200 * Stopwatch.Frequency;
        acc.ResetMonotonicAnchor(wall, mono);
        Assert.Equal(GapClassification.ConfirmedSuspension, acc.LastGapClassification);

        acc.AdvanceMonotonic(wall, mono, TrackingState.Active, app);
        wall = wall.AddSeconds(20);
        mono += 20 * Stopwatch.Frequency;
        acc.AdvanceMonotonic(wall, mono, TrackingState.Active, app);

        var totalActiveBeforeGap = acc.SnapshotForFlush().Sum(x => x.Snapshot.ActiveSeconds);
        Assert.Equal(30, totalActiveBeforeGap);
        Assert.Equal(0, acc.UnattributedGapSeconds);

        // Now simulate an abrupt unnotified 10-minute gap while app was open -> clamped to DefaultMaxStepGap (120s), remainder recorded as unknown
        wall = wall.AddMinutes(10);
        mono += 600 * Stopwatch.Frequency;
        acc.AdvanceMonotonic(wall, mono, TrackingState.Active, app);
        wall = wall.AddSeconds(5);
        mono += 5 * Stopwatch.Frequency;
        acc.AdvanceMonotonic(wall, mono, TrackingState.Active, app);
        acc.ForceCloseCurrent(wall, mono, SessionEndReason.Shutdown);

        var finalActive = acc.SnapshotForFlush().Sum(x => x.Snapshot.ActiveSeconds);
        Assert.Equal(155, finalActive); // 30 + 120 + 5
        Assert.True(acc.UnattributedGapSeconds >= 480);
    }

    // -------------------------------------------------------------------------
    // F-05: WellbeingMonitorService concurrent Start / Stop / Dispose races
    // -------------------------------------------------------------------------

    [Fact]
    public async Task F05_ConcurrentStartStopAndRestart_NeverCreatesDuplicateWorkers()
    {
        var dbDir = Path.Combine(_tempDir, "f05_lifecycle");
        var options = new DatabaseOptions(Path.Combine(dbDir, "wb.db"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var websiteRepo = new SqliteWebsiteRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);
        await usageRepo.InitializeAsync();

        var delayedLimits = new SlowLimitsRepository(wellbeingRepo, TimeSpan.FromMilliseconds(40));
        await using var monitor = new WellbeingMonitorService(
            new StubTracker(),
            websiteRepo,
            delayedLimits,
            wellbeingRepo,
            settingsRepo,
            new StubNotificationService());

        // 10 simultaneous StartAsync calls must initialize only once
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => monitor.StartAsync()));
        Assert.Equal(1, delayedLimits.GetAllCalls);
        Assert.True(monitor.HasActiveWorker);

        // Concurrent Start + multiple Stops + Restart must remain safe and deterministic
        await Task.WhenAll(
            monitor.StartAsync(),
            monitor.StopAsync(),
            monitor.StopAsync(),
            monitor.StopAsync());
        Assert.False(monitor.HasActiveWorker);

        // Restart cleanly after stop
        await monitor.StartAsync();
        Assert.True(monitor.HasActiveWorker);
        Assert.Equal(2, delayedLimits.GetAllCalls);

        // Dispose during active run
        await monitor.DisposeAsync();
        Assert.False(monitor.HasActiveWorker);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => monitor.StartAsync());
    }

    // -------------------------------------------------------------------------
    // F-10: MainViewModel single-flight refresh prevents overlapping executions
    // -------------------------------------------------------------------------

    [Fact]
    public async Task F10_MainViewModel_SkipsOverlappingPeriodicTicks_AndStopsCleanlyOnDispose()
    {
        var dbDir = Path.Combine(_tempDir, "f10_refresh");
        var options = new DatabaseOptions(Path.Combine(dbDir, "vm.db"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var websiteRepo = new SqliteWebsiteRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);
        await usageRepo.InitializeAsync();

        var slowTracker = new DelayedSnapshotUsageTracker(TimeSpan.FromMilliseconds(180));
        var services = new ServiceCollection();
        global::MindTrack.App.App.ConfigureServices(services);
        services.AddSingleton(options);
        services.AddSingleton<IUsageTracker>(slowTracker);
        services.AddSingleton<IWindowBlocker>(new StubBlocker());
        services.AddSingleton<INotificationService>(new StubNotificationService());
        services.AddSingleton<IStartupManager>(new StubStartupManager());

        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IUsageRepository>().InitializeAsync();

        using var scope = provider.CreateScope();
        var mainVm = scope.ServiceProvider.GetRequiredService<MainViewModel>();

        // Fire 5 overlapping periodic refresh ticks concurrently -> single-flight must allow only 1 active execution
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => mainVm.RunRefreshTickForTestAsync(isPeriodicTick: true, forceOverviewRefresh: true)));
        Assert.Equal(1, slowTracker.MaxObservedConcurrency);
        Assert.Equal(1, slowTracker.SnapshotCalls);

        mainVm.Dispose();
        // Calling refresh after Dispose must be a safe no-op
        await mainVm.RunRefreshTickForTestAsync(isPeriodicTick: false, forceOverviewRefresh: true);
        Assert.Equal(1, slowTracker.SnapshotCalls);
    }

    [Fact]
    public async Task FocusSessionManager_ConcurrentDisposeAsync_IsIdempotent()
    {
        var dbDir = Path.Combine(_tempDir, "focus_dispose");
        var options = new DatabaseOptions(Path.Combine(dbDir, "focus.db"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var focusRepo = new SqliteWellbeingRepository(factory);
        await usageRepo.InitializeAsync();

        var fg = new LocalStubForegroundMonitor();
        var manager = new FocusSessionManager(fg, new StubBlocker(), focusRepo, settingsRepo, new StubNotificationService());
        await manager.StartFocusAsync(new FocusSessionConfig
        {
            DurationMinutes = 10,
            BreakMinutes = 0
        });

        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => manager.DisposeAsync().AsTask()));
        Assert.False(manager.CurrentState.IsRunning);
    }

    [Fact]
    public async Task StopBackendServicesAsync_IsolatesComponentFaults_AndStillDisposesTracker()
    {
        var dbDir = Path.Combine(_tempDir, "stop_isolation");
        var options = new DatabaseOptions(Path.Combine(dbDir, "stop.db"), Path.Combine(dbDir, "bak"));
        var trackerSpy = new TrackingLifecycleSpy();

        var services = new ServiceCollection();
        global::MindTrack.App.App.ConfigureServices(services);
        services.AddSingleton(options);
        services.AddSingleton<IUsageTracker>(trackerSpy);
        services.AddSingleton<IFocusManager>(new FaultyFocusManager());
        services.AddSingleton<IWellbeingMonitor>(new FaultyWellbeingMonitor());
        services.AddSingleton<IWindowBlocker>(new StubBlocker());
        services.AddSingleton<INotificationService>(new StubNotificationService());
        services.AddSingleton<IStartupManager>(new StubStartupManager());

        await using var provider = services.BuildServiceProvider();
        await global::MindTrack.App.App.StopBackendServicesAsync(provider);

        Assert.Equal(1, trackerSpy.StopWithResultCalls);
        Assert.Equal(1, trackerSpy.DisposeCalls);
    }

    [Fact]
    public async Task OverviewAndScreenTimeViewModels_ConcurrentRefreshes_SerializeAndKeepLatestRange()
    {
        var dbDir = Path.Combine(_tempDir, "vm_serialization");
        var options = new DatabaseOptions(Path.Combine(dbDir, "vms.db"), Path.Combine(dbDir, "bak"));
        var flushStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFlushFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var delayedTracker = new DelayedSnapshotUsageTracker(TimeSpan.FromMilliseconds(90))
        {
            OnFlushAsync = async _ =>
            {
                flushStarted.TrySetResult();
                await allowFlushFinish.Task;
            }
        };

        var services = new ServiceCollection();
        global::MindTrack.App.App.ConfigureServices(services);
        services.AddSingleton(options);
        services.AddSingleton<IUsageTracker>(delayedTracker);
        services.AddSingleton<IWindowBlocker>(new StubBlocker());
        services.AddSingleton<INotificationService>(new StubNotificationService());
        services.AddSingleton<IStartupManager>(new StubStartupManager());

        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IUsageRepository>().InitializeAsync();

        using var scope = provider.CreateScope();
        var overviewVm = scope.ServiceProvider.GetRequiredService<OverviewViewModel>();
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => overviewVm.RefreshAsync()));
        Assert.Equal(1, delayedTracker.MaxObservedConcurrency);
        Assert.Equal(2, delayedTracker.SnapshotCalls); // In-flight first call + latest coalesced caller; 3 intermediate callers skipped.

        var screenTimeVm = scope.ServiceProvider.GetRequiredService<ScreenTimeViewModel>();
        screenTimeVm.FromDateTime = DateTime.Today.AddDays(-6);
        screenTimeVm.ToDateTime = DateTime.Today;
        var staleRefresh = screenTimeVm.RefreshAsync(flushPending: true);
        await flushStarted.Task;

        // Trigger a newer range selection while first refresh is in flight.
        screenTimeVm.FromDateTime = DateTime.Today;
        screenTimeVm.ToDateTime = DateTime.Today;
        var latestRefresh = screenTimeVm.RefreshAsync(flushPending: false);
        allowFlushFinish.TrySetResult();

        await Task.WhenAll(staleRefresh, latestRefresh);

        var expectedTodayTitle = DateOnly.FromDateTime(DateTime.Today).ToString("ddd, MMM d, yyyy");
        Assert.Equal(expectedTodayTitle, screenTimeVm.RangeTitle);
    }

    [Fact]
    public async Task Shutdown_WhenCanceled_JournalsPendingSessionsAndReplaysOnRestart()
    {
        var dbDir = Path.Combine(_tempDir, "shutdown_canceled");
        var options = new DatabaseOptions(Path.Combine(dbDir, "canceled.db"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var innerRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        await innerRepo.InitializeAsync();

        var fg = new LocalStubForegroundMonitor
        {
            Current = new ForegroundAppInfo(303, "devenv.exe", "Visual Studio", null, DateTimeOffset.UtcNow)
        };
        var idle = new ActiveStubIdleDetector();
        var sys = new LocalStubSystemMonitor();

        await using (var engine1 = new UsageTrackingEngine(fg, idle, sys, innerRepo, settingsRepo, new Milestone1InsightsService()))
        {
            await engine1.StartAsync();
            await Task.Delay(1200);

            using var preCanceled = new CancellationTokenSource();
            preCanceled.Cancel();

            var stopRes = await engine1.StopWithResultAsync(preCanceled.Token);
            Assert.Equal(FlushStatus.Canceled, stopRes.Status);
            Assert.True(stopRes.JournaledToDisk);
        }

        Assert.True(File.Exists(Path.Combine(dbDir, SessionRecoveryJournal.JournalFileName)));

        await using var engine2 = new UsageTrackingEngine(fg, idle, sys, innerRepo, settingsRepo, new Milestone1InsightsService());
        await engine2.StartAsync();
        var rows = await innerRepo.GetDailyUsageAsync(DateOnly.FromDateTime(DateTime.Now));
        Assert.Contains(rows, r => r.ExecutableName == "devenv.exe" && r.TotalActiveSeconds >= 1);
        await engine2.StopAsync();
    }

    [Fact]
    public async Task StopBackendServicesWithResultAsync_BoundedTimeoutWithBlockedDbAndFaultyServices_PreservesViaJournal()
    {
        var dbDir = Path.Combine(_tempDir, "shutdown_bounded");
        var options = new DatabaseOptions(Path.Combine(dbDir, "bounded.db"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var innerRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var blockedRepo = new BlockingPersistUsageRepository(innerRepo, persistDelay: TimeSpan.FromSeconds(10));

        var fg = new LocalStubForegroundMonitor
        {
            Current = new ForegroundAppInfo(404, "wt.exe", "Windows Terminal", null, DateTimeOffset.UtcNow)
        };
        var engine = new UsageTrackingEngine(
            fg, new ActiveStubIdleDetector(), new LocalStubSystemMonitor(),
            blockedRepo, settingsRepo, new Milestone1InsightsService());

        var services = new ServiceCollection();
        global::MindTrack.App.App.ConfigureServices(services);
        services.AddSingleton(options);
        services.AddSingleton<IUsageTracker>(engine);
        services.AddSingleton<IFocusManager>(new FaultyFocusManager());
        services.AddSingleton<IWellbeingMonitor>(new FaultyWellbeingMonitor());
        services.AddSingleton<IWindowBlocker>(new StubBlocker());
        services.AddSingleton<INotificationService>(new StubNotificationService());
        services.AddSingleton<IStartupManager>(new StubStartupManager());

        await using var provider = services.BuildServiceProvider();
        await engine.StartAsync();
        await Task.Delay(1200);

        var sw = Stopwatch.StartNew();
        var res = await global::MindTrack.App.App.StopBackendServicesWithResultAsync(
            provider,
            trackerStopTimeout: TimeSpan.FromMilliseconds(200));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Bounded shutdown took too long: {sw.Elapsed}");
        Assert.False(res.PersistedToDatabase);
        Assert.True(res.PreservedInJournal);
        Assert.True(res.DataPreserved);
        Assert.Equal(FlushStatus.Canceled, res.TrackerResult?.Status);
        Assert.Contains(res.ComponentErrors, e => e.StartsWith("FocusManager:", StringComparison.Ordinal));
        Assert.Contains(res.ComponentErrors, e => e.StartsWith("WellbeingMonitor:", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(dbDir, SessionRecoveryJournal.JournalFileName)));
    }

    [Fact]
    public async Task StopBackendServicesWithResultAsync_WhenDbAndJournalBothFail_ReportsExplicitDataLoss()
    {
        var dbDir = Path.Combine(_tempDir, "shutdown_double_fail");
        Directory.CreateDirectory(dbDir);
        var options = new DatabaseOptions(Path.Combine(dbDir, "double.db"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var innerRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var failingRepo = new BlockingPersistUsageRepository(innerRepo, persistDelay: TimeSpan.Zero, alwaysThrowOnPersist: true);

        // Create a regular file at blockedFile so treating it as a parent directory for journal fails on Windows.
        var blockedFile = Path.Combine(dbDir, "not-a-directory.marker");
        await File.WriteAllTextAsync(blockedFile, "lock");
        var unreachableJournalDir = Path.Combine(blockedFile, "nested-journal");

        var fg = new LocalStubForegroundMonitor
        {
            Current = new ForegroundAppInfo(505, "pwsh.exe", "PowerShell", null, DateTimeOffset.UtcNow)
        };
        var engine = new UsageTrackingEngine(
            fg, new ActiveStubIdleDetector(), new LocalStubSystemMonitor(),
            failingRepo, settingsRepo, new Milestone1InsightsService(),
            recoveryDirectory: unreachableJournalDir,
            flushRetryBaseDelay: TimeSpan.FromMilliseconds(5));

        var services = new ServiceCollection();
        global::MindTrack.App.App.ConfigureServices(services);
        services.AddSingleton(options);
        services.AddSingleton<IUsageTracker>(engine);
        services.AddSingleton<IWindowBlocker>(new StubBlocker());
        services.AddSingleton<INotificationService>(new StubNotificationService());
        services.AddSingleton<IStartupManager>(new StubStartupManager());

        await using var provider = services.BuildServiceProvider();
        await engine.StartAsync();
        await Task.Delay(1200);

        var res = await global::MindTrack.App.App.StopBackendServicesWithResultAsync(provider);

        Assert.False(res.PersistedToDatabase);
        Assert.False(res.PreservedInJournal);
        Assert.False(res.DataPreserved);
        Assert.False(res.TrackerResult?.IsSuccess ?? true);
        Assert.Contains(res.ComponentErrors, e => e.StartsWith("Tracker:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Shutdown_StateLockAcquisitionTimeout_PreservesExistingGenerationAndRecoversFinalActiveSlice()
    {
        var dbDir = Path.Combine(_tempDir, "shutdown_statelock_timeout");
        var options = new DatabaseOptions(Path.Combine(dbDir, "statelock.db"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var innerRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        await innerRepo.InitializeAsync();

        var localNow = DateTimeOffset.UtcNow.ToLocalTime();
        var existingJournal = new SessionRecoveryJournal(dbDir);
        Assert.True(existingJournal.TryWriteAtomicWithResult([
            new UsageSession
            {
                SessionGroupId = "prior-gen1-slice",
                ExecutableName = "prior.exe",
                DisplayName = "Prior App",
                Category = AppCategory.Productive,
                StartUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
                EndUtc = DateTimeOffset.UtcNow.AddMinutes(-5).AddSeconds(15),
                LocalDate = localNow.ToString("yyyy-MM-dd"),
                LocalHour = localNow.Hour,
                ActiveSeconds = 15,
                EndReason = SessionEndReason.Shutdown
            }
        ]).Success);

        // Keep initial replay failing during startup so prior Gen 1 stays committed on disk.
        var failingStartupRepo = new BlockingPersistUsageRepository(innerRepo, TimeSpan.Zero, alwaysThrowOnPersist: true);
        var fg = new LocalStubForegroundMonitor
        {
            Current = new ForegroundAppInfo(601, "code.exe", "VS Code", null, DateTimeOffset.UtcNow)
        };
        var idle = new ActiveStubIdleDetector();
        var sys = new LocalStubSystemMonitor();

        await using var engine1 = new UsageTrackingEngine(
            fg, idle, sys, failingStartupRepo, settingsRepo, new Milestone1InsightsService(),
            flushRetryBaseDelay: TimeSpan.FromMilliseconds(5),
            shutdownDeadline: TimeSpan.FromMilliseconds(220));

        await engine1.StartAsync();
        await Task.Delay(1200);

        // Hold _stateLock externally to deterministically trigger state-lock timeout during shutdown.
        await engine1.StateLockForTest.WaitAsync();
        FlushResult stopRes;
        try
        {
            var sw = Stopwatch.StartNew();
            stopRes = await engine1.StopWithResultAsync();
            sw.Stop();
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"StopWithResultAsync took too long: {sw.Elapsed}");
        }
        finally
        {
            engine1.StateLockForTest.Release();
        }

        Assert.Equal(FlushStatus.IncompleteClosure, stopRes.Status);
        Assert.False(stopRes.IsSuccess);
        Assert.True(stopRes.JournaledToDisk);
        Assert.Equal(TrackingState.Error, engine1.CurrentState);
        Assert.True(File.Exists(Path.Combine(dbDir, SessionRecoveryJournal.JournalFileName)));

        // Healthy restart must recover BOTH prior generation slice and the final unclosed code.exe slice.
        await using var engine2 = new UsageTrackingEngine(fg, idle, sys, innerRepo, settingsRepo, new Milestone1InsightsService());
        await engine2.StartAsync();

        var todayRows = await innerRepo.GetDailyUsageAsync(DateOnly.FromDateTime(DateTime.Now));
        Assert.Contains(todayRows, r => r.ExecutableName == "prior.exe" && r.TotalActiveSeconds >= 15);
        Assert.Contains(todayRows, r => r.ExecutableName == "code.exe" && r.TotalActiveSeconds >= 1);
        await engine2.StopAsync();
    }

    [Fact]
    public async Task Shutdown_StalledEvaluationTask_CompletesWithinDeadlineWithoutDisposingLocks()
    {
        var dbDir = Path.Combine(_tempDir, "shutdown_stalled_eval");
        var options = new DatabaseOptions(Path.Combine(dbDir, "stalled_eval.db"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var innerRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        await innerRepo.InitializeAsync();

        var evalStalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stallingRepo = new BlockingPersistUsageRepository(innerRepo, TimeSpan.Zero)
        {
            OnUpsertAppAsync = async exe =>
            {
                if (string.Equals(exe, "staller.exe", StringComparison.OrdinalIgnoreCase))
                {
                    evalStalled.TrySetResult();
                    await releaseStall.Task;
                }
            }
        };

        var fg = new LocalStubForegroundMonitor
        {
            Current = new ForegroundAppInfo(701, "app1.exe", "App One", null, DateTimeOffset.UtcNow)
        };
        var idle = new ActiveStubIdleDetector();
        var sys = new LocalStubSystemMonitor();

        var engine1 = new UsageTrackingEngine(
            fg, idle, sys, stallingRepo, settingsRepo, new Milestone1InsightsService(),
            flushRetryBaseDelay: TimeSpan.FromMilliseconds(5),
            shutdownDeadline: TimeSpan.FromMilliseconds(240));

        await engine1.StartAsync();
        await Task.Delay(1200);

        fg.RaiseChanged(new ForegroundAppInfo(702, "staller.exe", "Staller", null, DateTimeOffset.UtcNow));
        await evalStalled.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var sw = Stopwatch.StartNew();
        var stopRes = await engine1.StopWithResultAsync();
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Stalled eval delayed shutdown: {sw.Elapsed}");
        Assert.Equal(FlushStatus.IncompleteClosure, stopRes.Status);
        Assert.False(stopRes.IsSuccess);
        Assert.True(stopRes.JournaledToDisk);
        Assert.True(engine1.UnsafeBackgroundWorkActiveForTest);

        // DisposeAsync while stalled eval is still unwinding must NOT throw ObjectDisposedException.
        await engine1.DisposeAsync();
        releaseStall.TrySetResult();
        await Task.Delay(100);

        await using var engine2 = new UsageTrackingEngine(fg, idle, sys, innerRepo, settingsRepo, new Milestone1InsightsService());
        await engine2.StartAsync();
        var todayRows = await innerRepo.GetDailyUsageAsync(DateOnly.FromDateTime(DateTime.Now));
        Assert.Contains(todayRows, r => r.ExecutableName == "app1.exe" && r.TotalActiveSeconds >= 1);
        await engine2.StopAsync();
    }

    [Fact]
    public async Task Shutdown_HungTrackingLoop_TerminatesWithinDeadlineAndReportsTimedOut()
    {
        var dbDir = Path.Combine(_tempDir, "shutdown_hung_loop");
        var options = new DatabaseOptions(Path.Combine(dbDir, "hung_loop.db"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var innerRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        await innerRepo.InitializeAsync();

        var loopEnteredHang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unblockLoop = new ManualResetEventSlim(false);
        var getCalls = 0;

        var fg = new LocalStubForegroundMonitor
        {
            IsHookActive = false,
            Current = new ForegroundAppInfo(801, "notepad.exe", "Notepad", null, DateTimeOffset.UtcNow)
        };
        fg.OnGetCurrentForegroundApp = () =>
        {
            var n = Interlocked.Increment(ref getCalls);
            if (n >= 2)
            {
                loopEnteredHang.TrySetResult();
                unblockLoop.Wait(TimeSpan.FromSeconds(10));
            }
            return fg.Current;
        };

        var engine = new UsageTrackingEngine(
            fg, new ActiveStubIdleDetector(), new LocalStubSystemMonitor(),
            innerRepo, settingsRepo, new Milestone1InsightsService(),
            shutdownDeadline: TimeSpan.FromMilliseconds(240));

        await engine.StartAsync();
        // FallbackTickInterval is 2s, so the loop reconciles and blocks cleanly on getCalls == 2.
        await loopEnteredHang.Task.WaitAsync(TimeSpan.FromSeconds(6));

        var sw = Stopwatch.StartNew();
        var res = await engine.StopWithResultAsync();
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Hung loop delayed shutdown: {sw.Elapsed}");
        Assert.Equal(FlushStatus.TimedOut, res.Status);
        Assert.False(res.IsSuccess);
        Assert.True(engine.UnsafeBackgroundWorkActiveForTest);

        await engine.DisposeAsync();
        unblockLoop.Set();
        await Task.Delay(50);
    }

    [Fact]
    public async Task Shutdown_MidFlushCancellation_ReturnsCanceledAndPreservesViaJournal()
    {
        var dbDir = Path.Combine(_tempDir, "shutdown_mid_cancel");
        var options = new DatabaseOptions(Path.Combine(dbDir, "mid_cancel.db"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var innerRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        await innerRepo.InitializeAsync();

        var persistStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowRepo = new BlockingPersistUsageRepository(innerRepo, TimeSpan.FromSeconds(10))
        {
            PersistStarted = persistStarted
        };

        var fg = new LocalStubForegroundMonitor
        {
            Current = new ForegroundAppInfo(901, "rider64.exe", "JetBrains Rider", null, DateTimeOffset.UtcNow)
        };
        var idle = new ActiveStubIdleDetector();
        var sys = new LocalStubSystemMonitor();

        await using (var engine1 = new UsageTrackingEngine(fg, idle, sys, slowRepo, settingsRepo, new Milestone1InsightsService()))
        {
            await engine1.StartAsync();
            await Task.Delay(1200);

            using var cts = new CancellationTokenSource();
            var stopTask = engine1.StopWithResultAsync(cts.Token);
            await persistStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            cts.Cancel();

            var stopRes = await stopTask;
            Assert.Equal(FlushStatus.Canceled, stopRes.Status);
            Assert.False(stopRes.IsSuccess);
            Assert.True(stopRes.JournaledToDisk);
        }

        await using var engine2 = new UsageTrackingEngine(fg, idle, sys, innerRepo, settingsRepo, new Milestone1InsightsService());
        await engine2.StartAsync();
        var rows = await innerRepo.GetDailyUsageAsync(DateOnly.FromDateTime(DateTime.Now));
        Assert.Contains(rows, r => r.ExecutableName == "rider64.exe" && r.TotalActiveSeconds >= 1);
        await engine2.StopAsync();
    }

    [Fact]
    public async Task Shutdown_ConcurrentStopAndDisposeCalls_CoalesceWithZeroDuplicateWrites()
    {
        var dbDir = Path.Combine(_tempDir, "shutdown_concurrent_stop");
        var options = new DatabaseOptions(Path.Combine(dbDir, "concurrent_stop.db"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var innerRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        await innerRepo.InitializeAsync();

        var permFailRepo = new BlockingPersistUsageRepository(
            innerRepo,
            TimeSpan.Zero,
            alwaysThrowOnPersist: true,
            injectedPersistExceptionFactory: () => new UnauthorizedAccessException("Simulated permanent DB write denial."));

        var fg = new LocalStubForegroundMonitor
        {
            Current = new ForegroundAppInfo(951, "spotify.exe", "Spotify", null, DateTimeOffset.UtcNow)
        };
        var idle = new ActiveStubIdleDetector();
        var sys = new LocalStubSystemMonitor();

        var engine = new UsageTrackingEngine(
            fg, idle, sys, permFailRepo, settingsRepo, new Milestone1InsightsService(),
            flushRetryBaseDelay: TimeSpan.FromMilliseconds(5));

        await engine.StartAsync();
        await Task.Delay(1200);

        var stopTasks = Enumerable.Range(0, 5).Select(_ => engine.StopWithResultAsync()).ToList();
        var disposeTasks = Enumerable.Range(0, 4).Select(_ => engine.DisposeAsync().AsTask()).ToList();
        await Task.WhenAll(stopTasks.Cast<Task>().Concat(disposeTasks));

        var results = stopTasks.Select(t => t.Result).ToList();
        Assert.All(results, r =>
        {
            Assert.Equal(FlushStatus.PermanentFailure, r.Status);
            Assert.False(r.IsSuccess);
            Assert.True(r.JournaledToDisk);
        });
        Assert.Equal(1, permFailRepo.PersistCallCount);

        // Subsequent restart must recover exact single active session without duplicates.
        await using var engine2 = new UsageTrackingEngine(fg, idle, sys, innerRepo, settingsRepo, new Milestone1InsightsService());
        await engine2.StartAsync();
        var rows = await innerRepo.GetDailyUsageAsync(DateOnly.FromDateTime(DateTime.Now));
        var spotify = Assert.Single(rows, r => r.ExecutableName == "spotify.exe");
        Assert.True(spotify.TotalActiveSeconds >= 1);
        await engine2.StopAsync();
    }

    [Fact]
    public async Task Shutdown_EngineDirectDoubleFailure_ReportsPermanentFailureAndLogsWithoutThrowing()
    {
        var dbDir = Path.Combine(_tempDir, "shutdown_direct_double_fail");
        Directory.CreateDirectory(dbDir);
        var options = new DatabaseOptions(Path.Combine(dbDir, "direct_double.db"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var innerRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        await innerRepo.InitializeAsync();

        var blockerFile = Path.Combine(dbDir, "journal-parent-blocker.txt");
        await File.WriteAllTextAsync(blockerFile, "occupied");
        var blockedJournalDir = Path.Combine(blockerFile, "child");

        var permFailRepo = new BlockingPersistUsageRepository(
            innerRepo,
            TimeSpan.Zero,
            alwaysThrowOnPersist: true,
            injectedPersistExceptionFactory: () => new UnauthorizedAccessException("Simulated disk read-only error."));

        var fg = new LocalStubForegroundMonitor
        {
            Current = new ForegroundAppInfo(991, "obsidian.exe", "Obsidian", null, DateTimeOffset.UtcNow)
        };

        await using var engine = new UsageTrackingEngine(
            fg, new ActiveStubIdleDetector(), new LocalStubSystemMonitor(),
            permFailRepo, settingsRepo, new Milestone1InsightsService(),
            recoveryDirectory: blockedJournalDir,
            flushRetryBaseDelay: TimeSpan.FromMilliseconds(5));

        await engine.StartAsync();
        await Task.Delay(1200);

        var res = await engine.StopWithResultAsync();
        Assert.Equal(FlushStatus.PermanentFailure, res.Status);
        Assert.False(res.IsSuccess);
        Assert.False(res.JournaledToDisk);
        Assert.Equal(TrackingState.Error, engine.CurrentState);
        Assert.False(string.IsNullOrWhiteSpace(res.ErrorMessage));
    }

    [Fact]
    public void Win32EventHost_StopAndDispose_CompletesRapidlyWithoutLockJoinStall()
    {
        using var host = new Win32EventHost(new WindowProcessResolver());
        _ = host.TryStart(out _);

        var sw = Stopwatch.StartNew();
        host.Stop();
        host.Dispose();
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(1500), $"Win32EventHost.Stop()/Dispose() stalled: {sw.Elapsed}");
    }

    [Fact]
    public void Win32EventHost_WhenForegroundHookFails_KeepsSystemEventsActiveAndRecoversCleanly()
    {
        using var host = new Win32EventHost(new WindowProcessResolver())
        {
            InstallHookOverrideForTest = () => IntPtr.Zero
        };

        var fgOk = host.TryStart(out var hookErr);
        Assert.False(fgOk);
        Assert.False(string.IsNullOrWhiteSpace(hookErr));
        Assert.False(host.IsHookActive);
        Assert.True(host.IsSystemEventsActive);

        // ISystemEventMonitor.Start() must not throw merely because foreground WinEvent hook failed.
        ((ISystemEventMonitor)host).Start();
        Assert.True(host.IsSystemEventsActive);

        // Hook recovery reuses the live window loop cleanly without tearing down system monitoring.
        host.InstallHookOverrideForTest = () => new IntPtr(0x1234);
        var recoveredOk = host.TryStart(out var recErr);
        Assert.True(recoveredOk, recErr);
        Assert.True(host.IsHookActive);
        Assert.True(host.IsSystemEventsActive);

        var sw = Stopwatch.StartNew();
        host.Stop();
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(1500));
        Assert.False(host.IsHookActive);
        Assert.False(host.IsSystemEventsActive);
    }

    [Fact]
    public void Accumulator_RecoverySnapshotWithUnclosedTail_SplitsAcrossHourAndMidnightWithResidualSpans()
    {
        var acc = new SessionTimeAccumulator(TimeZoneInfo.Utc);
        var app = new AppRecord { Id = 1, ExecutableName = "code.exe", DisplayName = "VS Code", Category = AppCategory.Productive };

        // Start 15.6 seconds before midnight UTC, advance at 23:59:50 (9.6s active -> 9s whole, 0.6s residual active).
        var startUtc = new DateTimeOffset(2026, 12, 25, 23, 59, 40, 400, TimeSpan.Zero);
        long mono0 = 10_000_000;
        acc.AdvanceMonotonic(startUtc, mono0, TrackingState.Active, app);

        var tickUtc = new DateTimeOffset(2026, 12, 25, 23, 59, 50, 0, TimeSpan.Zero);
        var mono1 = mono0 + (long)(9.6 * Stopwatch.Frequency);
        acc.AdvanceMonotonic(tickUtc, mono1, TrackingState.Active, app);

        // Now jump directly to 00:00:15 next day without an intermediate tick (25s elapsed across midnight!).
        var shutdownUtc = new DateTimeOffset(2026, 12, 26, 0, 0, 15, 0, TimeSpan.Zero);
        var mono2 = mono1 + (25L * Stopwatch.Frequency);
        var recovered = acc.SnapshotAllPendingIncludingLiveForRecovery(shutdownUtc, mono2, SessionEndReason.Shutdown);

        var dec25 = Assert.Single(recovered, s => s.LocalDate == "2026-12-25" && s.LocalHour == 23);
        var dec26 = Assert.Single(recovered, s => s.LocalDate == "2026-12-26" && s.LocalHour == 0);

        Assert.Equal(19, dec25.ActiveSeconds); // 9.6s (23:59:40.4..50.0) + 10s (23:59:50..24:00:00) -> 19s whole (+0.6s sub-second carried forward)
        Assert.Equal(15, dec26.ActiveSeconds); // 15s after midnight (2026-12-26 00:00:00..15)
        Assert.Equal(SessionEndReason.MidnightSplit, dec25.EndReason);
        Assert.Equal(SessionEndReason.Shutdown, dec26.EndReason);
    }

    [Fact]
    public async Task UsageTrackingEngine_BoundedEvaluationQueue_CoalescesFloodWithoutUnboundedGrowth()
    {
        var dbDir = Path.Combine(_tempDir, "bounded_eval_queue");
        var options = new DatabaseOptions(Path.Combine(dbDir, "queue.db"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var innerRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        await innerRepo.InitializeAsync();

        var firstStalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lastFloodProcessed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingRepo = new BlockingPersistUsageRepository(innerRepo, TimeSpan.Zero)
        {
            OnUpsertAppAsync = async exe =>
            {
                if (string.Equals(exe, "blocker.exe", StringComparison.OrdinalIgnoreCase))
                {
                    firstStalled.TrySetResult();
                    await releaseStall.Task;
                }
                else if (string.Equals(exe, "flood_149.exe", StringComparison.OrdinalIgnoreCase))
                {
                    lastFloodProcessed.TrySetResult();
                }
            }
        };

        var fg = new LocalStubForegroundMonitor
        {
            Current = new ForegroundAppInfo(100, "initial.exe", "Initial", null, DateTimeOffset.UtcNow)
        };
        await using var engine = new UsageTrackingEngine(
            fg, new ActiveStubIdleDetector(), new LocalStubSystemMonitor(),
            blockingRepo, settingsRepo, new Milestone1InsightsService(),
            shutdownDeadline: TimeSpan.FromSeconds(2));

        await engine.StartAsync();

        // Block consumer inside EnsureAppRecordAsync on blocker.exe, then flood 150 distinct foreground events.
        fg.RaiseChanged(new ForegroundAppInfo(101, "blocker.exe", "Blocker", null, DateTimeOffset.UtcNow));
        await firstStalled.Task.WaitAsync(TimeSpan.FromSeconds(3));

        for (var i = 0; i < 150; i++)
        {
            fg.RaiseChanged(new ForegroundAppInfo(200 + i, $"flood_{i}.exe", $"Flood {i}", null, DateTimeOffset.UtcNow));
        }

        Assert.InRange(engine.PendingEvalQueueCountForTest, 1, 64);
        Assert.True(engine.CoalescedEvalCountForTest >= 80, $"Expected coalescing under flood, got {engine.CoalescedEvalCountForTest}");

        releaseStall.TrySetResult();
        await lastFloodProcessed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await engine.StopWithResultAsync();
        Assert.Equal("flood_149.exe", engine.CurrentApp?.ExecutableName);
    }

    [Fact]
    public async Task UsageTrackingEngine_WhenJournalQuotaExceeded_SurfacesHealthWarningPausesNewTrackingAndRecoversOnDbRestore()
    {
        var dbDir = Path.Combine(_tempDir, "journal_quota_exhaustion");
        var options = new DatabaseOptions(Path.Combine(dbDir, "quota.db"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var innerRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        await innerRepo.InitializeAsync();

        var failDb = true;
        var toggleableRepo = new BlockingPersistUsageRepository(
            innerRepo,
            TimeSpan.Zero,
            alwaysThrowOnPersist: false,
            injectedPersistExceptionFactory: null);
        // Use a fault wrapper controlled by failDb flag:
        var faultRepo = new ToggleableFaultUsageRepository(innerRepo) { FailPersist = () => failDb };

        var fg = new LocalStubForegroundMonitor
        {
            Current = new ForegroundAppInfo(1, "app_a.exe", "App A", null, DateTimeOffset.UtcNow)
        };

        var observedWarnings = new List<PersistenceHealthStatus>();
        await using var engine = new UsageTrackingEngine(
            fg, new ActiveStubIdleDetector(), new LocalStubSystemMonitor(),
            faultRepo, settingsRepo, new Milestone1InsightsService(),
            flushRetryBaseDelay: TimeSpan.FromMilliseconds(5),
            maxRecoveryJournalBytes: 1500);

        engine.PersistenceHealthChanged += (_, status) => observedWarnings.Add(status);
        await engine.StartAsync();

        // First slice fits under 1500 bytes and commits baseline Gen 1 cleanly.
        await Task.Delay(1100);
        fg.RaiseChanged(new ForegroundAppInfo(2, "app_b.exe", "App B", null, DateTimeOffset.UtcNow));
        await Task.Delay(100);
        var firstFlush = await engine.FlushPendingWithResultAsync();
        Assert.False(firstFlush.IsSuccess);
        Assert.True(firstFlush.JournaledToDisk);

        // Accumulate several more distinct slices so total exceeds 1500-byte journal cap.
        for (var i = 0; i < 6; i++)
        {
            await Task.Delay(1050);
            fg.RaiseChanged(new ForegroundAppInfo(10 + i, $"overflow_{i}.exe", $"OverflowApp{i}WithExtraPaddingName", null, DateTimeOffset.UtcNow));
            await Task.Delay(60);
        }

        var quotaFail = await engine.FlushPendingWithResultAsync();
        Assert.False(quotaFail.IsSuccess);
        Assert.False(quotaFail.JournaledToDisk);
        Assert.True(engine.PersistenceHealth.IsJournalQuotaExceeded);
        Assert.True(engine.PersistenceHealth.IsTrackingPausedByPersistenceFailure);
        Assert.True(engine.PersistenceHealth.UnprotectedSliceCount > 0);
        Assert.Equal(TrackingState.Error, engine.CurrentState);
        Assert.Contains(observedWarnings, w => w.IsJournalQuotaExceeded);

        // Restoring DB availability commits all pending + recovers from paused error state cleanly.
        failDb = false;
        var recoveredFlush = await engine.FlushPendingWithResultAsync();
        Assert.Equal(FlushStatus.Persisted, recoveredFlush.Status);
        Assert.False(engine.PersistenceHealth.IsJournalQuotaExceeded);
        Assert.False(engine.PersistenceHealth.IsTrackingPausedByPersistenceFailure);
        Assert.Equal(0, engine.PersistenceHealth.UnprotectedSliceCount);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { /* best effort */ }
    }

    private sealed class SlowLimitsRepository : ILimitsRepository
    {
        private readonly ILimitsRepository _inner;
        private readonly TimeSpan _delay;
        private int _calls;

        public SlowLimitsRepository(ILimitsRepository inner, TimeSpan delay)
        {
            _inner = inner;
            _delay = delay;
        }

        public int GetAllCalls => Volatile.Read(ref _calls);

        public async Task<IReadOnlyList<UsageLimitRule>> GetAllLimitsAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            await Task.Delay(_delay, ct);
            return await _inner.GetAllLimitsAsync(ct);
        }

        public Task<UsageLimitRule> UpsertLimitAsync(UsageLimitRule rule, CancellationToken ct = default) => _inner.UpsertLimitAsync(rule, ct);
        public Task DeleteLimitAsync(long limitId, CancellationToken ct = default) => _inner.DeleteLimitAsync(limitId, ct);
        public Task UpdateLimitStateAsync(long limitId, string resetDate, int extraMinutes, LimitWarningState warningState, CancellationToken ct = default) =>
            _inner.UpdateLimitStateAsync(limitId, resetDate, extraMinutes, warningState, ct);
        public Task ResetDailyStatesIfNeededAsync(string localDate, CancellationToken ct = default) => _inner.ResetDailyStatesIfNeededAsync(localDate, ct);
    }

    private sealed class DelayedSnapshotUsageTracker : IUsageTracker
    {
        private readonly TimeSpan _delay;
        private int _inFlight;
        private int _maxConcurrent;
        private int _calls;

        public DelayedSnapshotUsageTracker(TimeSpan delay) => _delay = delay;

        public int MaxObservedConcurrency => Volatile.Read(ref _maxConcurrent);
        public int SnapshotCalls => Volatile.Read(ref _calls);
        public Func<CancellationToken, Task>? OnFlushAsync { get; set; }

        public TrackingState CurrentState => TrackingState.Active;
        public ForegroundAppInfo? CurrentApp => null;
        public bool IsPaused => false;
        public event EventHandler<TrackingState>? TrackingStateChanged { add { } remove { } }
        public event EventHandler<ForegroundAppInfo?>? CurrentAppChanged { add { } remove { } }
        public event EventHandler? UsageDataFlushed { add { } remove { } }

        public async Task<DashboardSnapshot> GetDashboardSnapshotAsync(DateOnly date, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            var nowInFlight = Interlocked.Increment(ref _inFlight);
            try
            {
                int prev;
                do
                {
                    prev = Volatile.Read(ref _maxConcurrent);
                    if (nowInFlight <= prev) break;
                }
                while (Interlocked.CompareExchange(ref _maxConcurrent, nowInFlight, prev) != prev);

                await Task.Delay(_delay, ct);
                return new DashboardSnapshot { Date = date, TrackingState = TrackingState.Active };
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        public Task<long> GetTodayTotalActiveSecondsAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult(0L);
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task PauseAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ResumeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task FlushPendingAsync(CancellationToken ct = default) => OnFlushAsync is not null ? OnFlushAsync(ct) : Task.CompletedTask;
        public void ReloadSettings(UserSettings settings) { }
        public void InvalidateAppCache() { }
        public Task<IReadOnlyDictionary<string, long>> GetTodayActiveSecondsByAppAsync(DateOnly date, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubTracker : IUsageTracker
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
        public Task<DashboardSnapshot> GetDashboardSnapshotAsync(DateOnly date, CancellationToken ct = default) =>
            Task.FromResult(new DashboardSnapshot { Date = date });
        public Task<IReadOnlyDictionary<string, long>> GetTodayActiveSecondsByAppAsync(DateOnly date, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubNotificationService : INotificationService
    {
        public void ShowNotification(string title, string message, bool isWarning = false) { }
    }

    private sealed class StubBlocker : IWindowBlocker
    {
        public bool TryMinimizeForegroundWindow(int expectedProcessId, string executableName) => false;
    }

    private sealed class StubStartupManager : IStartupManager
    {
        public bool IsStartupEnabled() => false;
        public void SetStartupEnabled(bool enabled) { }
    }

    private sealed class LocalStubForegroundMonitor : IForegroundMonitor
    {
        public ForegroundAppInfo? Current { get; set; }
        public bool IsHookActive { get; set; } = true;
        public Func<ForegroundAppInfo?>? OnGetCurrentForegroundApp { get; set; }
        public event EventHandler<ForegroundAppInfo?>? ForegroundChanged;
        public ForegroundAppInfo? GetCurrentForegroundApp() => OnGetCurrentForegroundApp is not null ? OnGetCurrentForegroundApp() : Current;
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
        public void RaiseChanged(ForegroundAppInfo? app)
        {
            Current = app;
            ForegroundChanged?.Invoke(this, app);
        }
    }

    private sealed class ActiveStubIdleDetector : IIdleDetector
    {
        public TimeSpan GetTimeSinceLastInput() => TimeSpan.Zero;
        public bool IsIdle(TimeSpan threshold) => false;
    }

    private sealed class LocalStubSystemMonitor : ISystemEventMonitor
    {
        public event EventHandler<bool>? SessionLockChanged { add { } remove { } }
        public event EventHandler<bool>? PowerStateChanged { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class BlockingPersistUsageRepository : IUsageRepository
    {
        private readonly IUsageRepository _inner;
        private readonly TimeSpan _persistDelay;
        private readonly bool _alwaysThrowOnPersist;
        private readonly Func<Exception>? _injectedPersistExceptionFactory;
        private int _persistCalls;

        public BlockingPersistUsageRepository(
            IUsageRepository inner,
            TimeSpan persistDelay,
            bool alwaysThrowOnPersist = false,
            Func<Exception>? injectedPersistExceptionFactory = null)
        {
            _inner = inner;
            _persistDelay = persistDelay;
            _alwaysThrowOnPersist = alwaysThrowOnPersist;
            _injectedPersistExceptionFactory = injectedPersistExceptionFactory;
        }

        public Func<string, Task>? OnUpsertAppAsync { get; set; }
        public TaskCompletionSource? PersistStarted { get; set; }
        public int PersistCallCount => Volatile.Read(ref _persistCalls);

        public string? DatabaseDirectory => _inner.DatabaseDirectory;
        public string? RecoveryNotice => _inner.RecoveryNotice;
        public Task InitializeAsync(CancellationToken ct = default) => _inner.InitializeAsync(ct);

        public async Task<AppRecord> UpsertApplicationAsync(string executableName, string displayName, string? executablePath, AppCategory defaultCategory, DateTimeOffset seenUtc, CancellationToken ct = default)
        {
            if (OnUpsertAppAsync is not null)
                await OnUpsertAppAsync(executableName);
            return await _inner.UpsertApplicationAsync(executableName, displayName, executablePath, defaultCategory, seenUtc, ct);
        }

        public Task UpdateApplicationCategoryAsync(long appId, AppCategory category, bool userAssigned, CancellationToken ct = default) =>
            _inner.UpdateApplicationCategoryAsync(appId, category, userAssigned, ct);
        public Task UpdateApplicationExclusionAsync(long appId, bool isExcluded, CancellationToken ct = default) =>
            _inner.UpdateApplicationExclusionAsync(appId, isExcluded, ct);
        public Task<IReadOnlyList<AppRecord>> GetAllApplicationsAsync(CancellationToken ct = default) =>
            _inner.GetAllApplicationsAsync(ct);

        public async Task PersistSessionsBatchAsync(IReadOnlyList<UsageSession> sessions, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _persistCalls);
            PersistStarted?.TrySetResult();
            if (_alwaysThrowOnPersist)
                throw _injectedPersistExceptionFactory?.Invoke() ?? new InvalidOperationException("Simulated permanent persistence failure.");
            if (_persistDelay > TimeSpan.Zero)
                await Task.Delay(_persistDelay, ct);
            await _inner.PersistSessionsBatchAsync(sessions, ct);
        }

        public Task<IReadOnlyList<DailyUsageSummary>> GetDailyUsageAsync(DateOnly date, CancellationToken ct = default) => _inner.GetDailyUsageAsync(date, ct);
        public Task<IReadOnlyList<DailyUsageSummary>> GetUsageRangeAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default) => _inner.GetUsageRangeAsync(fromDate, toDate, ct);
        public Task<IReadOnlyList<DailyUsageSummary>> GetApplicationDailyHistoryAsync(long appId, DateOnly fromDate, DateOnly toDate, CancellationToken ct = default) => _inner.GetApplicationDailyHistoryAsync(appId, fromDate, toDate, ct);
        public Task<IReadOnlyList<UsageSession>> GetSessionsForDateAsync(DateOnly date, CancellationToken ct = default) => _inner.GetSessionsForDateAsync(date, ct);
        public Task<IReadOnlyList<HourlyActivityPoint>> GetHourlyActivityAsync(DateOnly date, CancellationToken ct = default) => _inner.GetHourlyActivityAsync(date, ct);
        public Task<FocusSummarySnapshot> GetFocusSummaryAsync(DateOnly date, CancellationToken ct = default) => _inner.GetFocusSummaryAsync(date, ct);
        public Task<FocusSummarySnapshot> GetFocusSummaryRangeAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default) => _inner.GetFocusSummaryRangeAsync(fromDate, toDate, ct);
        public Task<string> CreateDatabaseBackupAsync(string destinationDirectory, CancellationToken ct = default) => _inner.CreateDatabaseBackupAsync(destinationDirectory, ct);
        public Task PurgeHistoryOlderThanAsync(DateOnly cutoffDate, CancellationToken ct = default) => _inner.PurgeHistoryOlderThanAsync(cutoffDate, ct);
        public Task DeleteAllUsageHistoryAsync(CancellationToken ct = default) => _inner.DeleteAllUsageHistoryAsync(ct);
        public Task<long> GetDatabaseSizeBytesAsync(CancellationToken ct = default) => _inner.GetDatabaseSizeBytesAsync(ct);
    }

    private sealed class ToggleableFaultUsageRepository : IUsageRepository
    {
        private readonly IUsageRepository _inner;
        public ToggleableFaultUsageRepository(IUsageRepository inner) => _inner = inner;
        public Func<bool> FailPersist { get; set; } = () => false;

        public string? DatabaseDirectory => _inner.DatabaseDirectory;
        public string? RecoveryNotice => _inner.RecoveryNotice;
        public Task InitializeAsync(CancellationToken ct = default) => _inner.InitializeAsync(ct);
        public Task<AppRecord> UpsertApplicationAsync(string executableName, string displayName, string? executablePath, AppCategory defaultCategory, DateTimeOffset seenUtc, CancellationToken ct = default) =>
            _inner.UpsertApplicationAsync(executableName, displayName, executablePath, defaultCategory, seenUtc, ct);
        public Task UpdateApplicationCategoryAsync(long appId, AppCategory category, bool userAssigned, CancellationToken ct = default) =>
            _inner.UpdateApplicationCategoryAsync(appId, category, userAssigned, ct);
        public Task UpdateApplicationExclusionAsync(long appId, bool isExcluded, CancellationToken ct = default) =>
            _inner.UpdateApplicationExclusionAsync(appId, isExcluded, ct);
        public Task<IReadOnlyList<AppRecord>> GetAllApplicationsAsync(CancellationToken ct = default) =>
            _inner.GetAllApplicationsAsync(ct);

        public Task PersistSessionsBatchAsync(IReadOnlyList<UsageSession> sessions, CancellationToken ct = default)
        {
            if (FailPersist())
                throw new UnauthorizedAccessException("Simulated persistent storage failure.");
            return _inner.PersistSessionsBatchAsync(sessions, ct);
        }

        public Task<IReadOnlyList<DailyUsageSummary>> GetDailyUsageAsync(DateOnly date, CancellationToken ct = default) => _inner.GetDailyUsageAsync(date, ct);
        public Task<IReadOnlyList<DailyUsageSummary>> GetUsageRangeAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default) => _inner.GetUsageRangeAsync(fromDate, toDate, ct);
        public Task<IReadOnlyList<DailyUsageSummary>> GetApplicationDailyHistoryAsync(long appId, DateOnly fromDate, DateOnly toDate, CancellationToken ct = default) => _inner.GetApplicationDailyHistoryAsync(appId, fromDate, toDate, ct);
        public Task<IReadOnlyList<UsageSession>> GetSessionsForDateAsync(DateOnly date, CancellationToken ct = default) => _inner.GetSessionsForDateAsync(date, ct);
        public Task<IReadOnlyList<HourlyActivityPoint>> GetHourlyActivityAsync(DateOnly date, CancellationToken ct = default) => _inner.GetHourlyActivityAsync(date, ct);
        public Task<FocusSummarySnapshot> GetFocusSummaryAsync(DateOnly date, CancellationToken ct = default) => _inner.GetFocusSummaryAsync(date, ct);
        public Task<FocusSummarySnapshot> GetFocusSummaryRangeAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default) => _inner.GetFocusSummaryRangeAsync(fromDate, toDate, ct);
        public Task<string> CreateDatabaseBackupAsync(string destinationDirectory, CancellationToken ct = default) => _inner.CreateDatabaseBackupAsync(destinationDirectory, ct);
        public Task PurgeHistoryOlderThanAsync(DateOnly cutoffDate, CancellationToken ct = default) => _inner.PurgeHistoryOlderThanAsync(cutoffDate, ct);
        public Task DeleteAllUsageHistoryAsync(CancellationToken ct = default) => _inner.DeleteAllUsageHistoryAsync(ct);
        public Task<long> GetDatabaseSizeBytesAsync(CancellationToken ct = default) => _inner.GetDatabaseSizeBytesAsync(ct);
    }

    private sealed class FaultyFocusManager : IFocusManager
    {
        public FocusRuntimeState CurrentState => new(false, false, false, 0, 0, 0, string.Empty, FocusEnforcementMode.Strict, 0, []);
        public event EventHandler<FocusRuntimeState>? StateChanged { add { } remove { } }
        public event EventHandler<string>? DistractionDetected { add { } remove { } }
        public Task StartFocusAsync(FocusSessionConfig config, CancellationToken ct = default) => Task.CompletedTask;
        public void PauseFocus() { }
        public void ResumeFocus() { }
        public Task StopFocusAsync(bool completed = false, CancellationToken ct = default) =>
            throw new InvalidOperationException("Simulated focus shutdown failure.");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FaultyWellbeingMonitor : IWellbeingMonitor
    {
        public event EventHandler<ActiveBreakPrompt>? BreakDue { add { } remove { } }
        public event EventHandler<UsageLimitStatus>? LimitAlertTriggered { add { } remove { } }
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct = default) =>
            throw new InvalidOperationException("Simulated wellbeing shutdown failure.");
        public Task<IReadOnlyList<UsageLimitStatus>> GetCurrentLimitStatusesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<UsageLimitStatus>>([]);
        public IReadOnlyDictionary<long, int> GetBreakSecondsRemainingSnapshot() =>
            new Dictionary<long, int>();
        public Task SnoozeBreakAsync(long ruleId, int snoozeMinutes = 5, CancellationToken ct = default) => Task.CompletedTask;
        public Task CompleteBreakAsync(long ruleId, CancellationToken ct = default) => Task.CompletedTask;
        public Task DismissBreakAsync(long ruleId, CancellationToken ct = default) => Task.CompletedTask;
        public Task TriggerManualBreakAsync(long ruleId, CancellationToken ct = default) => Task.CompletedTask;
        public Task GrantExtraTimeAsync(long limitId, int extraMinutes = 15, CancellationToken ct = default) => Task.CompletedTask;
        public Task ReloadRulesAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TrackingLifecycleSpy : IUsageTracker
    {
        private int _stopWithResultCalls;
        private int _disposeCalls;

        public int StopWithResultCalls => Volatile.Read(ref _stopWithResultCalls);
        public int DisposeCalls => Volatile.Read(ref _disposeCalls);

        public TrackingState CurrentState => TrackingState.Stopped;
        public ForegroundAppInfo? CurrentApp => null;
        public bool IsPaused => false;
        public event EventHandler<TrackingState>? TrackingStateChanged { add { } remove { } }
        public event EventHandler<ForegroundAppInfo?>? CurrentAppChanged { add { } remove { } }
        public event EventHandler? UsageDataFlushed { add { } remove { } }
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<FlushResult> StopWithResultAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref _stopWithResultCalls);
            return Task.FromResult(new FlushResult(FlushStatus.Empty, 0, 0, null));
        }
        public Task PauseAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ResumeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task FlushPendingAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void ReloadSettings(UserSettings settings) { }
        public void InvalidateAppCache() { }
        public Task<DashboardSnapshot> GetDashboardSnapshotAsync(DateOnly date, CancellationToken ct = default) =>
            Task.FromResult(new DashboardSnapshot { Date = date });
        public Task<IReadOnlyDictionary<string, long>> GetTodayActiveSecondsByAppAsync(DateOnly date, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCalls);
            return ValueTask.CompletedTask;
        }
    }
}
