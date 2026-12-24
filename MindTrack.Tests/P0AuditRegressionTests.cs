using System.Text.Json;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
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

        public TimeSpan GetTimeSinceLastInput() => InputIdle;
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
}
