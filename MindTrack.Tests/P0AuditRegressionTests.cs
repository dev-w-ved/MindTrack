using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Data.Database;
using MindTrack.Data.Repositories;
using MindTrack.Intelligence;
using MindTrack.Tracking.SessionManager;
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
}
