using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Data.Database;
using MindTrack.Data.Repositories;
using MindTrack.Intelligence;
using MindTrack.Tracking.SessionManager;
using Xunit;

namespace MindTrack.Tests;

public sealed class UsageTrackingEngineTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SqliteUsageRepository _usageRepo;
    private readonly SqliteSettingsRepository _settingsRepo;

    public UsageTrackingEngineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"MindTrackEngineTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        var options = new DatabaseOptions(Path.Combine(_tempDir, "engine.db"), Path.Combine(_tempDir, "backups"));
        var factory = new SqliteConnectionFactory(options);
        _usageRepo = new SqliteUsageRepository(factory);
        _settingsRepo = new SqliteSettingsRepository(factory);
    }

    [Fact]
    public async Task Engine_TracksForegroundSwitch_LockPause_AndPersistsToSqlite()
    {
        var fg = new FakeForegroundMonitor();
        var idle = new FakeIdleDetector();
        var sys = new FakeSystemEventMonitor();

        var app1 = new ForegroundAppInfo(101, "code.exe", "Visual Studio Code", null, DateTimeOffset.UtcNow);
        var app2 = new ForegroundAppInfo(202, "chrome.exe", "Google Chrome", null, DateTimeOffset.UtcNow);
        fg.Current = app1;

        await using var engine = new UsageTrackingEngine(
            fg,
            idle,
            sys,
            _usageRepo,
            _settingsRepo,
            new Milestone1InsightsService());

        await engine.StartAsync();
        Assert.Equal(TrackingState.Active, engine.CurrentState);

        await Task.Delay(1200);
        fg.RaiseChanged(app2);
        await Task.Delay(1200);

        await engine.PauseAsync();
        Assert.Equal(TrackingState.Paused, engine.CurrentState);

        await engine.ResumeAsync();
        sys.RaiseLock(true);
        await Task.Delay(100);
        Assert.Equal(TrackingState.Locked, engine.CurrentState);

        sys.RaiseLock(false);
        await engine.StopAsync();

        var today = DateOnly.FromDateTime(DateTime.Now);
        var daily = await _usageRepo.GetDailyUsageAsync(today);
        Assert.True(daily.Count >= 1);
        Assert.Contains(daily, d => d.ExecutableName == "code.exe" && d.TotalActiveSeconds >= 1);
        Assert.Contains(daily, d => d.ExecutableName == "chrome.exe" && d.TotalActiveSeconds >= 1);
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

    private sealed class FakeForegroundMonitor : IForegroundMonitor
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

    private sealed class FakeIdleDetector : IIdleDetector
    {
        public TimeSpan IdleSpan { get; set; } = TimeSpan.Zero;
        public TimeSpan GetTimeSinceLastInput() => IdleSpan;
        public bool IsIdle(TimeSpan threshold) => IdleSpan >= threshold;
    }

    private sealed class FakeSystemEventMonitor : ISystemEventMonitor
    {
        public event EventHandler<bool>? SessionLockChanged;
        public event EventHandler<bool>? PowerStateChanged;
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }

        public void RaiseLock(bool locked) => SessionLockChanged?.Invoke(this, locked);
        public void RaisePower(bool suspended) => PowerStateChanged?.Invoke(this, suspended);
    }
}
