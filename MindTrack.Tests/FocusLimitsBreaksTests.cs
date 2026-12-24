using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Data.Database;
using MindTrack.Data.Repositories;
using MindTrack.Tracking.SessionManager;
using Xunit;

namespace MindTrack.Tests;

public sealed class FocusLimitsBreaksTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SqliteUsageRepository _usageRepo;
    private readonly SqliteSettingsRepository _settingsRepo;
    private readonly SqliteWellbeingRepository _wellbeingRepo;
    private readonly SqliteWebsiteRepository _websiteRepo;

    public FocusLimitsBreaksTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"MindTrackM3Tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        var options = new DatabaseOptions(Path.Combine(_tempDir, "m3.db"), Path.Combine(_tempDir, "backups"));
        var factory = new SqliteConnectionFactory(options);
        _usageRepo = new SqliteUsageRepository(factory);
        _settingsRepo = new SqliteSettingsRepository(factory);
        _wellbeingRepo = new SqliteWellbeingRepository(factory);
        _websiteRepo = new SqliteWebsiteRepository(factory);
    }

    [Fact]
    public async Task FocusManager_StrictMinimizesBlockedApps_FlexibleWarnsOnly_AndPersistsHistory()
    {
        await _usageRepo.InitializeAsync();
        var fg = new StubForegroundMonitor();
        var blocker = new StubWindowBlocker();
        var notify = new StubNotificationService();

        await using var manager = new FocusSessionManager(fg, blocker, _wellbeingRepo, _settingsRepo, notify);

        // 1. Strict mode blocks distraction
        await manager.StartFocusAsync(new FocusSessionConfig
        {
            DurationMinutes = 25,
            BreakMinutes = 0,
            Objective = "Ship Milestone 3",
            EnforcementMode = FocusEnforcementMode.Strict,
            BlockedExecutables = ["discord.exe"]
        });

        fg.Raise(new ForegroundAppInfo(555, "discord.exe", "Discord", null, DateTimeOffset.UtcNow));
        Assert.Equal(1, blocker.MinimizeCalls);
        Assert.Equal(1, manager.CurrentState.BlockedAttempts);

        await manager.StopFocusAsync(completed: true);

        // 2. Flexible mode warns only without minimizing
        await manager.StartFocusAsync(new FocusSessionConfig
        {
            DurationMinutes = 15,
            BreakMinutes = 0,
            Objective = "Reading",
            EnforcementMode = FocusEnforcementMode.Flexible,
            BlockedExecutables = ["discord.exe"]
        });

        fg.Raise(new ForegroundAppInfo(555, "discord.exe", "Discord", null, DateTimeOffset.UtcNow));
        Assert.Equal(1, blocker.MinimizeCalls); // unchanged!
        Assert.Contains(notify.Messages, m => m.Title.Contains("Soft-Block", StringComparison.OrdinalIgnoreCase));

        await manager.StopFocusAsync(completed: false);

        var recent = await _wellbeingRepo.GetRecentFocusSessionsAsync(10);
        Assert.Single(recent); // Completed 25m saved; <10s cancelled skipped
        Assert.Equal(FocusSessionStatus.Completed, recent[0].Status);
        Assert.Equal(1, recent[0].BlockedAttempts);

        var streak = await _wellbeingRepo.GetFocusStreakDaysAsync(DateOnly.FromDateTime(DateTime.Now));
        Assert.Equal(1, streak);
    }

    [Fact]
    public async Task WellbeingMonitor_Triggers75_90_100LimitAlertsOnce_AndSupportsExtraTimeAndBreakHistory()
    {
        await _usageRepo.InitializeAsync();
        var tracker = new StubUsageTracker();
        var notify = new StubNotificationService();

        // Seed default breaks verified from Migration 002
        var rules = await _wellbeingRepo.GetAllBreakRulesAsync();
        Assert.Equal(4, rules.Count);

        var savedLimit = await _wellbeingRepo.UpsertLimitAsync(new UsageLimitRule
        {
            TargetType = LimitTargetType.Application,
            TargetKey = "steam.exe",
            DisplayName = "Steam",
            DailyLimitMinutes = 60,
            IsEnabled = true
        });

        var fixedDaytime = new DateTimeOffset(2026, 12, 21, 14, 0, 0, DateTimeOffset.Now.Offset).ToUniversalTime();
        await using var monitor = new WellbeingMonitorService(
            tracker, _websiteRepo, _wellbeingRepo, _wellbeingRepo, _settingsRepo, notify,
            utcNowProvider: () => fixedDaytime);
        await monitor.ReloadRulesAsync();

        // 46 minutes = 76.6% -> Warn75
        tracker.AppSeconds["steam.exe"] = 46 * 60;
        await monitor.EvaluateTickAsync();
        Assert.Single(notify.Messages);
        Assert.Contains("75%", notify.Messages[0].Title);

        // Second tick at same 76% -> no duplicate notification!
        await monitor.EvaluateTickAsync();
        Assert.Single(notify.Messages);

        // 55 minutes = 91.6% -> Warn90
        tracker.AppSeconds["steam.exe"] = 55 * 60;
        await monitor.EvaluateTickAsync();
        Assert.Equal(2, notify.Messages.Count);
        Assert.Contains("90%", notify.Messages[1].Title);

        // 60 minutes = 100% -> Reached100
        tracker.AppSeconds["steam.exe"] = 60 * 60;
        await monitor.EvaluateTickAsync();
        Assert.Equal(3, notify.Messages.Count);
        Assert.Contains("Reached", notify.Messages[2].Title);

        // Grant +15m extra time -> total budget 75m (60/75 = 80% -> back below 90%)
        await monitor.GrantExtraTimeAsync(savedLimit.Id, 15);
        await monitor.EvaluateTickAsync();
        Assert.Equal(3, notify.Messages.Count); // does not re-spam 75%

        // Hit 75m -> new 100% reached
        tracker.AppSeconds["steam.exe"] = 75 * 60;
        await monitor.EvaluateTickAsync();
        Assert.Equal(4, notify.Messages.Count);

        // Test Break completion & snooze history persistence
        await monitor.SnoozeBreakAsync(rules[0].Id, 5);
        await monitor.CompleteBreakAsync(rules[0].Id);
        var history = await _wellbeingRepo.GetRecentBreakHistoryAsync(10);
        Assert.Equal(2, history.Count);
        Assert.Contains(history, h => h.ActionTaken == BreakActionTaken.Completed);
        Assert.Contains(history, h => h.ActionTaken == BreakActionTaken.Snoozed);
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
        public void Raise(ForegroundAppInfo app)
        {
            Current = app;
            ForegroundChanged?.Invoke(this, app);
        }
    }

    private sealed class StubWindowBlocker : IWindowBlocker
    {
        public int MinimizeCalls { get; private set; }
        public bool TryMinimizeForegroundWindow(int expectedProcessId, string executableName)
        {
            MinimizeCalls++;
            return true;
        }
    }

    private sealed class StubNotificationService : INotificationService
    {
        public List<(string Title, string Message, bool IsWarning)> Messages { get; } = [];
        public void ShowNotification(string title, string message, bool isWarning = false)
            => Messages.Add((title, message, isWarning));
    }

    private sealed class StubUsageTracker : IUsageTracker
    {
        public Dictionary<string, long> AppSeconds { get; } = new(StringComparer.OrdinalIgnoreCase);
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
        public Task<DashboardSnapshot> GetDashboardSnapshotAsync(DateOnly date, CancellationToken ct = default)
            => Task.FromResult(new DashboardSnapshot { Date = date });
        public Task<IReadOnlyDictionary<string, long>> GetTodayActiveSecondsByAppAsync(DateOnly date, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>(AppSeconds, StringComparer.OrdinalIgnoreCase));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
