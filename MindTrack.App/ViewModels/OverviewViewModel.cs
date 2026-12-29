using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using MindTrack.App.Services;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;
using SkiaSharp;

namespace MindTrack.App.ViewModels;

public sealed class TopAppRowViewModel
{
    public long AppId { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public string ExecutableName { get; init; } = string.Empty;
    public ImageSource? Icon { get; init; }
    public string Initial => string.IsNullOrWhiteSpace(DisplayName) ? "?" : DisplayName[..1].ToUpperInvariant();
    public AppCategory Category { get; init; }
    public string CategoryLabel => Category.ToString();
    public bool IsDistracting => Category is AppCategory.Entertainment or AppCategory.Social or AppCategory.Gaming;
    public string ClassificationLabel => IsDistracting ? "Distracting" : Category is AppCategory.Productive or AppCategory.Education ? "Productive" : "Neutral";
    public string SubtitleText => string.Equals(CategoryLabel, ClassificationLabel, StringComparison.OrdinalIgnoreCase)
        ? CategoryLabel
        : $"{CategoryLabel} • {ClassificationLabel}";
    public string TimeSpentText { get; init; } = "0m";
    public string PercentageText { get; init; } = "0%";
}

public sealed class RecentActivityRowViewModel
{
    public string DisplayName { get; init; } = string.Empty;
    public ImageSource? Icon { get; init; }
    public string Initial => string.IsNullOrWhiteSpace(DisplayName) ? "?" : DisplayName[..1].ToUpperInvariant();
    public string TimeRangeText { get; init; } = string.Empty;
    public string DurationText { get; init; } = "0m";
}

public sealed class OverviewViewModel : ObservableObject, IDisposable
{
    private readonly IUsageTracker _tracker;
    private readonly IWebsiteRepository _websiteRepository;
    private readonly AppIconService _iconService;
    private readonly ThemeService _themeService;
    private readonly IUsageRepository? _usageRepository;
    private readonly IBreaksRepository? _breaksRepository;
    private readonly IBrowserBridgeService? _browserBridge;
    private readonly ISettingsService? _settingsService;
    private readonly ObservableValue[] _hourlyValues;
    private readonly ObservableValue[] _weeklyValues;
    private readonly string[] _weeklyTooltipDates;
    private string[] _weeklyAxisLabels = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Today"];
    private readonly EventHandler<AppThemeMode> _themeChangedHandler;
    private readonly EventHandler<ForegroundAppInfo?> _currentAppChangedHandler;
    private readonly EventHandler<TrackingState> _trackingStateChangedHandler;
    private readonly EventHandler<BrowserBridgeStatus>? _bridgeStatusChangedHandler;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private int _refreshGeneration;
    private double _hourlyYAxisLimit = 60;
    private Func<bool>? _selfWindowActiveOverride;
    private bool _disposed;

    internal Func<bool>? SelfWindowActiveOverride
    {
        get => _selfWindowActiveOverride;
        set => _selfWindowActiveOverride = value;
    }

    private string _dateSubtitle = DateTime.Now.ToString("dddd, MMM d");
    private string _activeScreenTimeText = "0m";
    private string _elapsedScreenTimeText = "0m elapsed";
    private string _idleTimeText = "0m idle";
    private string _idleDurationText = "0m";
    private string _breaksTodayText = "0 taken";
    private string _yesterdayTotalText = "No data yesterday";
    private string _yesterdayDeltaText = "First day tracking";
    private string _dailyGoalText = "Goal: 6h";
    private string _goalPercentText = "0%";
    private double _goalProgressPercent;
    private static readonly SolidColorBrush FallbackLimeBrush = new(Color.FromRgb(0xC4, 0xF0, 0x6A));
    private Brush _goalProgressBrush = FallbackLimeBrush;

    private GridLength _productiveSegment = new(1, GridUnitType.Star);
    private GridLength _entertainmentSegment = new(0, GridUnitType.Star);
    private GridLength _socialSegment = new(0, GridUnitType.Star);
    private GridLength _neutralSegment = new(0, GridUnitType.Star);
    private string _productiveSummaryText = "0m";

    private string _focusSessionsText = "0";
    private string _focusedTimeText = "0m";
    private string _focusStreakText = "0 days";
    private string _focusGoalText = "Goal: 1h 30m";
    private double _focusProgressPercent;

    private bool _hasActivityData;
    private bool _hasTopApps;
    private bool _hasInsights;
    private bool _isLoading = true;
    private bool _hasLoadedOnce;
    private bool _hasError;
    private string _errorMessage = string.Empty;
    private string _websiteSummaryText = "Checking browser domain tracking...";
    private string _currentAppBanner = "Starting foreground monitor...";
    private string _currentAppDetail = "Detecting active window";
    private bool _isSelfForeground;
    private bool _isExternalForeground;
    private bool _isUnidentifiedForeground;
    private ImageSource? _currentAppIcon;
    private string _currentAppInitial = "…";
    private TrackingState _trackingState = TrackingState.Stopped;
    private bool _isPaused;

    private ISeries[] _hourlySeries = [];
    private Axis[] _xAxes = [];
    private Axis[] _yAxes = [];
    private ISeries[] _weeklySeries = [];
    private Axis[] _weeklyXAxes = [];
    private Axis[] _weeklyYAxes = [];
    private bool _hasWeeklyActivity;
    private bool _hasRecentActivity;
    private bool _isHourlyTrendSelected = true;
    private string _weeklyTotalText = "0m this week";
    private string _trackingStateBadgeText = "Stopped";
    private SolidColorPaint _tooltipBackgroundPaint = new(new SKColor(0x20, 0x20, 0x20));
    private SolidColorPaint _tooltipTextPaint = new(new SKColor(0xF5, 0xF5, 0xF5));

    public OverviewViewModel(
        IUsageTracker tracker,
        IWebsiteRepository websiteRepository,
        AppIconService iconService,
        ThemeService themeService,
        IUsageRepository? usageRepository = null,
        IBreaksRepository? breaksRepository = null,
        IBrowserBridgeService? browserBridge = null,
        ISettingsService? settingsService = null)
    {
        _tracker = tracker;
        _websiteRepository = websiteRepository;
        _iconService = iconService;
        _themeService = themeService;
        _usageRepository = usageRepository;
        _breaksRepository = breaksRepository;
        _browserBridge = browserBridge;
        _settingsService = settingsService;

        _hourlyValues = Enumerable.Range(0, 24).Select(_ => new ObservableValue(0)).ToArray();
        _hourlySeries =
        [
            new ColumnSeries<ObservableValue>
            {
                Values = _hourlyValues,
                Name = "Active",
                Fill = new SolidColorPaint(new SKColor(0xC4, 0xF0, 0x6A)),
                Rx = 3,
                Ry = 3,
                MaxBarWidth = 20,
                Padding = 3,
                AnimationsSpeed = TimeSpan.Zero,
                XToolTipLabelFormatter = point =>
                {
                    var h = (int)Math.Round(point.Coordinate.SecondaryValue);
                    return h >= 0 && h < 24 ? $"{h:00}:00–{h:00}:59" : string.Empty;
                },
                YToolTipLabelFormatter = point =>
                    DurationFormatter.FormatCompact((long)Math.Round(point.Coordinate.PrimaryValue * 60))
            }
        ];

        _weeklyValues = Enumerable.Range(0, 7).Select(_ => new ObservableValue(0)).ToArray();
        _weeklyTooltipDates = new string[7];
        _weeklySeries =
        [
            new ColumnSeries<ObservableValue>
            {
                Values = _weeklyValues,
                Name = "Active",
                Fill = new SolidColorPaint(new SKColor(0xC4, 0xF0, 0x6A)),
                Rx = 3,
                Ry = 3,
                MaxBarWidth = 28,
                Padding = 4,
                AnimationsSpeed = TimeSpan.Zero,
                XToolTipLabelFormatter = point =>
                {
                    var idx = (int)Math.Round(point.Coordinate.SecondaryValue);
                    return idx >= 0 && idx < _weeklyTooltipDates.Length && !string.IsNullOrWhiteSpace(_weeklyTooltipDates[idx])
                        ? _weeklyTooltipDates[idx]
                        : string.Empty;
                },
                YToolTipLabelFormatter = point =>
                    DurationFormatter.FormatCompact((long)Math.Round(point.Coordinate.PrimaryValue * 60))
            }
        ];

        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        StartFocusCommand = new RelayCommand(() => NavigateRequested?.Invoke(NavPage.Focus));
        ViewApplicationsCommand = new RelayCommand(() => NavigateRequested?.Invoke(NavPage.Applications));
        ViewWebsitesCommand = new RelayCommand(() => NavigateRequested?.Invoke(NavPage.Websites));
        ViewAnalyticsCommand = new RelayCommand(() => NavigateRequested?.Invoke(NavPage.ScreenTime));
        OpenGoalModalCommand = new RelayCommand(() => OpenGoalModalRequested?.Invoke());
        TakeBreakCommand = new RelayCommand(() => OpenBreakModalRequested?.Invoke());
        TogglePauseCommand = new AsyncRelayCommand(TogglePauseAsync);
        SelectTrendModeCommand = new RelayCommand(param =>
        {
            if (param is string mode)
                IsHourlyTrendSelected = !string.Equals(mode, "Weekly", StringComparison.OrdinalIgnoreCase);
        });

        _themeChangedHandler = (_, _) => RebuildChartAxes();
        _themeService.ThemeChanged += _themeChangedHandler;

        _currentAppChangedHandler = (_, app) =>
            Application.Current?.Dispatcher.BeginInvoke(
                () =>
                {
                    if (!_disposed)
                        UpdateCurrentApplicationDisplay(_tracker.CurrentState, app);
                });
        _tracker.CurrentAppChanged += _currentAppChangedHandler;

        _trackingStateChangedHandler = (_, state) =>
            Application.Current?.Dispatcher.BeginInvoke(
                () =>
                {
                    if (_disposed)
                        return;
                    TrackingState = state;
                    IsPaused = _tracker.IsPaused;
                    TrackingStateBadgeText = FormatTrackingStateBadge(state, _tracker.IsOnBreak);
                    UpdateCurrentApplicationDisplay(state, _tracker.CurrentApp);
                });
        _tracker.TrackingStateChanged += _trackingStateChangedHandler;

        if (_browserBridge is not null)
        {
            _bridgeStatusChangedHandler = (_, status) =>
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    if (!_disposed && !_isLoading)
                        _ = RefreshWebsiteSummaryOnlyAsync(status);
                });
            _browserBridge.StatusChanged += _bridgeStatusChangedHandler;
        }

        RebuildChartAxes();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _themeService.ThemeChanged -= _themeChangedHandler;
        _tracker.CurrentAppChanged -= _currentAppChangedHandler;
        _tracker.TrackingStateChanged -= _trackingStateChangedHandler;
        if (_browserBridge is not null && _bridgeStatusChangedHandler is not null)
            _browserBridge.StatusChanged -= _bridgeStatusChangedHandler;
    }

    public event Action<NavPage>? NavigateRequested;
    public event Action? OpenGoalModalRequested;
    public event Action? OpenBreakModalRequested;

    public ObservableCollection<TopAppRowViewModel> TopApplications { get; } = [];
    public ObservableCollection<RecentActivityRowViewModel> RecentActivity { get; } = [];
    public ObservableCollection<SmartInsightItem> SmartInsights { get; } = [];

    public RelayCommand StartFocusCommand { get; }
    public RelayCommand ViewApplicationsCommand { get; }
    public RelayCommand ViewWebsitesCommand { get; }
    public RelayCommand ViewAnalyticsCommand { get; }
    public RelayCommand OpenGoalModalCommand { get; }
    public RelayCommand TakeBreakCommand { get; }
    public RelayCommand SelectTrendModeCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand TogglePauseCommand { get; }

    public bool IsHourlyTrendSelected
    {
        get => _isHourlyTrendSelected;
        private set
        {
            if (SetProperty(ref _isHourlyTrendSelected, value))
                OnPropertyChanged(nameof(IsWeeklyTrendSelected));
        }
    }

    public bool IsWeeklyTrendSelected => !IsHourlyTrendSelected;
    public bool HasRecentActivity { get => _hasRecentActivity; private set => SetProperty(ref _hasRecentActivity, value); }
    public string TrackingStateBadgeText { get => _trackingStateBadgeText; private set => SetProperty(ref _trackingStateBadgeText, value); }

    public string DateSubtitle { get => _dateSubtitle; private set => SetProperty(ref _dateSubtitle, value); }
    public string ActiveScreenTimeText { get => _activeScreenTimeText; private set => SetProperty(ref _activeScreenTimeText, value); }
    public string ElapsedScreenTimeText { get => _elapsedScreenTimeText; private set => SetProperty(ref _elapsedScreenTimeText, value); }
    public string IdleTimeText { get => _idleTimeText; private set => SetProperty(ref _idleTimeText, value); }
    public string YesterdayTotalText { get => _yesterdayTotalText; private set => SetProperty(ref _yesterdayTotalText, value); }
    public string YesterdayDeltaText { get => _yesterdayDeltaText; private set => SetProperty(ref _yesterdayDeltaText, value); }
    public string DailyGoalText { get => _dailyGoalText; private set => SetProperty(ref _dailyGoalText, value); }
    public string GoalPercentText { get => _goalPercentText; private set => SetProperty(ref _goalPercentText, value); }
    public double GoalProgressPercent { get => _goalProgressPercent; private set => SetProperty(ref _goalProgressPercent, value); }
    public Brush GoalProgressBrush { get => _goalProgressBrush; private set => SetProperty(ref _goalProgressBrush, value); }

    public GridLength ProductiveSegment { get => _productiveSegment; private set => SetProperty(ref _productiveSegment, value); }
    public GridLength EntertainmentSegment { get => _entertainmentSegment; private set => SetProperty(ref _entertainmentSegment, value); }
    public GridLength SocialSegment { get => _socialSegment; private set => SetProperty(ref _socialSegment, value); }
    public GridLength NeutralSegment { get => _neutralSegment; private set => SetProperty(ref _neutralSegment, value); }
    public string ProductiveSummaryText { get => _productiveSummaryText; private set => SetProperty(ref _productiveSummaryText, value); }

    public string FocusSessionsText { get => _focusSessionsText; private set => SetProperty(ref _focusSessionsText, value); }
    public string FocusedTimeText { get => _focusedTimeText; private set => SetProperty(ref _focusedTimeText, value); }
    public string FocusStreakText { get => _focusStreakText; private set => SetProperty(ref _focusStreakText, value); }
    public string FocusGoalText { get => _focusGoalText; private set => SetProperty(ref _focusGoalText, value); }
    public double FocusProgressPercent { get => _focusProgressPercent; private set => SetProperty(ref _focusProgressPercent, value); }

    public bool HasActivityData { get => _hasActivityData; private set => SetProperty(ref _hasActivityData, value); }
    public bool HasTopApps { get => _hasTopApps; private set => SetProperty(ref _hasTopApps, value); }
    public bool HasInsights { get => _hasInsights; private set => SetProperty(ref _hasInsights, value); }
    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
                OnPropertyChanged(nameof(IsEmptyState));
        }
    }
    public bool HasError
    {
        get => _hasError;
        private set
        {
            if (SetProperty(ref _hasError, value))
                OnPropertyChanged(nameof(IsEmptyState));
        }
    }
    public string ErrorMessage { get => _errorMessage; private set => SetProperty(ref _errorMessage, value); }
    public bool IsEmptyState => !IsLoading && !HasError && !HasActivityData && !HasTopApps;
    public string WebsiteSummaryText { get => _websiteSummaryText; private set => SetProperty(ref _websiteSummaryText, value); }
    public string CurrentAppBanner { get => _currentAppBanner; private set => SetProperty(ref _currentAppBanner, value); }
    public string CurrentAppDetail { get => _currentAppDetail; private set => SetProperty(ref _currentAppDetail, value); }

    public bool IsSelfForeground { get => _isSelfForeground; private set => SetProperty(ref _isSelfForeground, value); }
    public bool IsExternalForeground { get => _isExternalForeground; private set => SetProperty(ref _isExternalForeground, value); }
    public bool IsUnidentifiedForeground { get => _isUnidentifiedForeground; private set => SetProperty(ref _isUnidentifiedForeground, value); }
    public ImageSource? CurrentAppIcon { get => _currentAppIcon; private set => SetProperty(ref _currentAppIcon, value); }
    public string CurrentAppInitial { get => _currentAppInitial; private set => SetProperty(ref _currentAppInitial, value); }
    public TrackingState TrackingState { get => _trackingState; private set => SetProperty(ref _trackingState, value); }

    public bool IsPaused
    {
        get => _isPaused;
        private set
        {
            if (SetProperty(ref _isPaused, value))
                OnPropertyChanged(nameof(PauseButtonLabel));
        }
    }

    public string PauseButtonLabel => IsPaused ? "Resume Tracking" : "Pause Tracking";

    public ISeries[] HourlySeries { get => _hourlySeries; private set => SetProperty(ref _hourlySeries, value); }
    public Axis[] XAxes { get => _xAxes; private set => SetProperty(ref _xAxes, value); }
    public Axis[] YAxes { get => _yAxes; private set => SetProperty(ref _yAxes, value); }
    public ISeries[] WeeklySeries { get => _weeklySeries; private set => SetProperty(ref _weeklySeries, value); }
    public Axis[] WeeklyXAxes { get => _weeklyXAxes; private set => SetProperty(ref _weeklyXAxes, value); }
    public Axis[] WeeklyYAxes { get => _weeklyYAxes; private set => SetProperty(ref _weeklyYAxes, value); }
    public bool HasWeeklyActivity { get => _hasWeeklyActivity; private set => SetProperty(ref _hasWeeklyActivity, value); }
    public string WeeklyTotalText { get => _weeklyTotalText; private set => SetProperty(ref _weeklyTotalText, value); }
    public string IdleDurationText { get => _idleDurationText; private set => SetProperty(ref _idleDurationText, value); }
    public string BreaksTodayText { get => _breaksTodayText; private set => SetProperty(ref _breaksTodayText, value); }
    public SolidColorPaint TooltipBackgroundPaint { get => _tooltipBackgroundPaint; private set => SetProperty(ref _tooltipBackgroundPaint, value); }
    public SolidColorPaint TooltipTextPaint { get => _tooltipTextPaint; private set => SetProperty(ref _tooltipTextPaint, value); }

    public async Task RefreshAsync()
    {
        var generation = Interlocked.Increment(ref _refreshGeneration);
        await _refreshLock.WaitAsync();
        try
        {
            if (generation != Volatile.Read(ref _refreshGeneration))
                return;

            if (!_hasLoadedOnce)
                IsLoading = true;

            try
            {
                HasError = false;
                ErrorMessage = string.Empty;

                var today = DateOnly.FromDateTime(DateTime.Now);
                var snapshot = await _tracker.GetDashboardSnapshotAsync(today);
                if (generation != Volatile.Read(ref _refreshGeneration))
                    return;

        DateSubtitle = DateTime.Now.ToString("dddd, MMM d");
        TrackingState = snapshot.TrackingState;
        IsPaused = _tracker.IsPaused;

        UpdateCurrentApplicationDisplay(snapshot.TrackingState, snapshot.CurrentForegroundApp ?? _tracker.CurrentApp);

        TrackingStateBadgeText = FormatTrackingStateBadge(snapshot.TrackingState, _tracker.IsOnBreak);

        ActiveScreenTimeText = DurationFormatter.FormatCompact(snapshot.TotalActiveSeconds);
        ElapsedScreenTimeText = $"{DurationFormatter.FormatCompact(snapshot.TotalElapsedSeconds)} elapsed";
        IdleTimeText = $"{DurationFormatter.FormatCompact(snapshot.TotalIdleSeconds)} idle";
        IdleDurationText = DurationFormatter.FormatCompact(snapshot.TotalIdleSeconds);

        if (snapshot.HasYesterdayData)
        {
            YesterdayTotalText = $"Yesterday: {DurationFormatter.FormatCompact(snapshot.YesterdayActiveSeconds)}";
            YesterdayDeltaText = DurationFormatter.FormatDelta(snapshot.DeltaFromYesterdaySeconds);
        }
        else
        {
            YesterdayTotalText = "Yesterday: No history";
            YesterdayDeltaText = "First day tracking";
        }

        DailyGoalText = $"Goal: {DurationFormatter.FormatCompact(snapshot.DailyGoalSeconds)}";
        var rawPct = snapshot.GoalProgressRatio * 100.0;
        GoalProgressPercent = Math.Clamp(rawPct, 0.0, 100.0);
        GoalPercentText = $"{Math.Round(rawPct):0}%";

        var brushKey = rawPct >= 100.0
            ? "DangerBrush"
            : rawPct >= 85.0 ? "WarningBrush" : "SecondaryAccentBrush";
        GoalProgressBrush = Application.Current?.TryFindResource(brushKey) as Brush ?? FallbackLimeBrush;

        // Category breakdown bar (4 visual summary groups covering all 7 categories)
        var prod = snapshot.ProductiveSeconds + snapshot.EducationSeconds;
        var ent = snapshot.EntertainmentSeconds + snapshot.GamingSeconds;
        var soc = snapshot.SocialSeconds + snapshot.CommunicationSeconds;
        var neu = snapshot.NeutralSeconds;
        var sum = prod + ent + soc + neu;

        if (sum > 0)
        {
            ProductiveSegment = new GridLength(Math.Max(0.001, (double)prod / sum), GridUnitType.Star);
            EntertainmentSegment = new GridLength(Math.Max(0.001, (double)ent / sum), GridUnitType.Star);
            SocialSegment = new GridLength(Math.Max(0.001, (double)soc / sum), GridUnitType.Star);
            NeutralSegment = new GridLength(Math.Max(0.001, (double)neu / sum), GridUnitType.Star);
        }
        else
        {
            ProductiveSegment = new GridLength(1, GridUnitType.Star);
            EntertainmentSegment = new GridLength(0, GridUnitType.Star);
            SocialSegment = new GridLength(0, GridUnitType.Star);
            NeutralSegment = new GridLength(0, GridUnitType.Star);
        }

        ProductiveSummaryText = DurationFormatter.FormatCompact(prod);

        // Focus Summary (real DB query)
        FocusSessionsText = snapshot.FocusSummary.CompletedSessions.ToString();
        FocusedTimeText = DurationFormatter.FormatCompact(snapshot.FocusSummary.TotalFocusedSeconds);
        FocusStreakText = snapshot.FocusSummary.CurrentStreakDays == 1
            ? "1 day"
            : $"{snapshot.FocusSummary.CurrentStreakDays} days";
        FocusGoalText = $"Goal: {DurationFormatter.FormatCompact(snapshot.FocusSummary.DailyFocusGoalSeconds)}";
        FocusProgressPercent = snapshot.FocusSummary.DailyFocusGoalSeconds > 0
            ? Math.Clamp((double)snapshot.FocusSummary.TotalFocusedSeconds / snapshot.FocusSummary.DailyFocusGoalSeconds * 100.0, 0, 100)
            : 0;

        // Top 5 Apps
        TopApplications.Clear();
        foreach (var app in snapshot.TopApplications)
        {
            TopApplications.Add(new TopAppRowViewModel
            {
                AppId = app.AppId,
                DisplayName = app.DisplayName,
                ExecutableName = app.ExecutableName,
                Icon = _iconService.GetIcon(app.ExecutablePath),
                Category = app.Category,
                TimeSpentText = DurationFormatter.FormatCompact(app.ActiveSeconds),
                PercentageText = $"{app.PercentageOfTotal:0}%"
            });
        }
        HasTopApps = TopApplications.Count > 0;

        try
        {
            var websiteRows = await _websiteRepository.GetDailyWebsiteUsageAsync(today);
            var settings = _settingsService is not null
                ? await _settingsService.GetCurrentAsync()
                : null;
            var hasBrowserAppUsage = TopApplications.Any(a => IsBrowserExecutable(a.ExecutableName));
            var bridgeStatus = _browserBridge?.CurrentStatus;
            WebsiteSummaryText = FormatWebsiteSummaryText(websiteRows, settings, bridgeStatus, hasBrowserAppUsage);
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Overview", "WebSummary", "Failed loading website summary for overview.", ex);
            WebsiteSummaryText = "Website summary unavailable";
        }

        // Smart Insights (capped at 2)
        SmartInsights.Clear();
        foreach (var insight in snapshot.SmartInsights.Take(2))
        {
            SmartInsights.Add(insight);
        }
        HasInsights = SmartInsights.Count > 0;

        // Update hourly LiveCharts2 ObservableValues in-place (zero series reallocation)
        HasActivityData = snapshot.TotalActiveSeconds > 0;
        OnPropertyChanged(nameof(IsEmptyState));
        double maxHourlyMin = 0;
        for (var h = 0; h < 24 && h < snapshot.HourlyActivity.Count; h++)
        {
            var mins = snapshot.HourlyActivity[h].ActiveMinutes;
            if (mins > maxHourlyMin)
                maxHourlyMin = mins;
            if (!Equals(_hourlyValues[h].Value, mins))
            {
                _hourlyValues[h].Value = mins;
            }
        }
        var targetYLimit = ComputeHourlyYAxisLimit(maxHourlyMin);
        if (Math.Abs(targetYLimit - _hourlyYAxisLimit) > 0.1)
        {
            _hourlyYAxisLimit = targetYLimit;
            RebuildHourlyAxesOnly();
        }

        // Update Weekly 7-Day Screen-Time Chart & Break Stats
        await RefreshWeeklyAndBreaksAsync(today, snapshot);

            _hasLoadedOnce = true;
            }
            catch (Exception ex)
            {
                MindTrackLogger.Warning("Overview", "Refresh", "Failed refreshing overview dashboard.", ex);
                HasError = true;
                ErrorMessage = "Unable to load today's screen-time summary. Please try again.";
            }
            finally
            {
                IsLoading = false;
            }
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task RefreshWeeklyAndBreaksAsync(DateOnly today, DashboardSnapshot snapshot)
    {
        try
        {
            var weekStart = today.AddDays(-6);
            var byDate = new Dictionary<DateOnly, long>();
            if (_usageRepository is not null)
            {
                var rows = await _usageRepository.GetUsageRangeAsync(weekStart, today);
                foreach (var row in rows)
                {
                    if (DateOnly.TryParseExact(row.LocalDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                    {
                        byDate[d] = byDate.GetValueOrDefault(d) + row.TotalActiveSeconds;
                    }
                }
            }
            byDate[today] = Math.Max(byDate.GetValueOrDefault(today), snapshot.TotalActiveSeconds);

            long weekTotalSeconds = 0;
            var axisChanged = false;
            for (var i = 0; i < 7; i++)
            {
                var day = weekStart.AddDays(i);
                var secs = byDate.GetValueOrDefault(day);
                weekTotalSeconds += secs;
                var mins = Math.Round(secs / 60.0, 1);
                if (!Equals(_weeklyValues[i].Value, mins))
                    _weeklyValues[i].Value = mins;

                _weeklyTooltipDates[i] = day.ToString("ddd, MMM d");
                var lbl = day == today ? "Today" : day.ToString("ddd");
                if (_weeklyAxisLabels[i] != lbl)
                {
                    _weeklyAxisLabels[i] = lbl;
                    axisChanged = true;
                }
            }

            HasWeeklyActivity = weekTotalSeconds > 0;
            WeeklyTotalText = $"{DurationFormatter.FormatCompact(weekTotalSeconds)} this week";

            if (axisChanged || _weeklyXAxes.Length == 0)
                RebuildWeeklyAxesOnly();
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Overview", "WeeklyChart", "Failed loading weekly overview trend.", ex);
        }

        try
        {
            if (_usageRepository is not null)
            {
                var sessionsToday = await _usageRepository.GetSessionsForDateAsync(today);
                RecentActivity.Clear();
                foreach (var s in sessionsToday.Where(x => x.ActiveSeconds > 0).OrderByDescending(x => x.EndUtc).Take(5))
                {
                    var localStart = s.StartUtc.ToLocalTime().ToString("HH:mm");
                    var localEnd = s.EndUtc.ToLocalTime().ToString("HH:mm");
                    RecentActivity.Add(new RecentActivityRowViewModel
                    {
                        DisplayName = s.DisplayName,
                        Icon = _iconService.GetIcon(s.ExecutablePath),
                        TimeRangeText = $"{localStart} – {localEnd}",
                        DurationText = DurationFormatter.FormatCompact(s.ActiveSeconds)
                    });
                }
                HasRecentActivity = RecentActivity.Count > 0;
            }
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Overview", "RecentActivity", "Failed loading recent activity sessions.", ex);
        }

        try
        {
            var todayKey = today.ToString("yyyy-MM-dd");
            var completedToday = 0;
            var totalPromptsToday = 0;
            if (_breaksRepository is not null)
            {
                var history = await _breaksRepository.GetRecentBreakHistoryAsync(40);
                foreach (var item in history)
                {
                    if (string.Equals(item.LocalDate, todayKey, StringComparison.Ordinal))
                    {
                        totalPromptsToday++;
                        if (item.ActionTaken == BreakActionTaken.Completed)
                            completedToday++;
                    }
                }
            }

            BreaksTodayText = totalPromptsToday > 0
                ? $"{completedToday} / {totalPromptsToday}"
                : $"{completedToday} taken";
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Overview", "BreakSummary", "Failed loading break statistics for overview.", ex);
        }
    }

    private void RebuildChartAxes()
    {
        var isDark = _themeService.CurrentTheme == AppThemeMode.Dark;
        TooltipBackgroundPaint = new SolidColorPaint(isDark ? new SKColor(0x20, 0x20, 0x20) : new SKColor(0xFF, 0xFF, 0xFF));
        TooltipTextPaint = new SolidColorPaint(isDark ? new SKColor(0xF5, 0xF5, 0xF5) : new SKColor(0x17, 0x17, 0x17));

        var barPaint = new SolidColorPaint(isDark ? new SKColor(0xC4, 0xF0, 0x6A) : new SKColor(0x4D, 0x7C, 0x0F));
        if (_hourlySeries.Length > 0 && _hourlySeries[0] is ColumnSeries<ObservableValue> hourlyCol)
            hourlyCol.Fill = barPaint;
        if (_weeklySeries.Length > 0 && _weeklySeries[0] is ColumnSeries<ObservableValue> weeklyCol)
            weeklyCol.Fill = barPaint;

        RebuildWeeklyAxesOnly();
        RebuildHourlyAxesOnly();
    }

    private void RebuildHourlyAxesOnly()
    {
        var isDark = _themeService.CurrentTheme == AppThemeMode.Dark;
        var labelPaint = new SolidColorPaint(isDark ? new SKColor(0xA3, 0xA3, 0xA3) : new SKColor(0x66, 0x66, 0x66));
        var gridPaint = new SolidColorPaint(isDark ? new SKColor(0x24, 0x24, 0x24) : new SKColor(0xEA, 0xEA, 0xEA))
        {
            StrokeThickness = 1
        };

        var labels = Enumerable.Range(0, 24)
            .Select(h => h % 4 == 0 ? $"{h:00}:00" : string.Empty)
            .ToArray();

        XAxes =
        [
            new Axis
            {
                Labels = labels,
                LabelsPaint = labelPaint,
                TextSize = 11,
                MinLimit = -0.5,
                MaxLimit = 23.5,
                ForceStepToMin = true,
                MinStep = 1,
                SeparatorsPaint = null
            }
        ];

        var yStep = _hourlyYAxisLimit <= 15 ? 5 : _hourlyYAxisLimit <= 30 ? 10 : 15;
        YAxes =
        [
            new Axis
            {
                MinLimit = 0,
                MaxLimit = _hourlyYAxisLimit,
                MinStep = yStep,
                ForceStepToMin = true,
                LabelsPaint = labelPaint,
                TextSize = 11,
                Labeler = val => $"{val:0}m",
                SeparatorsPaint = gridPaint
            }
        ];
    }

    internal void RefreshCurrentApplicationDisplay() =>
        UpdateCurrentApplicationDisplay(_tracker.CurrentState, _tracker.CurrentApp);

    private bool IsSelfForegroundWindowActive()
    {
        if (_selfWindowActiveOverride is not null)
            return _selfWindowActiveOverride();

        var app = Application.Current;
        if (app is null)
            return false;

        if (app.MainWindow?.IsActive == true)
            return true;

        foreach (Window window in app.Windows)
        {
            if (window.IsActive)
                return true;
        }

        return false;
    }

    private static string FormatTrackingStateBadge(TrackingState state, bool isOnBreak) => state switch
    {
        TrackingState.Active => "Tracking Active",
        TrackingState.Idle => "User Idle",
        TrackingState.Paused => isOnBreak ? "On Break" : "Paused",
        TrackingState.Locked => "Locked",
        TrackingState.Suspended => "Suspended",
        TrackingState.Recovering => "Recovering",
        TrackingState.Error => "Error",
        TrackingState.Unknown => "Unavailable",
        _ => "Stopped"
    };

    private static bool IsSelfExecutableName(string? executableName)
    {
        if (string.IsNullOrWhiteSpace(executableName))
            return false;
        var normalized = executableName.Trim().ToLowerInvariant();
        return normalized is "mindtrack.exe" or "mindtrack.app.exe" or "tyme.exe";
    }

    private void UpdateCurrentApplicationDisplay(TrackingState state, ForegroundAppInfo? foregroundApp)
    {
        switch (state)
        {
            case TrackingState.Paused:
                IsSelfForeground = false;
                IsExternalForeground = false;
                IsUnidentifiedForeground = false;
                CurrentAppBanner = _tracker.IsOnBreak ? "Break reminder active" : "Tracking paused by user";
                CurrentAppDetail = "Active timer paused";
                CurrentAppIcon = null;
                CurrentAppInitial = "⏸";
                return;
            case TrackingState.Locked:
                IsSelfForeground = false;
                IsExternalForeground = false;
                IsUnidentifiedForeground = false;
                CurrentAppBanner = "Windows session locked";
                CurrentAppDetail = "Active timer paused";
                CurrentAppIcon = null;
                CurrentAppInitial = "🔒";
                return;
            case TrackingState.Suspended:
                IsSelfForeground = false;
                IsExternalForeground = false;
                IsUnidentifiedForeground = false;
                CurrentAppBanner = "System suspended";
                CurrentAppDetail = "Active timer paused";
                CurrentAppIcon = null;
                CurrentAppInitial = "•";
                return;
            case TrackingState.Idle:
                IsSelfForeground = false;
                IsExternalForeground = false;
                IsUnidentifiedForeground = false;
                CurrentAppBanner = "User idle";
                CurrentAppDetail = "Active clock paused due to inactivity";
                CurrentAppIcon = null;
                CurrentAppInitial = "•";
                return;
            case TrackingState.Recovering:
                IsSelfForeground = false;
                IsExternalForeground = false;
                IsUnidentifiedForeground = false;
                CurrentAppBanner = "Recovering foreground monitor...";
                CurrentAppDetail = "Re-attaching window listener";
                CurrentAppIcon = null;
                CurrentAppInitial = "…";
                return;
            case TrackingState.Error:
                IsSelfForeground = false;
                IsExternalForeground = false;
                IsUnidentifiedForeground = false;
                CurrentAppBanner = "Tracking paused (persistence issue)";
                CurrentAppDetail = "Check Settings -> Open Diagnostic Logs";
                CurrentAppIcon = null;
                CurrentAppInitial = "!";
                return;
            case TrackingState.Unknown:
                IsSelfForeground = false;
                IsExternalForeground = false;
                IsUnidentifiedForeground = false;
                CurrentAppBanner = "Idle signal unavailable";
                CurrentAppDetail = "Active clock paused safely";
                CurrentAppIcon = null;
                CurrentAppInitial = "?";
                return;
            case TrackingState.Stopped:
                IsSelfForeground = false;
                IsExternalForeground = false;
                IsUnidentifiedForeground = false;
                CurrentAppBanner = "Starting foreground monitor...";
                CurrentAppDetail = "Waiting for tracking activation";
                CurrentAppIcon = null;
                CurrentAppInitial = "…";
                return;
        }

        if (IsSelfForegroundWindowActive() || (foregroundApp is not null && IsSelfExecutableName(foregroundApp.ExecutableName)))
        {
            IsSelfForeground = true;
            IsExternalForeground = false;
            IsUnidentifiedForeground = false;
            CurrentAppBanner = $"You're viewing {BrandInfo.ProductName} — your activity is excluded.";
            CurrentAppDetail = "Excluded from screen-time totals";
            CurrentAppIcon = null;
            CurrentAppInitial = BrandInfo.ProductName[..1];
            return;
        }

        if (foregroundApp is not null)
        {
            var title = !string.IsNullOrWhiteSpace(foregroundApp.DisplayName)
                ? foregroundApp.DisplayName
                : foregroundApp.ExecutableName;

            IsSelfForeground = false;
            IsExternalForeground = true;
            IsUnidentifiedForeground = false;
            CurrentAppBanner = title;
            CurrentAppDetail = !string.IsNullOrWhiteSpace(foregroundApp.ExecutableName)
                ? foregroundApp.ExecutableName
                : "Active foreground window";
            CurrentAppIcon = _iconService.GetIcon(foregroundApp.ExecutablePath);
            CurrentAppInitial = string.IsNullOrWhiteSpace(title) ? "?" : title[..1].ToUpperInvariant();
            return;
        }

        if (!_hasLoadedOnce)
        {
            IsSelfForeground = false;
            IsExternalForeground = false;
            IsUnidentifiedForeground = false;
            CurrentAppBanner = "Starting foreground monitor...";
            CurrentAppDetail = "Detecting active window";
            CurrentAppIcon = null;
            CurrentAppInitial = "…";
            return;
        }

        IsSelfForeground = false;
        IsExternalForeground = false;
        IsUnidentifiedForeground = true;
        CurrentAppBanner = "Unidentified application";
        CurrentAppDetail = "Protected or system surface";
        CurrentAppIcon = null;
        CurrentAppInitial = "•";
    }

    private async Task RefreshWebsiteSummaryOnlyAsync(BrowserBridgeStatus bridgeStatus)
    {
        try
        {
            var today = DateOnly.FromDateTime(DateTime.Now);
            var websiteRows = await _websiteRepository.GetDailyWebsiteUsageAsync(today);
            var settings = _settingsService is not null ? await _settingsService.GetCurrentAsync() : null;
            var hasBrowserAppUsage = TopApplications.Any(a => IsBrowserExecutable(a.ExecutableName));
            WebsiteSummaryText = FormatWebsiteSummaryText(websiteRows, settings, bridgeStatus, hasBrowserAppUsage);
        }
        catch
        {
            // Next regular refresh will reconcile.
        }
    }

    internal static string FormatWebsiteSummaryText(
        IReadOnlyList<DailyWebsiteSummary> websiteRows,
        UserSettings? settings,
        BrowserBridgeStatus? bridgeStatus,
        bool hasBrowserAppUsage)
    {
        var totalWebSeconds = websiteRows.Sum(w => w.TotalActiveSeconds);
        if (totalWebSeconds > 0 && websiteRows.Count > 0)
        {
            return $"Websites: {DurationFormatter.FormatCompact(totalWebSeconds)} across {websiteRows.Count} {(websiteRows.Count == 1 ? "site" : "sites")} (Top: {websiteRows[0].Domain})";
        }

        if (settings is { WebsiteTrackingEnabled: false })
        {
            return hasBrowserAppUsage
                ? "Browser apps tracked above • Website domain tracking is off"
                : "Website domain tracking is off — enable in Websites";
        }

        if (bridgeStatus is not { IsConnected: true })
        {
            return hasBrowserAppUsage
                ? "Browser apps tracked • Connect extension for site breakdown"
                : "Browser extension disconnected — connect in Websites";
        }

        return "Extension connected — no tracked domains today yet";
    }

    private static bool IsBrowserExecutable(string? executableName) =>
        executableName?.Trim().ToLowerInvariant() switch
        {
            "chrome.exe" or "msedge.exe" or "brave.exe" or "firefox.exe" or "opera.exe" or "vivaldi.exe" or "arc.exe" => true,
            _ => false
        };

    private static double ComputeHourlyYAxisLimit(double maxHourlyMinutes) =>
        maxHourlyMinutes <= 15 ? 15 : maxHourlyMinutes <= 30 ? 30 : 60;

    private void RebuildWeeklyAxesOnly()
    {
        var isDark = _themeService.CurrentTheme == AppThemeMode.Dark;
        var labelPaint = new SolidColorPaint(isDark ? new SKColor(0xA3, 0xA3, 0xA3) : new SKColor(0x66, 0x66, 0x66));
        var gridPaint = new SolidColorPaint(isDark ? new SKColor(0x24, 0x24, 0x24) : new SKColor(0xEA, 0xEA, 0xEA))
        {
            StrokeThickness = 1
        };

        WeeklyXAxes =
        [
            new Axis
            {
                Labels = _weeklyAxisLabels.ToArray(),
                LabelsPaint = labelPaint,
                TextSize = 12,
                ForceStepToMin = true,
                MinStep = 1,
                SeparatorsPaint = null
            }
        ];

        WeeklyYAxes =
        [
            new Axis
            {
                MinLimit = 0,
                LabelsPaint = labelPaint,
                TextSize = 12,
                Labeler = val => val >= 60 ? $"{val / 60.0:0.#}h" : $"{val:0}m",
                SeparatorsPaint = gridPaint
            }
        ];
    }

    private async Task TogglePauseAsync()
    {
        if (_tracker.IsPaused)
            await _tracker.ResumeAsync();
        else
            await _tracker.PauseAsync();

        await RefreshAsync();
    }
}
