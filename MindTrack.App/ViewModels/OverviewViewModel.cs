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
    public string TimeSpentText { get; init; } = "0m";
    public string PercentageText { get; init; } = "0%";
    public double PercentageValue { get; init; }
    public string ComparisonText { get; init; } = "—";
}

public sealed class OverviewViewModel : ObservableObject
{
    private readonly IUsageTracker _tracker;
    private readonly IWebsiteRepository _websiteRepository;
    private readonly AppIconService _iconService;
    private readonly ThemeService _themeService;
    private readonly ObservableValue[] _hourlyValues;
    private readonly EventHandler<AppThemeMode> _themeChangedHandler;

    private string _dateSubtitle = DateTime.Now.ToString("dddd, MMM d");
    private string _activeScreenTimeText = "0m";
    private string _elapsedScreenTimeText = "0m elapsed";
    private string _idleTimeText = "0m idle";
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
    private SolidColorPaint _tooltipBackgroundPaint = new(new SKColor(0x1C, 0x1F, 0x25));
    private SolidColorPaint _tooltipTextPaint = new(new SKColor(0xF4, 0xF4, 0xF5));

    public OverviewViewModel(
        IUsageTracker tracker,
        IWebsiteRepository websiteRepository,
        AppIconService iconService,
        ThemeService themeService)
    {
        _tracker = tracker;
        _websiteRepository = websiteRepository;
        _iconService = iconService;
        _themeService = themeService;

        _hourlyValues = Enumerable.Range(0, 24).Select(_ => new ObservableValue(0)).ToArray();
        _hourlySeries =
        [
            new ColumnSeries<ObservableValue>
            {
                Values = _hourlyValues,
                Name = "Active Minutes",
                Fill = new SolidColorPaint(new SKColor(0x8B, 0x7C, 0xFF)),
                Rx = 4,
                Ry = 4,
                MaxBarWidth = 18,
                AnimationsSpeed = TimeSpan.Zero,
                YToolTipLabelFormatter = point =>
                {
                    var hour = Math.Clamp((int)point.Index, 0, 23);
                    return $"{hour:00}:00 — {point.Coordinate.PrimaryValue:0.#} min active";
                }
            }
        ];

        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        StartFocusCommand = new RelayCommand(() => NavigateRequested?.Invoke(NavPage.Focus));
        ViewApplicationsCommand = new RelayCommand(() => NavigateRequested?.Invoke(NavPage.Applications));
        ViewWebsitesCommand = new RelayCommand(() => NavigateRequested?.Invoke(NavPage.Websites));
        OpenGoalModalCommand = new RelayCommand(() => OpenGoalModalRequested?.Invoke());
        TakeBreakCommand = new RelayCommand(() => OpenBreakModalRequested?.Invoke());
        TogglePauseCommand = new AsyncRelayCommand(TogglePauseAsync);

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
    public ObservableCollection<SmartInsightItem> SmartInsights { get; } = [];

    public RelayCommand StartFocusCommand { get; }
    public RelayCommand ViewApplicationsCommand { get; }
    public RelayCommand ViewWebsitesCommand { get; }
    public RelayCommand OpenGoalModalCommand { get; }
    public RelayCommand TakeBreakCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand TogglePauseCommand { get; }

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
    public SolidColorPaint TooltipBackgroundPaint { get => _tooltipBackgroundPaint; private set => SetProperty(ref _tooltipBackgroundPaint, value); }
    public SolidColorPaint TooltipTextPaint { get => _tooltipTextPaint; private set => SetProperty(ref _tooltipTextPaint, value); }

    public async Task RefreshAsync()
    {
        if (!_hasLoadedOnce)
            IsLoading = true;

        try
        {
            HasError = false;
            ErrorMessage = string.Empty;

            var today = DateOnly.FromDateTime(DateTime.Now);
            var snapshot = await _tracker.GetDashboardSnapshotAsync(today);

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
                $"Tracking {snapshot.CurrentForegroundApp.DisplayName}",
            _ => "Monitoring active window..."
        };

        ActiveScreenTimeText = DurationFormatter.FormatCompact(snapshot.TotalActiveSeconds);
        ElapsedScreenTimeText = $"{DurationFormatter.FormatCompact(snapshot.TotalElapsedSeconds)} elapsed";
        IdleTimeText = $"{DurationFormatter.FormatCompact(snapshot.TotalIdleSeconds)} idle";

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
            : rawPct >= 85.0 ? "WarningBrush" : "PrimaryAccentBrush";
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

    private void RebuildChartAxes()
    {
        var isDark = _themeService.CurrentTheme == AppThemeMode.Dark;
        var labelPaint = new SolidColorPaint(isDark ? new SKColor(0xB4, 0xB7, 0xC2) : new SKColor(0x50, 0x56, 0x64));
        var gridPaint = new SolidColorPaint(isDark ? new SKColor(0x28, 0x2D, 0x38) : new SKColor(0xE2, 0xE5, 0xEE))
        {
            StrokeThickness = 1
        };

        TooltipBackgroundPaint = new SolidColorPaint(isDark ? new SKColor(0x1C, 0x1F, 0x25) : new SKColor(0xFF, 0xFF, 0xFF));
        TooltipTextPaint = new SolidColorPaint(isDark ? new SKColor(0xF4, 0xF4, 0xF5) : new SKColor(0x14, 0x16, 0x1D));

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

    private async Task TogglePauseAsync()
    {
        if (_tracker.IsPaused)
            await _tracker.ResumeAsync();
        else
            await _tracker.PauseAsync();

        await RefreshAsync();
    }
}
