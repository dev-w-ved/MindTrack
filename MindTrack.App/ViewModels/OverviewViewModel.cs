using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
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
    public double PercentageValue { get; init; }
    public string ComparisonText { get; init; } = "—";
}

public sealed class RecentActivityRowViewModel
{
    public string DisplayName { get; init; } = string.Empty;
    public ImageSource? Icon { get; init; }
    public string Initial => string.IsNullOrWhiteSpace(DisplayName) ? "?" : DisplayName[..1].ToUpperInvariant();
    public string TimeRangeText { get; init; } = string.Empty;
    public string DurationText { get; init; } = "0m";
}

public sealed class OverviewViewModel : ObservableObject
{
    private readonly IUsageTracker _tracker;
    private readonly IWebsiteRepository _websiteRepository;
    private readonly AppIconService _iconService;
    private readonly ThemeService _themeService;
    private readonly IUsageRepository? _usageRepository;
    private readonly IBreaksRepository? _breaksRepository;
    private readonly IWellbeingMonitor? _wellbeingMonitor;
    private readonly ObservableValue[] _hourlyValues;
    private readonly ObservableValue[] _weeklyValues;
    private readonly string[] _weeklyTooltipDates;
    private string[] _weeklyAxisLabels = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Today"];
    private readonly EventHandler<AppThemeMode> _themeChangedHandler;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private int _refreshGeneration;

    private string _dateSubtitle = DateTime.Now.ToString("dddd, MMM d");
    private string _activeScreenTimeText = "0m";
    private string _elapsedScreenTimeText = "0m elapsed";
    private string _idleTimeText = "0m idle";
    private string _idleDurationText = "0m";
    private string _idleShareSubtitle = "0% of elapsed";
    private string _breaksTodayText = "0 taken";
    private string _breaksSubtitle = "Break reminders ready";
    private string _productiveShareSubtitle = "0% constructive • 0m distracting";
    private string _yesterdayTotalText = "No data yesterday";
    private string _yesterdayDeltaText = "First day tracking";
    private string _dailyGoalText = "Goal: 6h";
    private string _goalPercentText = "0%";
    private double _goalProgressPercent;
    private Brush _goalProgressBrush = Brushes.MediumPurple;

    private GridLength _productiveSegment = new(1, GridUnitType.Star);
    private GridLength _entertainmentSegment = new(0, GridUnitType.Star);
    private GridLength _socialSegment = new(0, GridUnitType.Star);
    private GridLength _neutralSegment = new(0, GridUnitType.Star);
    private bool _hasUsageSegments;
    private string _productiveSummaryText = "0m";
    private string _entertainmentSummaryText = "0m";
    private string _socialSummaryText = "0m";
    private string _neutralSummaryText = "0m";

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
    private string _websiteSummaryText = "No browser activity yet";
    private string _currentAppBanner = "Waiting for window activity...";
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
    private string _weeklyAverageText = "0m / day avg";
    private string _trackingStateBadgeText = "Stopped";
    private SolidColorPaint _tooltipBackgroundPaint = new(new SKColor(0x1C, 0x1C, 0x1E));
    private SolidColorPaint _tooltipTextPaint = new(new SKColor(0xF5, 0xF5, 0xF5));

    public OverviewViewModel(
        IUsageTracker tracker,
        IWebsiteRepository websiteRepository,
        AppIconService iconService,
        ThemeService themeService,
        IUsageRepository? usageRepository = null,
        IBreaksRepository? breaksRepository = null,
        IWellbeingMonitor? wellbeingMonitor = null)
    {
        _tracker = tracker;
        _websiteRepository = websiteRepository;
        _iconService = iconService;
        _themeService = themeService;
        _usageRepository = usageRepository;
        _breaksRepository = breaksRepository;
        _wellbeingMonitor = wellbeingMonitor;

        _hourlyValues = Enumerable.Range(0, 24).Select(_ => new ObservableValue(0)).ToArray();
        _hourlySeries =
        [
            new ColumnSeries<ObservableValue>
            {
                Values = _hourlyValues,
                Name = "Active",
                Fill = new SolidColorPaint(new SKColor(0x64, 0x88, 0xF5)),
                Rx = 4,
                Ry = 4,
                MaxBarWidth = 16,
                AnimationsSpeed = TimeSpan.Zero,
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
                Fill = new SolidColorPaint(new SKColor(0x64, 0x88, 0xF5)),
                Rx = 4,
                Ry = 4,
                MaxBarWidth = 26,
                AnimationsSpeed = TimeSpan.Zero,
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
        RebuildChartAxes();
    }

    public void Dispose()
    {
        _themeService.ThemeChanged -= _themeChangedHandler;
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
    public bool HasUsageSegments { get => _hasUsageSegments; private set => SetProperty(ref _hasUsageSegments, value); }
    public string ProductiveSummaryText { get => _productiveSummaryText; private set => SetProperty(ref _productiveSummaryText, value); }
    public string EntertainmentSummaryText { get => _entertainmentSummaryText; private set => SetProperty(ref _entertainmentSummaryText, value); }
    public string SocialSummaryText { get => _socialSummaryText; private set => SetProperty(ref _socialSummaryText, value); }
    public string NeutralSummaryText { get => _neutralSummaryText; private set => SetProperty(ref _neutralSummaryText, value); }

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
    public string WeeklyAverageText { get => _weeklyAverageText; private set => SetProperty(ref _weeklyAverageText, value); }
    public string IdleDurationText { get => _idleDurationText; private set => SetProperty(ref _idleDurationText, value); }
    public string IdleShareSubtitle { get => _idleShareSubtitle; private set => SetProperty(ref _idleShareSubtitle, value); }
    public string BreaksTodayText { get => _breaksTodayText; private set => SetProperty(ref _breaksTodayText, value); }
    public string BreaksSubtitle { get => _breaksSubtitle; private set => SetProperty(ref _breaksSubtitle, value); }
    public string ProductiveShareSubtitle { get => _productiveShareSubtitle; private set => SetProperty(ref _productiveShareSubtitle, value); }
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

        CurrentAppBanner = snapshot.TrackingState switch
        {
            TrackingState.Paused => "Tracking paused by user",
            TrackingState.Locked => "Windows session locked",
            TrackingState.Suspended => "System suspended",
            TrackingState.Idle => "User idle — active clock paused",
            TrackingState.Recovering => "Recovering foreground tracking monitor...",
            TrackingState.Error => "Tracking error — check diagnostic logs",
            TrackingState.Unknown => "Idle signal unavailable — active clock paused",
            TrackingState.Active when snapshot.CurrentForegroundApp is not null =>
                snapshot.CurrentForegroundApp.DisplayName,
            _ => "Monitoring active window..."
        };

        TrackingStateBadgeText = snapshot.TrackingState switch
        {
            TrackingState.Active => "Tracking Active",
            TrackingState.Idle => "User Idle",
            TrackingState.Paused => _tracker.IsOnBreak ? "On Break" : "Paused",
            TrackingState.Locked => "Locked",
            TrackingState.Suspended => "Suspended",
            TrackingState.Recovering => "Recovering",
            TrackingState.Error => "Error",
            TrackingState.Unknown => "Unavailable",
            _ => "Stopped"
        };

        ActiveScreenTimeText = DurationFormatter.FormatCompact(snapshot.TotalActiveSeconds);
        ElapsedScreenTimeText = $"{DurationFormatter.FormatCompact(snapshot.TotalElapsedSeconds)} elapsed";
        IdleTimeText = $"{DurationFormatter.FormatCompact(snapshot.TotalIdleSeconds)} idle";
        IdleDurationText = DurationFormatter.FormatCompact(snapshot.TotalIdleSeconds);
        var idleShare = snapshot.TotalElapsedSeconds > 0
            ? Math.Round(snapshot.TotalIdleSeconds * 100.0 / snapshot.TotalElapsedSeconds)
            : 0;
        IdleShareSubtitle = snapshot.TotalElapsedSeconds > 0
            ? $"{idleShare:0}% of {DurationFormatter.FormatCompact(snapshot.TotalElapsedSeconds)} elapsed"
            : "No idle periods recorded";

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
        GoalProgressBrush = Application.Current?.TryFindResource(brushKey) as Brush ?? Brushes.MediumPurple;

        // Category breakdown bar (4 visual summary groups covering all 7 categories)
        var prod = snapshot.ProductiveSeconds + snapshot.EducationSeconds;
        var ent = snapshot.EntertainmentSeconds + snapshot.GamingSeconds;
        var soc = snapshot.SocialSeconds + snapshot.CommunicationSeconds;
        var neu = snapshot.NeutralSeconds;
        var sum = prod + ent + soc + neu;

        HasUsageSegments = sum > 0;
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
        var prodShare = sum > 0 ? Math.Round(prod * 100.0 / sum) : 0;
        ProductiveShareSubtitle = sum > 0
            ? $"{prodShare:0}% constructive • {DurationFormatter.FormatCompact(ent + soc)} distracting"
            : "Start working to see balance";
        EntertainmentSummaryText = DurationFormatter.FormatCompact(ent);
        SocialSummaryText = DurationFormatter.FormatCompact(soc);
        NeutralSummaryText = DurationFormatter.FormatCompact(neu);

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
            string cmp;
            if (!app.HasYesterdayData)
                cmp = "New today";
            else if (app.YesterdayActiveSeconds == 0)
                cmp = "New today";
            else
            {
                var diff = app.ActiveSeconds - app.YesterdayActiveSeconds;
                cmp = diff == 0
                    ? "Same"
                    : $"{(diff > 0 ? "+" : "-")}{DurationFormatter.FormatCompact(Math.Abs(diff))}";
            }

            TopApplications.Add(new TopAppRowViewModel
            {
                AppId = app.AppId,
                DisplayName = app.DisplayName,
                ExecutableName = app.ExecutableName,
                Icon = _iconService.GetIcon(app.ExecutablePath),
                Category = app.Category,
                TimeSpentText = DurationFormatter.FormatCompact(app.ActiveSeconds),
                PercentageText = $"{app.PercentageOfTotal:0}%",
                PercentageValue = Math.Clamp(app.PercentageOfTotal, 0, 100),
                ComparisonText = cmp
            });
        }
        HasTopApps = TopApplications.Count > 0;

        try
        {
            var websiteRows = await _websiteRepository.GetDailyWebsiteUsageAsync(today);
            var totalWebSeconds = websiteRows.Sum(w => w.TotalActiveSeconds);
            WebsiteSummaryText = totalWebSeconds > 0 && websiteRows.Count > 0
                ? $"{DurationFormatter.FormatCompact(totalWebSeconds)} across {websiteRows.Count} {(websiteRows.Count == 1 ? "site" : "sites")} (Top: {websiteRows[0].Domain})"
                : "No browser activity yet";
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Overview", "WebSummary", "Failed loading website summary for overview.", ex);
            WebsiteSummaryText = "Unavailable";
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
        for (var h = 0; h < 24 && h < snapshot.HourlyActivity.Count; h++)
        {
            var mins = snapshot.HourlyActivity[h].ActiveMinutes;
            if (!Equals(_hourlyValues[h].Value, mins))
            {
                _hourlyValues[h].Value = mins;
            }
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
                    if (DateOnly.TryParse(row.LocalDate, out var d))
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
            WeeklyAverageText = $"{DurationFormatter.FormatCompact(weekTotalSeconds / 7)} / day avg";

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

            if (_wellbeingMonitor is not null)
            {
                var remainingMap = _wellbeingMonitor.GetBreakSecondsRemainingSnapshot();
                if (remainingMap.Count > 0)
                {
                    var minSecs = remainingMap.Values.Where(s => s >= 0).DefaultIfEmpty(0).Min();
                    BreaksSubtitle = minSecs > 0
                        ? $"Next break in {DurationFormatter.FormatCompact(minSecs)}"
                        : "Break reminder due";
                }
                else
                {
                    BreaksSubtitle = "Break reminders ready";
                }
            }
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Overview", "BreakSummary", "Failed loading break statistics for overview.", ex);
        }
    }

    private void RebuildChartAxes()
    {
        var isDark = _themeService.CurrentTheme == AppThemeMode.Dark;
        var labelPaint = new SolidColorPaint(isDark ? new SKColor(0xA1, 0xA1, 0xA6) : new SKColor(0x52, 0x52, 0x5B));
        var gridPaint = new SolidColorPaint(isDark ? new SKColor(0x22, 0x22, 0x26) : new SKColor(0xE6, 0xE6, 0xEB))
        {
            StrokeThickness = 1
        };

        TooltipBackgroundPaint = new SolidColorPaint(isDark ? new SKColor(0x1C, 0x1C, 0x1E) : new SKColor(0xFF, 0xFF, 0xFF));
        TooltipTextPaint = new SolidColorPaint(isDark ? new SKColor(0xF5, 0xF5, 0xF5) : new SKColor(0x11, 0x11, 0x13));

        RebuildWeeklyAxesOnly();

        var labels = Enumerable.Range(0, 24)
            .Select(h => h % 4 == 0 ? $"{h:00}:00" : string.Empty)
            .ToArray();

        XAxes =
        [
            new Axis
            {
                Labels = labels,
                LabelsPaint = labelPaint,
                TextSize = 12,
                ForceStepToMin = true,
                MinStep = 1,
                SeparatorsPaint = null
            }
        ];

        YAxes =
        [
            new Axis
            {
                MinLimit = 0,
                MaxLimit = 60,
                LabelsPaint = labelPaint,
                TextSize = 12,
                Labeler = val => $"{val:0}m",
                SeparatorsPaint = gridPaint
            }
        ];
    }

    private void RebuildWeeklyAxesOnly()
    {
        var isDark = _themeService.CurrentTheme == AppThemeMode.Dark;
        var labelPaint = new SolidColorPaint(isDark ? new SKColor(0xA1, 0xA1, 0xA6) : new SKColor(0x52, 0x52, 0x5B));
        var gridPaint = new SolidColorPaint(isDark ? new SKColor(0x22, 0x22, 0x26) : new SKColor(0xE6, 0xE6, 0xEB))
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
