using System.Collections.ObjectModel;
using System.IO;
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
using MindTrack.Intelligence.Analytics;
using SkiaSharp;

namespace MindTrack.App.ViewModels;

public sealed class SessionRowViewModel
{
    public string DisplayName { get; init; } = string.Empty;
    public ImageSource? Icon { get; init; }
    public string Initial => string.IsNullOrWhiteSpace(DisplayName) ? "?" : DisplayName[..1].ToUpperInvariant();
    public AppCategory Category { get; init; }
    public DateTimeOffset StartUtc { get; init; }
    public int ActiveSeconds { get; init; }
    public int IdleSeconds { get; init; }
    public string TimeRangeText { get; init; } = string.Empty;
    public string ActiveDurationText { get; init; } = string.Empty;
    public string IdleDurationText { get; init; } = string.Empty;
    public string EndReasonText { get; init; } = string.Empty;
}

public sealed class AnalyticsAppRowViewModel
{
    public string DisplayName { get; init; } = string.Empty;
    public string ExecutableName { get; init; } = string.Empty;
    public ImageSource? Icon { get; init; }
    public string Initial => string.IsNullOrWhiteSpace(DisplayName) ? "?" : DisplayName[..1].ToUpperInvariant();
    public AppCategory Category { get; init; }
    public string CategoryLabel => Category.ToString();
    public long ActiveSeconds { get; init; }
    public double ShareValue { get; init; }
    public int LongestSeconds { get; init; }
    public string ActiveText { get; init; } = "0m";
    public string ShareText { get; init; } = "0%";
    public int Sessions { get; init; }
    public string LongestText { get; init; } = "0m";
}

public sealed class CategoryLegendRowViewModel
{
    public AppCategory Category { get; init; }
    public string Name => Category.ToString();
    public string DurationText { get; init; } = "0m";
    public string ShareText { get; init; } = "0%";
}

public sealed class ScreenTimeViewModel : ObservableObject, IDisposable
{
    private readonly IUsageRepository _usageRepository;
    private readonly IUsageTracker _tracker;
    private readonly UsageAnalyticsService _analyticsService;
    private readonly AppIconService _iconService;
    private readonly ThemeService _themeService;
    private readonly EventHandler<AppThemeMode> _themeChangedHandler;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private int _refreshGeneration;

    private AnalyticsReport? _currentReport;
    private DateOnly _lastPresetAnchorDate = DateOnly.FromDateTime(DateTime.Today);
    private string _selectedPreset = "7D";
    private DateTime _fromDateTime = DateTime.Today.AddDays(-6);
    private DateTime _toDateTime = DateTime.Today;
    private bool _isCustomRange;
    private bool _showTimelineTab;

    private string _rangeTitle = "Last 7 Days";
    private string _activeTimeText = "0m";
    private string _dailyAverageText = "0m / day";
    private string _idleTimeText = "0m";
    private string _elapsedTimeText = "0m elapsed";
    private string _productiveTimeText = "0m";
    private string _unproductiveTimeText = "0m";
    private string _productiveRatioText = "0% productive";
    private System.Windows.GridLength _constructiveSegment = new(1, System.Windows.GridUnitType.Star);
    private System.Windows.GridLength _otherSegment = new(1, System.Windows.GridUnitType.Star);
    private string _sessionCountText = "0";
    private string _focusCountText = "0 sessions";
    private string _exportStatusMessage = string.Empty;

    private bool _hasTrendData;
    private bool _hasCategories;
    private bool _hasApps;
    private bool _hasSessions;
    private bool _isLoading = true;
    private bool _hasLoadedOnce;
    private bool _hasError;
    private string _errorMessage = string.Empty;
    private string _appSortColumn = "Active";
    private bool _appSortDescending = true;
    private string _sessionSortColumn = "Time";
    private bool _sessionSortDescending = true;
    private readonly List<AnalyticsAppRowViewModel> _rawApps = [];
    private readonly List<SessionRowViewModel> _rawSessions = [];

    private string[] _lastTrendAxisLabels = [];
    private ISeries[] _trendSeries = [];
    private Axis[] _trendXAxes = [];
    private Axis[] _trendYAxes = [];
    private ISeries[] _categorySeries = [];
    private SolidColorPaint _tooltipBgPaint = new(new SKColor(0x20, 0x20, 0x20));
    private SolidColorPaint _tooltipTextPaint = new(new SKColor(0xF5, 0xF5, 0xF5));

    public ScreenTimeViewModel(
        IUsageRepository usageRepository,
        IUsageTracker tracker,
        UsageAnalyticsService analyticsService,
        AppIconService iconService,
        ThemeService themeService)
    {
        _usageRepository = usageRepository;
        _tracker = tracker;
        _analyticsService = analyticsService;
        _iconService = iconService;
        _themeService = themeService;

        _themeChangedHandler = (_, _) => UpdateChartThemes();
        _themeService.ThemeChanged += _themeChangedHandler;

        SelectPresetCommand = new AsyncRelayCommand(param => SelectPresetAsync(param as string ?? "Today"));
        ApplyCustomRangeCommand = new AsyncRelayCommand(ApplyCustomRangeAsync);
        SwitchSubTabCommand = new RelayCommand(param => ShowTimelineTab = string.Equals(param as string, "Timeline", StringComparison.OrdinalIgnoreCase));
        RefreshCommand = new AsyncRelayCommand(() => RefreshAsync(flushPending: true));
        SortAppsCommand = new RelayCommand(param => SortApps(param as string ?? "Active"));
        SortSessionsCommand = new RelayCommand(param => SortSessions(param as string ?? "Time"));
        ExportCsvCommand = new AsyncRelayCommand(ExportCsvAsync);
        ExportPdfCommand = new AsyncRelayCommand(ExportPdfAsync);

        UpdateChartThemes();
    }

    public ObservableCollection<AnalyticsAppRowViewModel> RangeApplications { get; } = [];
    public ObservableCollection<CategoryLegendRowViewModel> CategoryLegend { get; } = [];
    public ObservableCollection<SessionRowViewModel> Sessions { get; } = [];

    public AsyncRelayCommand SelectPresetCommand { get; }
    public AsyncRelayCommand ApplyCustomRangeCommand { get; }
    public RelayCommand SwitchSubTabCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public RelayCommand SortAppsCommand { get; }
    public RelayCommand SortSessionsCommand { get; }
    public AsyncRelayCommand ExportCsvCommand { get; }
    public AsyncRelayCommand ExportPdfCommand { get; }

    public bool IsTodayPreset => _selectedPreset == "Today";
    public bool Is7DaysPreset => _selectedPreset == "7D";
    public bool Is30DaysPreset => _selectedPreset == "30D";
    public bool IsCustomPreset => _selectedPreset == "Custom";

    public bool IsCustomRange
    {
        get => _isCustomRange;
        private set => SetProperty(ref _isCustomRange, value);
    }

    public bool ShowTimelineTab
    {
        get => _showTimelineTab;
        set
        {
            if (SetProperty(ref _showTimelineTab, value))
                OnPropertyChanged(nameof(ShowApplicationsTab));
        }
    }

    public bool ShowApplicationsTab => !ShowTimelineTab;

    public DateTime FromDateTime
    {
        get => _fromDateTime;
        set => SetProperty(ref _fromDateTime, value);
    }

    public DateTime ToDateTime
    {
        get => _toDateTime;
        set => SetProperty(ref _toDateTime, value);
    }

    public string RangeTitle { get => _rangeTitle; private set => SetProperty(ref _rangeTitle, value); }
    public string ActiveTimeText { get => _activeTimeText; private set => SetProperty(ref _activeTimeText, value); }
    public string DailyAverageText { get => _dailyAverageText; private set => SetProperty(ref _dailyAverageText, value); }
    public string IdleTimeText { get => _idleTimeText; private set => SetProperty(ref _idleTimeText, value); }
    public string ElapsedTimeText { get => _elapsedTimeText; private set => SetProperty(ref _elapsedTimeText, value); }
    public string ProductiveTimeText { get => _productiveTimeText; private set => SetProperty(ref _productiveTimeText, value); }
    public string UnproductiveTimeText { get => _unproductiveTimeText; private set => SetProperty(ref _unproductiveTimeText, value); }
    public string ProductiveRatioText { get => _productiveRatioText; private set => SetProperty(ref _productiveRatioText, value); }
    public System.Windows.GridLength ConstructiveSegment { get => _constructiveSegment; private set => SetProperty(ref _constructiveSegment, value); }
    public System.Windows.GridLength OtherSegment { get => _otherSegment; private set => SetProperty(ref _otherSegment, value); }
    public string SessionCountText { get => _sessionCountText; private set => SetProperty(ref _sessionCountText, value); }
    public string FocusCountText { get => _focusCountText; private set => SetProperty(ref _focusCountText, value); }
    public string ExportStatusMessage { get => _exportStatusMessage; private set => SetProperty(ref _exportStatusMessage, value); }

    public bool HasTrendData { get => _hasTrendData; private set => SetProperty(ref _hasTrendData, value); }
    public bool HasCategories { get => _hasCategories; private set => SetProperty(ref _hasCategories, value); }
    public bool HasApps { get => _hasApps; private set => SetProperty(ref _hasApps, value); }
    public bool HasSessions { get => _hasSessions; private set => SetProperty(ref _hasSessions, value); }
    public bool IsLoading { get => _isLoading; private set => SetProperty(ref _isLoading, value); }
    public bool HasError { get => _hasError; private set => SetProperty(ref _hasError, value); }
    public string ErrorMessage { get => _errorMessage; private set => SetProperty(ref _errorMessage, value); }

    public ISeries[] TrendSeries { get => _trendSeries; private set => SetProperty(ref _trendSeries, value); }
    public Axis[] TrendXAxes { get => _trendXAxes; private set => SetProperty(ref _trendXAxes, value); }
    public Axis[] TrendYAxes { get => _trendYAxes; private set => SetProperty(ref _trendYAxes, value); }
    public ISeries[] CategorySeries { get => _categorySeries; private set => SetProperty(ref _categorySeries, value); }
    public SolidColorPaint TooltipBackgroundPaint { get => _tooltipBgPaint; private set => SetProperty(ref _tooltipBgPaint, value); }
    public SolidColorPaint TooltipTextPaint { get => _tooltipTextPaint; private set => SetProperty(ref _tooltipTextPaint, value); }

    public Task RefreshAsync() => RefreshAsync(flushPending: true);

    public Task RefreshWithoutFlushAsync() => RefreshAsync(flushPending: false);

    public async Task RefreshAsync(bool flushPending)
    {
        var generation = Interlocked.Increment(ref _refreshGeneration);
        await _refreshLock.WaitAsync();
        try
        {
            if (generation != Volatile.Read(ref _refreshGeneration))
                return;

            if (flushPending || !_hasLoadedOnce)
                IsLoading = true;

            try
            {
                HasError = false;
                ErrorMessage = string.Empty;

                if (flushPending)
                {
                    await _tracker.FlushPendingAsync();
                    if (generation != Volatile.Read(ref _refreshGeneration))
                        return;
                }

        var currentToday = DateTime.Today;
        var currentTodayDateOnly = DateOnly.FromDateTime(currentToday);
        if (!IsCustomRange && _lastPresetAnchorDate != currentTodayDateOnly)
        {
            _lastPresetAnchorDate = currentTodayDateOnly;
            FromDateTime = _selectedPreset switch
            {
                "Today" => currentToday,
                "30D" => currentToday.AddDays(-29),
                _ => currentToday.AddDays(-6)
            };
            ToDateTime = currentToday;
        }

        var from = DateOnly.FromDateTime(FromDateTime.Date);
        var to = DateOnly.FromDateTime(ToDateTime.Date);
        if (to < from)
        {
            (from, to) = (to, from);
            FromDateTime = from.ToDateTime(TimeOnly.MinValue);
            ToDateTime = to.ToDateTime(TimeOnly.MinValue);
        }

        RangeTitle = from == to
            ? from.ToString("ddd, MMM d, yyyy")
            : $"{from:MMM d} – {to:MMM d, yyyy} ({(to.DayNumber - from.DayNumber + 1)} days)";

        var report = await _analyticsService.BuildReportAsync(from, to);
        if (generation != Volatile.Read(ref _refreshGeneration))
            return;
        _currentReport = report;

        ActiveTimeText = DurationFormatter.FormatCompact(report.TotalActiveSeconds);
        DailyAverageText = $"{DurationFormatter.FormatCompact(report.DailyAverageActiveSeconds)} / day";
        IdleTimeText = DurationFormatter.FormatCompact(report.TotalIdleSeconds);
        ElapsedTimeText = $"{DurationFormatter.FormatCompact(report.TotalElapsedSeconds)} elapsed";

        ProductiveTimeText = DurationFormatter.FormatCompact(report.ProductiveSeconds);
        UnproductiveTimeText = DurationFormatter.FormatCompact(report.UnproductiveSeconds);
        var prodPct = report.TotalActiveSeconds > 0
            ? (double)report.ProductiveSeconds / report.TotalActiveSeconds * 100.0
            : 0.0;
        ProductiveRatioText = $"{prodPct:0}% constructive";

        var segTotal = report.ProductiveSeconds + report.UnproductiveSeconds;
        if (segTotal > 0)
        {
            ConstructiveSegment = new System.Windows.GridLength(Math.Max(0.01, (double)report.ProductiveSeconds / segTotal), System.Windows.GridUnitType.Star);
            OtherSegment = new System.Windows.GridLength(Math.Max(0.01, (double)report.UnproductiveSeconds / segTotal), System.Windows.GridUnitType.Star);
        }
        else
        {
            ConstructiveSegment = new System.Windows.GridLength(1, System.Windows.GridUnitType.Star);
            OtherSegment = new System.Windows.GridLength(1, System.Windows.GridUnitType.Star);
        }

        SessionCountText = report.TotalSessions.ToString();
        FocusCountText = report.FocusSummary.CompletedSessions == 1
            ? "1 focus session"
            : $"{report.FocusSummary.CompletedSessions} focus sessions";

        // Populate Application table
        _rawApps.Clear();
        foreach (var app in report.Applications)
        {
            _rawApps.Add(new AnalyticsAppRowViewModel
            {
                DisplayName = app.DisplayName,
                ExecutableName = app.ExecutableName,
                Icon = _iconService.GetIcon(app.ExecutablePath),
                Category = app.Category,
                ActiveSeconds = app.ActiveSeconds,
                ActiveText = DurationFormatter.FormatCompact(app.ActiveSeconds),
                ShareValue = app.PercentageOfTotal,
                ShareText = $"{app.PercentageOfTotal:0.#}%",
                Sessions = app.SessionCount,
                LongestSeconds = app.LongestSessionSeconds,
                LongestText = DurationFormatter.FormatCompact(app.LongestSessionSeconds)
            });
        }
        ApplyAppSorting();

        // Populate Category Doughnut & Legend
        CategoryLegend.Clear();
        var pieSeriesList = new List<ISeries>();
        foreach (var cat in report.CategoryBreakdown)
        {
            CategoryLegend.Add(new CategoryLegendRowViewModel
            {
                Category = cat.Category,
                DurationText = DurationFormatter.FormatCompact(cat.ActiveSeconds),
                ShareText = $"{cat.Percentage:0.#}%"
            });

            var isDark = _themeService.CurrentTheme == AppThemeMode.Dark;
            pieSeriesList.Add(new PieSeries<double>
            {
                Values = [Math.Round(cat.ActiveSeconds / 60.0, 1)],
                Name = cat.Category.ToString(),
                Fill = new SolidColorPaint(GetCategoryColor(cat.Category, isDark)),
                InnerRadius = 54,
                AnimationsSpeed = TimeSpan.Zero,
                ToolTipLabelFormatter = p => $"{DurationFormatter.FormatCompact(cat.ActiveSeconds)} ({cat.Percentage:0.#}%)"
            });
        }
        CategorySeries = [.. pieSeriesList];
        HasCategories = CategoryLegend.Count > 0;

        // Trend Chart: Hourly when 1 day selected, Daily when multi-day selected
        if (from == to)
        {
            var hourly = await _usageRepository.GetHourlyActivityAsync(to);
            var vals = hourly.Select(h => h.ActiveMinutes).ToArray();
            var labels = hourly.Select(h => h.Hour % 4 == 0 ? $"{h.Hour:00}:00" : string.Empty).ToArray();
            var fullLabels = hourly.Select(h => $"{h.Hour:00}:00").ToArray();

            HasTrendData = vals.Any(v => v > 0);
            SetTrendChart(vals, labels, fullLabels);
        }
        else
        {
            var vals = report.DailyTrend.Select(d => d.ActiveMinutes).ToArray();
            var step = Math.Max(1, report.DailyTrend.Count / 7);
            var labels = report.DailyTrend
                .Select((d, idx) => idx % step == 0 || idx == report.DailyTrend.Count - 1 ? d.ShortDateLabel : string.Empty)
                .ToArray();
            var fullLabels = report.DailyTrend.Select(d => d.Date.ToString("ddd, MMM d")).ToArray();

            HasTrendData = report.TotalActiveSeconds > 0;
            SetTrendChart(vals, labels, fullLabels);
        }

        // Session Timeline for ToDate
        var dbSessions = await _usageRepository.GetSessionsForDateAsync(to);
        _rawSessions.Clear();
        foreach (var s in dbSessions)
        {
            var startLocal = s.StartUtc.ToLocalTime();
            var endLocal = s.EndUtc.ToLocalTime();

            _rawSessions.Add(new SessionRowViewModel
            {
                DisplayName = s.DisplayName,
                Icon = _iconService.GetIcon(s.ExecutablePath),
                Category = s.Category,
                StartUtc = s.StartUtc,
                ActiveSeconds = s.ActiveSeconds,
                IdleSeconds = s.IdleSeconds,
                TimeRangeText = $"{startLocal:HH:mm:ss} – {endLocal:HH:mm:ss}",
                ActiveDurationText = DurationFormatter.FormatDetailed(s.ActiveSeconds),
                IdleDurationText = s.IdleSeconds > 0 ? DurationFormatter.FormatDetailed(s.IdleSeconds) : "0s",
                EndReasonText = s.EndReason.ToString()
            });
        }
        ApplySessionSorting();
        _hasLoadedOnce = true;
            }
            catch (Exception ex)
            {
                MindTrackLogger.Warning("ScreenTime", "Refresh", "Failed loading screen-time analytics.", ex);
                HasError = true;
                ErrorMessage = "Unable to load screen-time analytics. Please try again.";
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

    private void SortApps(string column)
    {
        if (string.Equals(_appSortColumn, column, StringComparison.OrdinalIgnoreCase))
            _appSortDescending = !_appSortDescending;
        else
        {
            _appSortColumn = column;
            _appSortDescending = !string.Equals(column, "App", StringComparison.OrdinalIgnoreCase) &&
                                 !string.Equals(column, "Category", StringComparison.OrdinalIgnoreCase);
        }
        ApplyAppSorting();
    }

    private void ApplyAppSorting()
    {
        IEnumerable<AnalyticsAppRowViewModel> ordered = (_appSortColumn, _appSortDescending) switch
        {
            ("App", false) => _rawApps.OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase),
            ("App", true) => _rawApps.OrderByDescending(a => a.DisplayName, StringComparer.OrdinalIgnoreCase),
            ("Category", false) => _rawApps.OrderBy(a => a.CategoryLabel, StringComparer.OrdinalIgnoreCase),
            ("Category", true) => _rawApps.OrderByDescending(a => a.CategoryLabel, StringComparer.OrdinalIgnoreCase),
            ("Share", false) => _rawApps.OrderBy(a => a.ShareValue),
            ("Share", true) => _rawApps.OrderByDescending(a => a.ShareValue),
            ("Sessions", false) => _rawApps.OrderBy(a => a.Sessions),
            ("Sessions", true) => _rawApps.OrderByDescending(a => a.Sessions),
            ("Longest", false) => _rawApps.OrderBy(a => a.LongestSeconds),
            ("Longest", true) => _rawApps.OrderByDescending(a => a.LongestSeconds),
            ("Active", false) => _rawApps.OrderBy(a => a.ActiveSeconds),
            _ => _rawApps.OrderByDescending(a => a.ActiveSeconds)
        };

        RangeApplications.Clear();
        foreach (var item in ordered)
            RangeApplications.Add(item);
        HasApps = RangeApplications.Count > 0;
    }

    private void SortSessions(string column)
    {
        if (string.Equals(_sessionSortColumn, column, StringComparison.OrdinalIgnoreCase))
            _sessionSortDescending = !_sessionSortDescending;
        else
        {
            _sessionSortColumn = column;
            _sessionSortDescending = !string.Equals(column, "App", StringComparison.OrdinalIgnoreCase) &&
                                     !string.Equals(column, "Reason", StringComparison.OrdinalIgnoreCase);
        }
        ApplySessionSorting();
    }

    private void ApplySessionSorting()
    {
        IEnumerable<SessionRowViewModel> ordered = (_sessionSortColumn, _sessionSortDescending) switch
        {
            ("App", false) => _rawSessions.OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase),
            ("App", true) => _rawSessions.OrderByDescending(s => s.DisplayName, StringComparer.OrdinalIgnoreCase),
            ("Active", false) => _rawSessions.OrderBy(s => s.ActiveSeconds),
            ("Active", true) => _rawSessions.OrderByDescending(s => s.ActiveSeconds),
            ("Idle", false) => _rawSessions.OrderBy(s => s.IdleSeconds),
            ("Idle", true) => _rawSessions.OrderByDescending(s => s.IdleSeconds),
            ("Reason", false) => _rawSessions.OrderBy(s => s.EndReasonText, StringComparer.OrdinalIgnoreCase),
            ("Reason", true) => _rawSessions.OrderByDescending(s => s.EndReasonText, StringComparer.OrdinalIgnoreCase),
            ("Time", false) => _rawSessions.OrderBy(s => s.StartUtc),
            _ => _rawSessions.OrderByDescending(s => s.StartUtc)
        };

        Sessions.Clear();
        foreach (var item in ordered)
            Sessions.Add(item);
        HasSessions = Sessions.Count > 0;
    }

    private void SetTrendChart(double[] values, string[] axisLabels, string[] tooltipLabels)
    {
        _lastTrendAxisLabels = axisLabels;
        var isDark = _themeService.CurrentTheme == AppThemeMode.Dark;

        TrendSeries =
        [
            new ColumnSeries<double>
            {
                Values = values,
                Name = "Active",
                Fill = new SolidColorPaint(isDark ? new SKColor(0xC4, 0xF0, 0x6A) : new SKColor(0x4D, 0x7C, 0x0F)),
                Rx = 3,
                Ry = 3,
                MaxBarWidth = values.Length <= 10 ? 28 : 16,
                AnimationsSpeed = TimeSpan.Zero,
                XToolTipLabelFormatter = p =>
                {
                    var idx = (int)Math.Round(p.Coordinate.SecondaryValue);
                    return idx >= 0 && idx < tooltipLabels.Length && !string.IsNullOrWhiteSpace(tooltipLabels[idx])
                        ? tooltipLabels[idx]
                        : string.Empty;
                },
                YToolTipLabelFormatter = p =>
                    DurationFormatter.FormatCompact((long)Math.Round(p.Coordinate.PrimaryValue * 60))
            }
        ];

        var labelPaint = new SolidColorPaint(isDark ? new SKColor(0xA3, 0xA3, 0xA3) : new SKColor(0x66, 0x66, 0x66));

        TrendXAxes =
        [
            new Axis
            {
                Labels = axisLabels,
                LabelsPaint = labelPaint,
                TextSize = 12,
                ForceStepToMin = true,
                MinStep = 1,
                SeparatorsPaint = null
            }
        ];
    }

    private void UpdateChartThemes()
    {
        var isDark = _themeService.CurrentTheme == AppThemeMode.Dark;
        var labelPaint = new SolidColorPaint(isDark ? new SKColor(0xA3, 0xA3, 0xA3) : new SKColor(0x66, 0x66, 0x66));
        var gridPaint = new SolidColorPaint(isDark ? new SKColor(0x24, 0x24, 0x24) : new SKColor(0xEA, 0xEA, 0xEA))
        {
            StrokeThickness = 1
        };

        TooltipBackgroundPaint = new SolidColorPaint(isDark ? new SKColor(0x20, 0x20, 0x20) : new SKColor(0xFF, 0xFF, 0xFF));
        TooltipTextPaint = new SolidColorPaint(isDark ? new SKColor(0xF5, 0xF5, 0xF5) : new SKColor(0x17, 0x17, 0x17));

        var barPaint = new SolidColorPaint(isDark ? new SKColor(0xC4, 0xF0, 0x6A) : new SKColor(0x4D, 0x7C, 0x0F));
        foreach (var series in TrendSeries)
        {
            if (series is ColumnSeries<double> col)
                col.Fill = barPaint;
        }

        foreach (var series in CategorySeries)
        {
            if (series is PieSeries<double> pie &&
                Enum.TryParse<AppCategory>(pie.Name, out var cat))
            {
                pie.Fill = new SolidColorPaint(GetCategoryColor(cat, isDark));
            }
        }

        if (_lastTrendAxisLabels.Length > 0)
        {
            TrendXAxes =
            [
                new Axis
                {
                    Labels = _lastTrendAxisLabels,
                    LabelsPaint = labelPaint,
                    TextSize = 12,
                    ForceStepToMin = true,
                    MinStep = 1,
                    SeparatorsPaint = null
                }
            ];
        }

        TrendYAxes =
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

    private async Task SelectPresetAsync(string preset)
    {
        _selectedPreset = preset;
        var today = DateTime.Today;
        _lastPresetAnchorDate = DateOnly.FromDateTime(today);

        switch (preset)
        {
            case "Today":
                FromDateTime = today;
                ToDateTime = today;
                IsCustomRange = false;
                break;
            case "7D":
                FromDateTime = today.AddDays(-6);
                ToDateTime = today;
                IsCustomRange = false;
                break;
            case "30D":
                FromDateTime = today.AddDays(-29);
                ToDateTime = today;
                IsCustomRange = false;
                break;
            case "Custom":
                IsCustomRange = true;
                break;
        }

        OnPropertyChanged(nameof(IsTodayPreset));
        OnPropertyChanged(nameof(Is7DaysPreset));
        OnPropertyChanged(nameof(Is30DaysPreset));
        OnPropertyChanged(nameof(IsCustomPreset));

        await RefreshAsync();
    }

    private Task ApplyCustomRangeAsync()
    {
        _selectedPreset = "Custom";
        IsCustomRange = true;
        OnPropertyChanged(nameof(IsTodayPreset));
        OnPropertyChanged(nameof(Is7DaysPreset));
        OnPropertyChanged(nameof(Is30DaysPreset));
        OnPropertyChanged(nameof(IsCustomPreset));
        return RefreshAsync();
    }

    private async Task ExportCsvAsync()
    {
        try
        {
            if (_currentReport is null)
                await RefreshAsync();

            if (_currentReport is null)
                return;

            var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            var path = Path.Combine(docs, $"{BrandInfo.ProductName}-Report-{_currentReport.FromDate:yyyyMMdd}-{_currentReport.ToDate:yyyyMMdd}.csv");
            await ReportExporter.ExportCsvAsync(_currentReport, path);
            ExportStatusMessage = $"CSV report saved to {path}";
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Analytics", "ExportCsv", "Failed exporting CSV report.", ex);
            ExportStatusMessage = "CSV export failed. Check file permissions or close the open report file.";
        }
    }

    private async Task ExportPdfAsync()
    {
        try
        {
            if (_currentReport is null)
                await RefreshAsync();

            if (_currentReport is null)
                return;

            var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            var path = Path.Combine(docs, $"{BrandInfo.ProductName}-Report-{_currentReport.FromDate:yyyyMMdd}-{_currentReport.ToDate:yyyyMMdd}.pdf");
            var reportSnapshot = _currentReport;
            await Task.Run(() => ReportExporter.ExportPdf(reportSnapshot, path));
            ExportStatusMessage = $"PDF report saved to {path}";
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Analytics", "ExportPdf", "Failed exporting PDF report.", ex);
            ExportStatusMessage = "PDF export failed. Check file permissions or close the open report file.";
        }
    }

    private static SKColor GetCategoryColor(AppCategory category, bool isDark) => category switch
    {
        AppCategory.Productive => isDark ? new SKColor(0xC4, 0xF0, 0x6A) : new SKColor(0x4D, 0x7C, 0x0F),
        AppCategory.Entertainment => isDark ? new SKColor(0xA3, 0xA3, 0xA3) : new SKColor(0x73, 0x73, 0x73),
        AppCategory.Social => isDark ? new SKColor(0xD5, 0xA4, 0x5C) : new SKColor(0x9A, 0x63, 0x15),
        AppCategory.Communication => isDark ? new SKColor(0x8B, 0x9B, 0xC7) : new SKColor(0x4A, 0x5D, 0x8F),
        AppCategory.Education => isDark ? new SKColor(0x78, 0xB9, 0x87) : new SKColor(0x2F, 0x7A, 0x47),
        AppCategory.Gaming => isDark ? new SKColor(0xD5, 0x8B, 0x78) : new SKColor(0xA8, 0x44, 0x32),
        _ => isDark ? new SKColor(0x5C, 0x5C, 0x60) : new SKColor(0xB3, 0xB3, 0xB8)
    };

    public void Dispose()
    {
        _themeService.ThemeChanged -= _themeChangedHandler;
    }
}
