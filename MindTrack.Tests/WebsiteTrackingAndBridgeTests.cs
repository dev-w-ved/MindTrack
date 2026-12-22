using System.Text.Json;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;
using MindTrack.Data.Database;
using MindTrack.Data.Repositories;
using MindTrack.Tracking.SessionManager;
using MindTrack.Tracking.WindowsIntegration;
using Xunit;

namespace MindTrack.Tests;

public sealed class WebsiteTrackingAndBridgeTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SqliteUsageRepository _usageRepo;
    private readonly SqliteSettingsRepository _settingsRepo;
    private readonly SqliteWebsiteRepository _websiteRepo;
    private readonly SqliteWellbeingRepository _wellbeingRepo;

    public WebsiteTrackingAndBridgeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"MindTrackM4Tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        var options = new DatabaseOptions(Path.Combine(_tempDir, "m4.db"), Path.Combine(_tempDir, "backups"));
        var factory = new SqliteConnectionFactory(options);
        _usageRepo = new SqliteUsageRepository(factory);
        _settingsRepo = new SqliteSettingsRepository(factory);
        _websiteRepo = new SqliteWebsiteRepository(factory);
        _wellbeingRepo = new SqliteWellbeingRepository(factory);
    }

    [Fact]
    public void WebsiteCategorizer_NormalizesDomainsAndResolvesCategories()
    {
        Assert.Equal("youtube.com", WebsiteCategorizer.NormalizeDomain("https://www.youtube.com/watch?v=123"));
        Assert.Equal("github.com", WebsiteCategorizer.NormalizeDomain("WWW.GitHub.com/user/repo"));
        Assert.Equal(AppCategory.Entertainment, WebsiteCategorizer.GetDefaultCategory("youtube.com"));
        Assert.Equal(AppCategory.Productive, WebsiteCategorizer.GetDefaultCategory("github.com"));
        Assert.Equal(AppCategory.Education, WebsiteCategorizer.GetDefaultCategory("en.wikipedia.org"));
        Assert.Equal(AppCategory.Social, WebsiteCategorizer.GetDefaultCategory("instagram.com"));
    }

    [Fact]
    public async Task BrowserBridge_PersistsHeartbeat_AndEnforcesWebsiteLimitsAndFocusBlocks()
    {
        await _usageRepo.InitializeAsync();

        var tracker = new StubUsageTracker();
        var focus = new StubFocusManager
        {
            CurrentState = new FocusRuntimeState(
                IsRunning: true,
                IsPaused: false,
                IsInPostFocusBreak: false,
                RemainingSeconds: 600,
                PlannedSeconds: 1500,
                Progress: 0.6,
                Objective: "Focus",
                EnforcementMode: FocusEnforcementMode.Strict,
                BlockedAttempts: 0,
                BlockedExecutables: [],
                BlockedWebsites: ["reddit.com"])
        };

        await _wellbeingRepo.UpsertLimitAsync(new UsageLimitRule
        {
            TargetType = LimitTargetType.Website,
            TargetKey = "youtube.com",
            DisplayName = "youtube.com",
            DailyLimitMinutes = 1,
            IsEnabled = true
        });

        await using var bridge = new BrowserBridgeServer(_websiteRepo, _settingsRepo, _wellbeingRepo, tracker, focus);

        // 1. Disabled by default -> heartbeat ignored
        var disabledResp = await bridge.ProcessIncomingMessageJsonAsync("""{"type":"heartbeat","domain":"github.com","browser":"Google Chrome","activeSeconds":10,"visitDelta":1}""");
        using (var dDoc = JsonDocument.Parse(disabledResp))
        {
            Assert.False(dDoc.RootElement.GetProperty("websiteTrackingEnabled").GetBoolean());
        }
        Assert.Empty(await _websiteRepo.GetAllWebsitesAsync());

        // 2. Enable via set_enabled, then send heartbeats
        await bridge.ProcessIncomingMessageJsonAsync("""{"type":"set_enabled","enabled":true,"browser":"Microsoft Edge"}""");
        await bridge.ProcessIncomingMessageJsonAsync("""{"type":"heartbeat","domain":"www.youtube.com","browser":"Microsoft Edge","activeSeconds":30,"visitDelta":1}""");
        var reachedResp = await bridge.ProcessIncomingMessageJsonAsync("""{"type":"heartbeat","domain":"youtube.com","browser":"Microsoft Edge","activeSeconds":30,"visitDelta":0}""");

        using var doc = JsonDocument.Parse(reachedResp);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("websiteTrackingEnabled").GetBoolean());

        var blocked = doc.RootElement.GetProperty("blockedDomains").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains("reddit.com", blocked);

        var limitReached = doc.RootElement.GetProperty("limitReachedDomains").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains("youtube.com", limitReached);

        var today = DateOnly.FromDateTime(DateTime.Now);
        var byDomain = await _websiteRepo.GetTodayActiveSecondsByDomainAsync(today);
        Assert.Equal(60, byDomain["youtube.com"]);

        // 3. Verify WellbeingMonitor triggers 100% Website Limit alert
        var notify = new StubNotificationService();
        await using var monitor = new WellbeingMonitorService(tracker, _websiteRepo, _wellbeingRepo, _wellbeingRepo, _settingsRepo, notify);
        await monitor.ReloadRulesAsync();
        await monitor.EvaluateTickAsync();
        Assert.Contains(notify.Messages, m => m.Title.Contains("youtube.com", StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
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
        public Task<DashboardSnapshot> GetDashboardSnapshotAsync(DateOnly date, CancellationToken ct = default)
            => Task.FromResult(new DashboardSnapshot { Date = date });
        public Task<IReadOnlyDictionary<string, long>> GetTodayActiveSecondsByAppAsync(DateOnly date, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubFocusManager : IFocusManager
    {
        public FocusRuntimeState CurrentState { get; set; } = new(false, false, false, 0, 0, 0, "", FocusEnforcementMode.Strict, 0, [], []);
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
        public List<(string Title, string Message, bool IsWarning)> Messages { get; } = [];
        public void ShowNotification(string title, string message, bool isWarning = false)
            => Messages.Add((title, message, isWarning));
    }
}
