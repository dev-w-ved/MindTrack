using LiveChartsCore.Defaults;
using MindTrack.App.Services;
using MindTrack.App.ViewModels;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using Xunit;

namespace MindTrack.Tests;

public sealed class OverviewDashboardTests
{
    [Fact]
    public async Task RefreshAsync_DisplaysRealForegroundApp_AndDistinguishesBrowserAppFromWebsiteTracking()
    {
        var tracker = new FakeTracker
        {
            CurrentState = TrackingState.Active,
            SnapshotToReturn = new DashboardSnapshot
            {
                Date = new DateOnly(2026, 12, 27),
                TrackingState = TrackingState.Active,
                TotalActiveSeconds = 600,
                TotalIdleSeconds = 60,
                DailyGoalSeconds = 21600,
                CurrentForegroundApp = new ForegroundAppInfo(42, "brave.exe", "Brave Browser", null, DateTimeOffset.UtcNow),
                TopApplications =
                [
                    new TopAppUsageItem(1, "brave.exe", "Brave Browser", null, AppCategory.Productive, 600, 100.0, 0, false)
                ],
                HourlyActivity = Enumerable.Range(0, 24)
                    .Select(h => new HourlyActivityPoint(h, h == 10 ? 180 : 0, 0))
                    .ToList()
            }
        };

        var websiteRepo = new FakeWebsiteRepo();
        var settingsSvc = new FakeSettingsSvc(new UserSettings { WebsiteTrackingEnabled = false });
        var bridge = new FakeBridge(new BrowserBridgeStatus(IsConnected: false, IsWebsiteTrackingEnabled: false, LastBrowserName: null, LastDomain: null, LastHeartbeatUtc: null, IsNativeHostRegistered: false, ExtensionDirectory: "MindTrack.BrowserExtension"));

        using var vm = new OverviewViewModel(
            tracker,
            websiteRepo,
            new AppIconService(),
            new ThemeService(),
            browserBridge: bridge,
            settingsService: settingsSvc);

        await vm.RefreshAsync();

        // 1. Current application replaces generic text with real app name & executable detail
        Assert.False(vm.IsSelfForeground);
        Assert.True(vm.IsExternalForeground);
        Assert.False(vm.IsUnidentifiedForeground);
        Assert.Equal("Brave Browser", vm.CurrentAppBanner);
        Assert.Equal("brave.exe", vm.CurrentAppDetail);
        Assert.Equal("B", vm.CurrentAppInitial);

        // 2. Website tracking off still acknowledges browser apps in Top Applications
        Assert.Contains("Browser apps tracked", vm.WebsiteSummaryText);
        Assert.Contains("Website domain tracking is off", vm.WebsiteSummaryText);

        // 3. Sparse hourly chart preserves zero values and uses adaptive 15m ceiling for 3m max
        var values = ((ObservableValue[])vm.HourlySeries[0].Values!).Select(v => v.Value ?? 0).ToArray();
        Assert.Equal(24, values.Length);
        Assert.Equal(3.0, values[10]);
        Assert.Equal(0.0, values[0]);
        Assert.Equal(15.0, vm.YAxes[0].MaxLimit);
    }

    [Fact]
    public async Task RefreshAsync_WhenSelfWindowIsForeground_DisplaysClearSelfStatusAndExcludedSubtitle()
    {
        var tracker = new FakeTracker
        {
            CurrentState = TrackingState.Active,
            SnapshotToReturn = new DashboardSnapshot
            {
                Date = new DateOnly(2026, 12, 27),
                TrackingState = TrackingState.Active,
                TotalActiveSeconds = 900,
                TotalIdleSeconds = 0,
                DailyGoalSeconds = 21600,
                CurrentForegroundApp = null
            }
        };

        using var vm = new OverviewViewModel(
            tracker,
            new FakeWebsiteRepo(),
            new AppIconService(),
            new ThemeService(),
            browserBridge: new FakeBridge(new BrowserBridgeStatus(false, false, null, null, null, true, "MindTrack.BrowserExtension")),
            settingsService: new FakeSettingsSvc(new UserSettings()));

        var isSelfActive = true;
        vm.SelfWindowActiveOverride = () => isSelfActive;

        await vm.RefreshAsync();

        Assert.True(vm.IsSelfForeground);
        Assert.False(vm.IsExternalForeground);
        Assert.False(vm.IsUnidentifiedForeground);
        Assert.Equal("You're viewing TYME — your activity is excluded.", vm.CurrentAppBanner);

        // Even if tracker snapshot briefly carries a prior app during activation race, active self window takes precedence while Active.
        tracker.SnapshotToReturn = new DashboardSnapshot
        {
            Date = new DateOnly(2026, 12, 27),
            TrackingState = TrackingState.Active,
            CurrentForegroundApp = new ForegroundAppInfo(101, "chrome.exe", "Google Chrome", null, DateTimeOffset.UtcNow)
        };
        await vm.RefreshAsync();
        Assert.True(vm.IsSelfForeground);
        Assert.False(vm.IsExternalForeground);
        Assert.Equal("You're viewing TYME — your activity is excluded.", vm.CurrentAppBanner);

        // Switching away to Chrome / Brave switches banner back cleanly and marks app as Counted (IsExternalForeground).
        isSelfActive = false;
        tracker.SnapshotToReturn = new DashboardSnapshot
        {
            Date = new DateOnly(2026, 12, 27),
            TrackingState = TrackingState.Active,
            CurrentForegroundApp = new ForegroundAppInfo(202, "brave.exe", "Brave", null, DateTimeOffset.UtcNow)
        };
        await vm.RefreshAsync();
        Assert.False(vm.IsSelfForeground);
        Assert.True(vm.IsExternalForeground);
        Assert.False(vm.IsUnidentifiedForeground);
        Assert.Equal("Brave", vm.CurrentAppBanner);
        Assert.Equal("brave.exe", vm.CurrentAppDetail);

        // Switching back to TYME hides the large external slot and shows the compact exclusion notice without displaying stale prior app info.
        isSelfActive = true;
        tracker.SnapshotToReturn = new DashboardSnapshot
        {
            Date = new DateOnly(2026, 12, 27),
            TrackingState = TrackingState.Active,
            TotalActiveSeconds = 900,
            CurrentForegroundApp = null
        };
        await vm.RefreshAsync();
        Assert.True(vm.IsSelfForeground);
        Assert.False(vm.IsExternalForeground);
        Assert.Equal("You're viewing TYME — your activity is excluded.", vm.CurrentAppBanner);

        // Unresolved/protected non-self foreground window must show "Unidentified application", never TYME or stale Chrome/Brave.
        isSelfActive = false;
        tracker.SnapshotToReturn = new DashboardSnapshot
        {
            Date = new DateOnly(2026, 12, 27),
            TrackingState = TrackingState.Active,
            TotalActiveSeconds = 900,
            CurrentForegroundApp = null
        };
        await vm.RefreshAsync();
        Assert.False(vm.IsSelfForeground);
        Assert.False(vm.IsExternalForeground);
        Assert.True(vm.IsUnidentifiedForeground);
        Assert.Equal("Unidentified application", vm.CurrentAppBanner);

        // Non-active tracking states must always override stale foreground snapshots (even when self is focused or snapshot carries Brave).
        isSelfActive = true;
        var staleExternal = new ForegroundAppInfo(202, "brave.exe", "Brave", null, DateTimeOffset.UtcNow);
        var stateExpectations = new (TrackingState State, string ExpectedBanner)[]
        {
            (TrackingState.Idle, "User idle"),
            (TrackingState.Paused, "Tracking paused by user"),
            (TrackingState.Locked, "Windows session locked"),
            (TrackingState.Suspended, "System suspended"),
            (TrackingState.Recovering, "Recovering foreground monitor..."),
            (TrackingState.Error, "Tracking paused (persistence issue)"),
            (TrackingState.Unknown, "Idle signal unavailable"),
            (TrackingState.Stopped, "Starting foreground monitor...")
        };

        foreach (var (state, expectedBanner) in stateExpectations)
        {
            tracker.CurrentState = state;
            tracker.SnapshotToReturn = new DashboardSnapshot
            {
                Date = new DateOnly(2026, 12, 27),
                TrackingState = state,
                CurrentForegroundApp = staleExternal
            };
            await vm.RefreshAsync();
            Assert.False(vm.IsSelfForeground);
            Assert.False(vm.IsExternalForeground);
            Assert.False(vm.IsUnidentifiedForeground);
            Assert.Equal(expectedBanner, vm.CurrentAppBanner);
        }
    }

    [Theory]
    [InlineData(false, false, false, 0, "Website domain tracking is off — enable in Websites")]
    [InlineData(false, false, true, 0, "Browser apps tracked above • Website domain tracking is off")]
    [InlineData(true, false, false, 0, "Browser extension disconnected — connect in Websites")]
    [InlineData(true, false, true, 0, "Browser apps tracked • Connect extension for site breakdown")]
    [InlineData(true, true, true, 0, "Extension connected — no tracked domains today yet")]
    [InlineData(true, true, true, 120, "Websites: 2m across 1 site (Top: github.com)")]
    public void FormatWebsiteSummaryText_AccuratelyReflectsExtensionAndAppState(
        bool trackingEnabled,
        bool extensionConnected,
        bool hasBrowserAppUsage,
        long websiteSeconds,
        string expected)
    {
        IReadOnlyList<DailyWebsiteSummary> rows = websiteSeconds > 0
            ? [new DailyWebsiteSummary { LocalDate = "2026-12-27", WebsiteId = 1, Domain = "github.com", Category = AppCategory.Productive, TotalActiveSeconds = websiteSeconds, VisitCount = 3 }]
            : [];
        var settings = new UserSettings { WebsiteTrackingEnabled = trackingEnabled };
        var bridgeStatus = new BrowserBridgeStatus(extensionConnected, trackingEnabled, extensionConnected ? "Google Chrome" : null, null, null, true, "MindTrack.BrowserExtension");

        var actual = OverviewViewModel.FormatWebsiteSummaryText(rows, settings, bridgeStatus, hasBrowserAppUsage);
        Assert.Equal(expected, actual);
    }

    private sealed class FakeTracker : IUsageTracker
    {
        public DashboardSnapshot SnapshotToReturn { get; set; } = new();
        public TrackingState CurrentState { get; set; }
        public bool IsPaused => false;
        public bool IsOnBreak => false;
        public ForegroundAppInfo? CurrentApp => SnapshotToReturn.CurrentForegroundApp;
        public PersistenceHealthStatus PersistenceHealth => new(true, false, false, 0, 0, null);
        public FlushResult LastFlushResult => new(FlushStatus.Empty, 0, 0, null);

        public event EventHandler<TrackingState>? TrackingStateChanged;
        public event EventHandler<ForegroundAppInfo?>? CurrentAppChanged;
        public event EventHandler? UsageDataFlushed;
        public event EventHandler<PersistenceHealthStatus>? PersistenceHealthChanged;

        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<FlushResult> StopWithResultAsync(CancellationToken ct = default) => Task.FromResult(LastFlushResult);
        public Task PauseAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ResumeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task FlushPendingAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<FlushResult> FlushPendingWithResultAsync(CancellationToken ct = default) => Task.FromResult(LastFlushResult);
        public void ReloadSettings(UserSettings settings) { }
        public void InvalidateAppCache() { }
        public Task<DashboardSnapshot> GetDashboardSnapshotAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult(SnapshotToReturn);
        public Task<long> GetTodayTotalActiveSecondsAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult(SnapshotToReturn.TotalActiveSeconds);
        public Task<IReadOnlyDictionary<string, long>> GetTodayActiveSecondsByAppAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void RaiseUnused()
        {
            TrackingStateChanged?.Invoke(this, CurrentState);
            CurrentAppChanged?.Invoke(this, CurrentApp);
            UsageDataFlushed?.Invoke(this, EventArgs.Empty);
            PersistenceHealthChanged?.Invoke(this, PersistenceHealth);
        }
    }

    private sealed class FakeWebsiteRepo : IWebsiteRepository
    {
        public Task<WebsiteRecord> UpsertWebsiteAsync(string domain, AppCategory defaultCategory, DateTimeOffset seenUtc, CancellationToken ct = default) => throw new NotImplementedException();
        public Task UpdateWebsiteCategoryAsync(long websiteId, AppCategory category, bool userAssigned, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateWebsiteExclusionAsync(long websiteId, bool isExcluded, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<WebsiteRecord>> GetAllWebsitesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<WebsiteRecord>>([]);
        public Task RecordWebsiteActivityAsync(long websiteId, string localDate, int localHour, int activeSeconds, int visitDelta, DateTimeOffset observedUtc, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<DailyWebsiteSummary>> GetDailyWebsiteUsageAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DailyWebsiteSummary>>([]);
        public Task<IReadOnlyList<DailyWebsiteSummary>> GetWebsiteUsageRangeAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DailyWebsiteSummary>>([]);
        public Task<IReadOnlyDictionary<string, long>> GetTodayActiveSecondsByDomainAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());
        public Task ClearWebsiteHistoryAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeSettingsSvc : ISettingsService
    {
        private readonly UserSettings _settings;
        public FakeSettingsSvc(UserSettings settings) => _settings = settings;
        public event EventHandler<UserSettings>? SettingsChanged;
        public Task<UserSettings> GetCurrentAsync(CancellationToken ct = default) => Task.FromResult(_settings);
        public Task<UserSettings> ReloadAsync(CancellationToken ct = default) => Task.FromResult(_settings);
        public Task<UserSettings> UpdateAsync(Action<UserSettings> mutator, CancellationToken ct = default)
        {
            mutator(_settings);
            SettingsChanged?.Invoke(this, _settings);
            return Task.FromResult(_settings);
        }
        public Task<UserSettings> ResetToDefaultsAsync(CancellationToken ct = default)
        {
            SettingsChanged?.Invoke(this, _settings);
            return Task.FromResult(_settings);
        }
    }

    private sealed class FakeBridge : IBrowserBridgeService
    {
        public FakeBridge(BrowserBridgeStatus status) => CurrentStatus = status;
        public BrowserBridgeStatus CurrentStatus { get; }
        public event EventHandler<BrowserBridgeStatus>? StatusChanged;
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
        public bool RegisterNativeMessagingHosts(string? extensionId = null) => false;
        public Task<string> ProcessIncomingMessageJsonAsync(string json, CancellationToken ct = default) => Task.FromResult("{}");
        public ValueTask DisposeAsync()
        {
            StatusChanged?.Invoke(this, CurrentStatus);
            return ValueTask.CompletedTask;
        }
    }
}
