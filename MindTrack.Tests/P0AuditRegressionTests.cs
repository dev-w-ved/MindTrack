using System.Text.Json;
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
using MindTrack.Tracking.IdleDetection;
using MindTrack.Tracking.SessionManager;
using MindTrack.Tracking.WindowsIntegration;
using Xunit;

namespace MindTrack.Tests;

public sealed class P0AuditRegressionTests : IDisposable
{
    private readonly string _tempDir;

    public P0AuditRegressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"MindTrackP0Tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task C1_IdleTransition_BackdatesFlushedAndUnflushedPreDetectionIdleToIdle()
    {
        var options = new DatabaseOptions(Path.Combine(_tempDir, "c1_backdate.db"), Path.Combine(_tempDir, "backups"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        await usageRepo.InitializeAsync();
        await settingsRepo.SaveSettingsAsync(new UserSettings
        {
            HasCompletedOnboarding = true,
            TrackingEnabled = true,
            IdleThresholdSeconds = 15,
            KeepActiveDuringMedia = true
        });

        var fg = new StubForegroundMonitor();
        var idle = new StubIdleDetector { SimulatedInputIdle = TimeSpan.Zero };
        var sys = new StubSystemMonitor();
        var app = new AppRecord { ExecutableName = "notepad.exe", DisplayName = "Notepad" };
        fg.Current = new ForegroundAppInfo(101, app.ExecutableName, app.DisplayName, null, DateTimeOffset.UtcNow);

        await using var engine = new UsageTrackingEngine(
            fg,
            idle,
            sys,
            usageRepo,
            settingsRepo,
            new Milestone1InsightsService());

        await engine.StartAsync();
        Assert.Equal(TrackingState.Active, engine.CurrentState);

        // User was actually idle below threshold (14s < 15s) and flush persisted ActiveSeconds to SQLite.
        await Task.Delay(2100);
        idle.SimulatedInputIdle = TimeSpan.FromSeconds(14);
        fg.RaiseChanged(fg.Current);
        await Task.Delay(200);
        await engine.FlushPendingAsync();

        var today = DateOnly.FromDateTime(DateTime.Now);
        var midDaily = await usageRepo.GetDailyUsageAsync(today);
        var midRow = Assert.Single(midDaily, d => d.ExecutableName == "notepad.exe");
        Assert.True(midRow.TotalActiveSeconds >= 2, $"Expected flushed active >= 2s before idle detection, got {midRow.TotalActiveSeconds}s");

        // Crossing threshold triggers Active -> Idle; pre-detection idle must move from Active to Idle in SQLite too.
        await Task.Delay(1100);
        idle.SimulatedInputIdle = TimeSpan.FromSeconds(16);
        fg.RaiseChanged(fg.Current);
        await Task.Delay(300);
        await engine.StopAsync();

        var finalDaily = await usageRepo.GetDailyUsageAsync(today);
        var finalRow = Assert.Single(finalDaily, d => d.ExecutableName == "notepad.exe");
        Assert.Equal(0, finalRow.TotalActiveSeconds);
        Assert.True(finalRow.TotalIdleSeconds >= 3, $"Expected idle >= 3s after back-dating, got {finalRow.TotalIdleSeconds}s");
    }

    [Fact]
    public async Task C1_IdleTransition_DoesNotBackdate_WhenMediaKeptUserActive()
    {
        var options = new DatabaseOptions(Path.Combine(_tempDir, "c1_media.db"), Path.Combine(_tempDir, "backups"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        await usageRepo.InitializeAsync();
        await settingsRepo.SaveSettingsAsync(new UserSettings
        {
            HasCompletedOnboarding = true,
            TrackingEnabled = true,
            IdleThresholdSeconds = 15,
            KeepActiveDuringMedia = true
        });

        var fg = new StubForegroundMonitor();
        var idle = new StubIdleDetector
        {
            SimulatedInputIdle = TimeSpan.FromSeconds(20),
            SimulatedMediaActive = true
        };
        var sys = new StubSystemMonitor();
        var app = new AppRecord { ExecutableName = "vlc.exe", DisplayName = "VLC Media Player" };
        fg.Current = new ForegroundAppInfo(202, app.ExecutableName, app.DisplayName, null, DateTimeOffset.UtcNow);

        await using var engine = new UsageTrackingEngine(
            fg,
            idle,
            sys,
            usageRepo,
            settingsRepo,
            new Milestone1InsightsService());

        await engine.StartAsync();
        Assert.Equal(TrackingState.Active, engine.CurrentState);

        // User watches media for 2+ seconds past input threshold.
        await Task.Delay(2100);
        fg.RaiseChanged(fg.Current);
        await Task.Delay(200);

        // Now media pauses/stops -> transitions to Idle. Genuine media watching must remain Active.
        idle.SimulatedMediaActive = false;
        idle.SimulatedInputIdle = TimeSpan.FromSeconds(25);
        fg.RaiseChanged(fg.Current);
        await Task.Delay(300);
        await engine.StopAsync();

        var today = DateOnly.FromDateTime(DateTime.Now);
        var finalDaily = await usageRepo.GetDailyUsageAsync(today);
        var row = Assert.Single(finalDaily, d => d.ExecutableName == "vlc.exe");
        Assert.True(row.TotalActiveSeconds >= 2, $"Media active time should not be back-dated into idle; got {row.TotalActiveSeconds}s");
    }

    [Fact]
    public void C3_MaximizedWindowWithCaption_IsNotTreatedAsFullscreen_WhileTrueFullscreenStillCounts()
    {
        var mon = new NativeMethods.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
        var probe = new FakeIdleSystemProbe
        {
            InputIdle = TimeSpan.FromMinutes(5),
            NotificationState = NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_ACCEPTS_NOTIFICATIONS,
            WindowMetrics = new ForegroundWindowMetrics(
                "Chrome_WidgetWin_1",
                mon,
                mon,
                IsZoomed: true,
                Style: NativeMethods.WS_CAPTION)
        };

        var detector = new Win32IdleDetector(probe, TimeSpan.FromHours(3));
        var maximizedEval = detector.EvaluateIdle(TimeSpan.FromMinutes(2), true, 123, "chrome.exe");
        Assert.True(maximizedEval.IsIdle);
        Assert.False(maximizedEval.KeptActiveByMediaOrController);

        // Chrome F11 / HTML5 fullscreen removes WS_CAPTION -> real fullscreen counts
        probe.WindowMetrics = new ForegroundWindowMetrics(
            "Chrome_WidgetWin_1",
            mon,
            mon,
            IsZoomed: true,
            Style: 0);
        var fullscreenEval = detector.EvaluateIdle(TimeSpan.FromMinutes(2), true, 123, "chrome.exe");
        Assert.False(fullscreenEval.IsIdle);
        Assert.True(fullscreenEval.KeptActiveByMediaOrController);

        // Exclusive D3D game or presentation mode counts too
        probe.WindowMetrics = new ForegroundWindowMetrics("Notepad", mon, mon, IsZoomed: true, Style: NativeMethods.WS_CAPTION);
        probe.NotificationState = NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_PRESENTATION_MODE;
        Assert.False(detector.EvaluateIdle(TimeSpan.FromMinutes(2), true, 456, "powerpnt.exe").IsIdle);
    }

    [Fact]
    public void C3_MediaGracePeriod_ExpiresAfterMaxLimit_AndResetsOnPhysicalInput()
    {
        var probe = new FakeIdleSystemProbe
        {
            InputIdle = TimeSpan.FromMinutes(20),
            AudioPlaying = true
        };
        var detector = new Win32IdleDetector(probe, maxMediaGraceDuration: TimeSpan.FromHours(3));

        // Within 3 hours -> media keeps user active
        var withinGrace = detector.EvaluateIdle(TimeSpan.FromMinutes(2), true, 123, "vlc.exe");
        Assert.False(withinGrace.IsIdle);
        Assert.True(withinGrace.KeptActiveByMediaOrController);

        // Exceeds 3-hour cap without physical input -> marked idle
        probe.InputIdle = TimeSpan.FromHours(3);
        var expired = detector.EvaluateIdle(TimeSpan.FromMinutes(2), true, 123, "vlc.exe");
        Assert.True(expired.IsIdle);
        Assert.False(expired.KeptActiveByMediaOrController);

        // Physical input returns -> resets grace eligibility
        probe.InputIdle = TimeSpan.FromSeconds(1);
        Assert.False(detector.EvaluateIdle(TimeSpan.FromMinutes(2), true, 123, "vlc.exe").IsIdle);
    }

    [Fact]
    public async Task C6_BrowserBridge_ReturnsDesktopIdleThresholdAndMediaSetting()
    {
        var options = new DatabaseOptions(Path.Combine(_tempDir, "c6_bridge.db"), Path.Combine(_tempDir, "backups"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var websiteRepo = new SqliteWebsiteRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);
        await usageRepo.InitializeAsync();
        await settingsRepo.SaveSettingsAsync(new UserSettings
        {
            HasCompletedOnboarding = true,
            WebsiteTrackingEnabled = true,
            IdleThresholdSeconds = 300,
            KeepActiveDuringMedia = false
        });

        await using var bridge = new BrowserBridgeServer(
            websiteRepo,
            settingsRepo,
            wellbeingRepo,
            new StubUsageTracker(),
            new StubFocusManager(),
            pipeNameOverride: $"MindTrackTest_{Guid.NewGuid():N}");

        var respJson = await bridge.ProcessIncomingMessageJsonAsync("""{"type":"status","domain":"github.com","browser":"Microsoft Edge"}""");
        using var doc = JsonDocument.Parse(respJson);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(300, doc.RootElement.GetProperty("idleThresholdSeconds").GetInt32());
        Assert.False(doc.RootElement.GetProperty("keepActiveDuringMedia").GetBoolean());

        // Values below Chrome's 15-second chrome.idle minimum are clamped to 15.
        await settingsRepo.SaveSettingsAsync(new UserSettings
        {
            HasCompletedOnboarding = true,
            WebsiteTrackingEnabled = true,
            IdleThresholdSeconds = 5,
            KeepActiveDuringMedia = true
        });
        var clampedJson = await bridge.ProcessIncomingMessageJsonAsync("""{"type":"status","domain":"github.com"}""");
        using var doc2 = JsonDocument.Parse(clampedJson);
        Assert.Equal(15, doc2.RootElement.GetProperty("idleThresholdSeconds").GetInt32());
        Assert.True(doc2.RootElement.GetProperty("keepActiveDuringMedia").GetBoolean());
    }

    [Fact]
    public async Task C5_RestoreFromBackup_CreatesPreRestoreBackup_AndReplacesAtomically()
    {
        var dbPath = Path.Combine(_tempDir, "c5.db");
        var backupDir = Path.Combine(_tempDir, "backups");
        var options = new DatabaseOptions(dbPath, backupDir);
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        await usageRepo.InitializeAsync();

        var appBefore = await usageRepo.UpsertApplicationAsync("before.exe", "Before App", null, AppCategory.Productive, DateTimeOffset.UtcNow);
        var today = DateOnly.FromDateTime(DateTime.Now);
        await usageRepo.PersistSessionsBatchAsync([
            new UsageSession
            {
                AppId = appBefore.Id,
                ExecutableName = "before.exe",
                DisplayName = "Before App",
                StartUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
                EndUtc = DateTimeOffset.UtcNow,
                LocalDate = today.ToString("yyyy-MM-dd"),
                LocalHour = DateTime.Now.Hour,
                ActiveSeconds = 120,
                EndReason = SessionEndReason.Checkpoint
            }
        ]);

        var backupPath = await usageRepo.CreateDatabaseBackupAsync(backupDir);

        // Record new activity AFTER backup was taken.
        var appAfter = await usageRepo.UpsertApplicationAsync("after.exe", "After App", null, AppCategory.Neutral, DateTimeOffset.UtcNow);
        await usageRepo.PersistSessionsBatchAsync([
            new UsageSession
            {
                AppId = appAfter.Id,
                ExecutableName = "after.exe",
                DisplayName = "After App",
                StartUtc = DateTimeOffset.UtcNow.AddMinutes(-2),
                EndUtc = DateTimeOffset.UtcNow,
                LocalDate = today.ToString("yyyy-MM-dd"),
                LocalHour = DateTime.Now.Hour,
                ActiveSeconds = 90,
                EndReason = SessionEndReason.Checkpoint
            }
        ]);

        Assert.Empty(Directory.GetFiles(backupDir, "mindtrack-pre-restore-*.db"));

        var ok = await usageRepo.RestoreFromBackupAsync(backupPath);
        Assert.True(ok);

        // Restored live DB has before.exe and not after.exe.
        var appsAfterRestore = await usageRepo.GetAllApplicationsAsync();
        Assert.Contains(appsAfterRestore, a => a.ExecutableName == "before.exe");
        Assert.DoesNotContain(appsAfterRestore, a => a.ExecutableName == "after.exe");

        // Pre-restore backup was created automatically and preserves after.exe!
        var preRestoreFiles = Directory.GetFiles(backupDir, "mindtrack-pre-restore-*.db");
        var preRestoreFile = Assert.Single(preRestoreFiles);
        var preFactory = new SqliteConnectionFactory(new DatabaseOptions(preRestoreFile, backupDir));
        var preRepo = new SqliteUsageRepository(preFactory);
        var preApps = await preRepo.GetAllApplicationsAsync();
        Assert.Contains(preApps, a => a.ExecutableName == "after.exe");

        // No leftover staging/rollback temp files remain.
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
    }

    [Fact]
    public async Task C5_SettingsViewModel_RestoreRequiresConfirmation_AndPausesTrackingDuringRestore()
    {
        var dbPath = Path.Combine(_tempDir, "c5_vm.db");
        var backupDir = Path.Combine(_tempDir, "backups_vm");
        var options = new DatabaseOptions(dbPath, backupDir);
        var factory = new SqliteConnectionFactory(options);
        var realUsageRepo = new SqliteUsageRepository(factory);
        await realUsageRepo.InitializeAsync();
        var backupPath = await realUsageRepo.CreateDatabaseBackupAsync(backupDir);

        var tracker = new RecordingRestoreTracker();
        var usageRepoSpy = new RestoreSpyUsageRepository(realUsageRepo, () => tracker.Calls.Add(tracker.IsPaused ? "RestoreWhilePaused" : "RestoreWhileRunning"));
        var settingsRepo = new SqliteSettingsRepository(factory);
        var settingsService = new SettingsService(settingsRepo);
        var websiteRepo = new SqliteWebsiteRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);
        var monitor = new WellbeingMonitorService(
            tracker,
            websiteRepo,
            wellbeingRepo,
            wellbeingRepo,
            settingsRepo,
            new StubNotificationService(),
            settingsService);

        using var vm = new SettingsViewModel(
            settingsService,
            usageRepoSpy,
            websiteRepo,
            tracker,
            monitor,
            new StubStartupManager(),
            new ThemeService(),
            options);

        await vm.LoadAsync();
        Assert.NotNull(vm.SelectedBackup);
        Assert.False(tracker.IsPaused);

        // First click must arm confirmation without invoking restore.
        vm.RestoreBackupCommand.Execute(null);
        await Task.Delay(250);
        Assert.Equal(0, usageRepoSpy.RestoreCalls);

        // Second click pauses tracking, executes restore while paused, then resumes tracking.
        vm.RestoreBackupCommand.Execute(null);
        await Task.Delay(500);
        Assert.Equal(1, usageRepoSpy.RestoreCalls);
        Assert.Contains("RestoreWhilePaused", tracker.Calls);
        Assert.DoesNotContain("RestoreWhileRunning", tracker.Calls);
        Assert.False(tracker.IsPaused);
    }

    [Fact]
    public async Task C4_ViewModelsAndWindow_AreScopedAndGarbageCollectedWhenWindowScopeDisposes()
    {
        var services = new ServiceCollection();
        global::MindTrack.App.App.ConfigureServices(services);
        services.AddSingleton(new DatabaseOptions(Path.Combine(_tempDir, "c4.db"), Path.Combine(_tempDir, "backups_c4")));

        var uiTypes = new[]
        {
            typeof(MainWindow),
            typeof(MainViewModel),
            typeof(OverviewViewModel),
            typeof(ScreenTimeViewModel),
            typeof(ApplicationsViewModel),
            typeof(WebsitesViewModel),
            typeof(FocusViewModel),
            typeof(LimitsViewModel),
            typeof(BreaksViewModel),
            typeof(InsightsViewModel),
            typeof(SettingsViewModel)
        };

        foreach (var t in uiTypes)
        {
            var descriptor = Assert.Single(services, d => d.ServiceType == t);
            Assert.Equal(ServiceLifetime.Scoped, descriptor.Lifetime);
        }

        await using var rootProvider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        // Resolving MainViewModel directly from root without a window scope must be rejected.
        Assert.Throws<InvalidOperationException>(() => rootProvider.GetRequiredService<MainViewModel>());

        // Simulate opening and closing a window via an IServiceScope and verify ViewModels are collected.
        var (weakMain, weakOverview, weakSettings) = OpenAndCloseWindowScope(rootProvider);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(weakMain.IsAlive, "MainViewModel leaked after window scope disposal.");
        Assert.False(weakOverview.IsAlive, "OverviewViewModel leaked after window scope disposal.");
        Assert.False(weakSettings.IsAlive, "SettingsViewModel leaked after window scope disposal.");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (WeakReference Main, WeakReference Overview, WeakReference Settings) OpenAndCloseWindowScope(IServiceProvider rootProvider)
    {
        using var windowScope = rootProvider.CreateScope();
        var mainVm = windowScope.ServiceProvider.GetRequiredService<MainViewModel>();
        var weakMain = new WeakReference(mainVm);
        var weakOverview = new WeakReference(mainVm.Overview);
        var weakSettings = new WeakReference(mainVm.Settings);
        mainVm.Dispose();
        return (weakMain, weakOverview, weakSettings);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup lock.
        }
    }

    private sealed class StubForegroundMonitor : IForegroundMonitor
    {
        public ForegroundAppInfo? Current { get; set; }
        public event EventHandler<ForegroundAppInfo?>? ForegroundChanged;
        public ForegroundAppInfo? GetCurrentForegroundApp() => Current;
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }

        public void RaiseChanged(ForegroundAppInfo? app)
        {
            Current = app;
            ForegroundChanged?.Invoke(this, app);
        }
    }

    private sealed class StubIdleDetector : IIdleDetector
    {
        public TimeSpan SimulatedInputIdle { get; set; }
        public bool SimulatedMediaActive { get; set; }
        public TimeSpan GetTimeSinceLastInput() => SimulatedInputIdle;
        public bool IsIdle(TimeSpan threshold) => SimulatedInputIdle >= threshold;
        public bool IsIdle(TimeSpan threshold, bool keepActiveDuringMedia, int foregroundPid, string? foregroundExe)
            => SimulatedInputIdle >= threshold && !(keepActiveDuringMedia && SimulatedMediaActive);
    }

    private sealed class StubSystemMonitor : ISystemEventMonitor
    {
        public event EventHandler<bool>? SessionLockChanged { add { } remove { } }
        public event EventHandler<bool>? PowerStateChanged { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class FakeIdleSystemProbe : IIdleSystemProbe
    {
        public TimeSpan InputIdle { get; set; }
        public NativeMethods.QUERY_USER_NOTIFICATION_STATE NotificationState { get; set; } =
            NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_ACCEPTS_NOTIFICATIONS;
        public ForegroundWindowMetrics WindowMetrics { get; set; }
        public bool HasWindow { get; set; } = true;
        public bool AudioPlaying { get; set; }
        public bool ControllerActive { get; set; }
        public bool ControllerMoved { get; set; }

        public bool TryGetTimeSinceLastInput(out TimeSpan elapsed)
        {
            elapsed = InputIdle;
            return true;
        }
        public long GetMonotonicTicks() => System.Diagnostics.Stopwatch.GetTimestamp();
        public bool TryGetNotificationState(out NativeMethods.QUERY_USER_NOTIFICATION_STATE state)
        {
            state = NotificationState;
            return true;
        }
        public bool TryGetForegroundWindowMetrics(out ForegroundWindowMetrics metrics)
        {
            metrics = WindowMetrics;
            return HasWindow;
        }
        public bool IsForegroundAudioPlaying(int foregroundPid, string? foregroundExe) => AudioPlaying;
        public bool IsControllerRecentlyActive(TimeSpan threshold, out bool physicallyMovedRecently)
        {
            physicallyMovedRecently = ControllerMoved;
            return ControllerActive;
        }
    }

    private sealed class StubUsageTracker : IUsageTracker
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

    private sealed class StubFocusManager : IFocusManager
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

    private sealed class StubNotificationService : INotificationService
    {
        public void ShowNotification(string title, string message, bool isWarning = false) { }
    }

    private sealed class StubStartupManager : IStartupManager
    {
        public bool IsStartupEnabled() => false;
        public void SetStartupEnabled(bool enabled) { }
    }

    private sealed class RecordingRestoreTracker : IUsageTracker
    {
        public List<string> Calls { get; } = [];
        public TrackingState CurrentState => IsPaused ? TrackingState.Paused : TrackingState.Active;
        public ForegroundAppInfo? CurrentApp => null;
        public bool IsPaused { get; private set; }
        public event EventHandler<TrackingState>? TrackingStateChanged { add { } remove { } }
        public event EventHandler<ForegroundAppInfo?>? CurrentAppChanged { add { } remove { } }
        public event EventHandler? UsageDataFlushed { add { } remove { } }
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task PauseAsync(CancellationToken ct = default)
        {
            IsPaused = true;
            Calls.Add("Pause");
            return Task.CompletedTask;
        }
        public Task ResumeAsync(CancellationToken ct = default)
        {
            IsPaused = false;
            Calls.Add("Resume");
            return Task.CompletedTask;
        }
        public Task PauseForMaintenanceAsync(CancellationToken ct = default)
        {
            IsPaused = true;
            Calls.Add("PauseMaintenance");
            return Task.CompletedTask;
        }
        public Task ResumeFromMaintenanceAsync(CancellationToken ct = default)
        {
            IsPaused = false;
            Calls.Add("ResumeMaintenance");
            return Task.CompletedTask;
        }
        public Task ResetTrackedStateAfterHistoryDeleteAsync(CancellationToken ct = default)
        {
            Calls.Add("ResetState");
            return Task.CompletedTask;
        }
        public Task FlushPendingAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void ReloadSettings(UserSettings settings) { }
        public void InvalidateAppCache() { }
        public Task<DashboardSnapshot> GetDashboardSnapshotAsync(DateOnly date, CancellationToken ct = default) =>
            Task.FromResult(new DashboardSnapshot { Date = date });
        public Task<IReadOnlyDictionary<string, long>> GetTodayActiveSecondsByAppAsync(DateOnly date, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RestoreSpyUsageRepository : IUsageRepository
    {
        private readonly SqliteUsageRepository _inner;
        private readonly Action _onRestore;
        public int RestoreCalls { get; private set; }

        public RestoreSpyUsageRepository(SqliteUsageRepository inner, Action onRestore)
        {
            _inner = inner;
            _onRestore = onRestore;
        }

        public Task InitializeAsync(CancellationToken ct = default) => _inner.InitializeAsync(ct);
        public Task<AppRecord> UpsertApplicationAsync(string exe, string display, string? path, AppCategory cat, DateTimeOffset seen, CancellationToken ct = default) =>
            _inner.UpsertApplicationAsync(exe, display, path, cat, seen, ct);
        public Task UpdateApplicationCategoryAsync(long appId, AppCategory cat, bool userAssigned, CancellationToken ct = default) =>
            _inner.UpdateApplicationCategoryAsync(appId, cat, userAssigned, ct);
        public Task UpdateApplicationExclusionAsync(long appId, bool isExcluded, CancellationToken ct = default) =>
            _inner.UpdateApplicationExclusionAsync(appId, isExcluded, ct);
        public Task<IReadOnlyList<AppRecord>> GetAllApplicationsAsync(CancellationToken ct = default) => _inner.GetAllApplicationsAsync(ct);
        public Task PersistSessionsBatchAsync(IReadOnlyList<UsageSession> sessions, CancellationToken ct = default) => _inner.PersistSessionsBatchAsync(sessions, ct);
        public Task<IReadOnlyList<DailyUsageSummary>> GetDailyUsageAsync(DateOnly date, CancellationToken ct = default) => _inner.GetDailyUsageAsync(date, ct);
        public Task<IReadOnlyList<DailyUsageSummary>> GetUsageRangeAsync(DateOnly from, DateOnly to, CancellationToken ct = default) => _inner.GetUsageRangeAsync(from, to, ct);
        public Task<IReadOnlyList<DailyUsageSummary>> GetApplicationDailyHistoryAsync(long appId, DateOnly from, DateOnly to, CancellationToken ct = default) =>
            _inner.GetApplicationDailyHistoryAsync(appId, from, to, ct);
        public Task<IReadOnlyList<UsageSession>> GetSessionsForDateAsync(DateOnly date, CancellationToken ct = default) => _inner.GetSessionsForDateAsync(date, ct);
        public Task<IReadOnlyList<HourlyActivityPoint>> GetHourlyActivityAsync(DateOnly date, CancellationToken ct = default) => _inner.GetHourlyActivityAsync(date, ct);
        public Task<FocusSummarySnapshot> GetFocusSummaryAsync(DateOnly date, CancellationToken ct = default) => _inner.GetFocusSummaryAsync(date, ct);
        public Task<FocusSummarySnapshot> GetFocusSummaryRangeAsync(DateOnly from, DateOnly to, CancellationToken ct = default) => _inner.GetFocusSummaryRangeAsync(from, to, ct);
        public Task<string> CreateDatabaseBackupAsync(string dir, CancellationToken ct = default) => _inner.CreateDatabaseBackupAsync(dir, ct);
        public Task PurgeHistoryOlderThanAsync(DateOnly cutoff, CancellationToken ct = default) => _inner.PurgeHistoryOlderThanAsync(cutoff, ct);
        public Task DeleteAllUsageHistoryAsync(CancellationToken ct = default) => _inner.DeleteAllUsageHistoryAsync(ct);
        public Task DeleteAllUsageHistoryAsync(bool delBackups, bool delLimits, CancellationToken ct = default) =>
            _inner.DeleteAllUsageHistoryAsync(delBackups, delLimits, ct);
        public Task<long> GetDatabaseSizeBytesAsync(CancellationToken ct = default) => _inner.GetDatabaseSizeBytesAsync(ct);
        public Task<bool> RestoreFromBackupAsync(string backupFilePath, CancellationToken ct = default)
        {
            RestoreCalls++;
            _onRestore();
            return _inner.RestoreFromBackupAsync(backupFilePath, ct);
        }
    }
}
