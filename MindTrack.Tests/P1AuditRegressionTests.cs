using System.Diagnostics;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Data.Database;
using MindTrack.Data.Repositories;
using MindTrack.Intelligence;
using MindTrack.Tracking.SessionManager;
using Xunit;

namespace MindTrack.Tests;

public sealed class P1AuditRegressionTests : IDisposable
{
    private readonly string _tempDir;

    public P1AuditRegressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"MindTrackP1Tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task H1_RunBackgroundStep_FlushesReconcilesAndRetriesHookOnMonotonicElapsed_EvenWhenWallClockMovesBackward()
    {
        var options = new DatabaseOptions(Path.Combine(_tempDir, "h1_monotonic.db"), Path.Combine(_tempDir, "backups"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        await usageRepo.InitializeAsync();
        await settingsRepo.SaveSettingsAsync(new UserSettings
        {
            HasCompletedOnboarding = true,
            TrackingEnabled = true,
            IdleThresholdSeconds = 120
        });

        var app1 = new ForegroundAppInfo(101, "code.exe", "VS Code", null, DateTimeOffset.UtcNow);
        var app2 = new ForegroundAppInfo(102, "firefox.exe", "Firefox", null, DateTimeOffset.UtcNow);
        var fg = new TestForegroundMonitor { Current = app1, HookActive = false, TryStartSucceeds = false };
        var idle = new TestIdleDetector();
        var sys = new TestSystemMonitor();

        await using var engine = new UsageTrackingEngine(
            fg,
            idle,
            sys,
            usageRepo,
            settingsRepo,
            new Milestone1InsightsService());

        var flushedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.UsageDataFlushed += (_, _) => flushedTcs.TrySetResult();

        ForegroundAppInfo? reconciledTo = null;
        engine.CurrentAppChanged += (_, app) => reconciledTo = app;

        await engine.StartAsync();

        // Simulate foreground changing without hook notification, hook recovery becoming possible,
        // and wall clock jumping backward by 2 hours while monotonic Stopwatch advances by 35 seconds.
        fg.Current = app2;
        fg.TryStartSucceeds = true;
        var initialTryStarts = fg.TryStartCalls;

        var backwardWallClock = DateTimeOffset.UtcNow.AddHours(-2);
        var mono35sLater = Stopwatch.GetTimestamp() + (35 * Stopwatch.Frequency);

        await engine.RunBackgroundStepAsync(backwardWallClock, mono35sLater);

        Assert.True(fg.TryStartCalls > initialTryStarts, "Hook recovery retry must trigger on monotonic elapsed time even when wall clock moved backward.");
        Assert.True(fg.HookActive, "Hook should recover during step.");
        Assert.Equal("firefox.exe", reconciledTo?.ExecutableName);
        Assert.True(flushedTcs.Task.IsCompletedSuccessfully, "Periodic flush must still fire on monotonic elapsed time when wall clock moved backward.");

        var today = DateOnly.FromDateTime(backwardWallClock.LocalDateTime);
        var rows = await usageRepo.GetDailyUsageAsync(today);
        Assert.Contains(rows, r => r.ExecutableName == "code.exe" && r.TotalActiveSeconds > 0);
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
            // Ignore temp cleanup contention.
        }
    }

    private sealed class TestForegroundMonitor : IForegroundMonitor
    {
        public bool IsHookActive => HookActive;
        public bool HookActive { get; set; }
        public bool TryStartSucceeds { get; set; } = true;
        public int TryStartCalls { get; private set; }
        public ForegroundAppInfo? Current { get; set; }

        public event EventHandler<ForegroundAppInfo?>? ForegroundChanged { add { } remove { } }
        public event EventHandler<string>? HookFaulted { add { } remove { } }

        public bool TryStart(out string? errorReason)
        {
            TryStartCalls++;
            if (TryStartSucceeds)
            {
                HookActive = true;
                errorReason = null;
                return true;
            }

            HookActive = false;
            errorReason = "simulated failure";
            return false;
        }

        public void Start() => TryStart(out _);
        public void Stop() => HookActive = false;
        public void Dispose() { }
        public ForegroundAppInfo? GetCurrentForegroundApp() => Current;
    }

    private sealed class TestIdleDetector : IIdleDetector
    {
        public TimeSpan GetTimeSinceLastInput() => TimeSpan.Zero;
        public bool IsIdle(TimeSpan threshold) => false;
        public bool IsIdle(TimeSpan threshold, bool keepActiveDuringMedia, int foregroundPid, string? foregroundExe) => false;
        public IdleEvaluation EvaluateIdle(TimeSpan threshold, bool keepActiveDuringMedia, int foregroundPid, string? foregroundExe) =>
            new(false, TimeSpan.Zero, false);
    }

    private sealed class TestSystemMonitor : ISystemEventMonitor
    {
        public bool IsSessionLocked => false;
        public bool IsSystemSuspended => false;
        public event EventHandler<bool>? SessionLockChanged { add { } remove { } }
        public event EventHandler<bool>? PowerStateChanged { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }
}
