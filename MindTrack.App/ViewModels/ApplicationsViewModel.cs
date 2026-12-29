using System.Collections.ObjectModel;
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

public sealed class ApplicationListItemViewModel : ObservableObject
{
    private AppCategory _category;
    private bool _isExcluded;
    private readonly Func<long, AppCategory, Task> _onCategoryChanged;
    private readonly Func<long, bool, Task> _onExclusionChanged;

    public ApplicationListItemViewModel(
        AppRecord record,
        long todaySeconds,
        long weekSeconds,
        long monthSeconds,
        int todaySessions,
        int monthLaunches,
        int longestSessionSeconds,
        int activeDaysInMonth,
        ImageSource? icon,
        Func<long, AppCategory, Task> onCategoryChanged,
        Func<long, bool, Task> onExclusionChanged)
    {
        Record = record;
        AppId = record.Id;
        DisplayName = record.DisplayName;
        ExecutableName = record.ExecutableName;
        ExecutablePath = record.ExecutablePath;
        TodaySeconds = todaySeconds;
        WeekSeconds = weekSeconds;
        MonthSeconds = monthSeconds;
        SessionCount = todaySessions;
        MonthLaunches = monthLaunches;
        LongestSessionSeconds = longestSessionSeconds;
        DailyAverageSeconds = activeDaysInMonth > 0 ? monthSeconds / activeDaysInMonth : 0;
        Icon = icon;
        _category = record.Category;
        _isExcluded = record.IsExcluded;
        _onCategoryChanged = onCategoryChanged;
        _onExclusionChanged = onExclusionChanged;
    }

    public AppRecord Record { get; }
    public long AppId { get; }
    public string DisplayName { get; }
    public string ExecutableName { get; }
    public string? ExecutablePath { get; }
    public ImageSource? Icon { get; }
    public string Initial => string.IsNullOrWhiteSpace(DisplayName) ? "?" : DisplayName[..1].ToUpperInvariant();
    public long TodaySeconds { get; }
    public long WeekSeconds { get; }
    public long MonthSeconds { get; }
    public long DailyAverageSeconds { get; }
    public int SessionCount { get; }
    public int MonthLaunches { get; }
    public int LongestSessionSeconds { get; }

    public string TodayText => DurationFormatter.FormatCompact(TodaySeconds);
    public string WeekText => DurationFormatter.FormatCompact(WeekSeconds);
    public string MonthText => DurationFormatter.FormatCompact(MonthSeconds);
    public string DailyAverageText => DurationFormatter.FormatCompact(DailyAverageSeconds);
    public string AvgSessionText => SessionCount > 0
        ? DurationFormatter.FormatCompact(TodaySeconds / SessionCount)
        : (MonthLaunches > 0 ? DurationFormatter.FormatCompact(MonthSeconds / MonthLaunches) : "0m");
    public string LongestSessionText => DurationFormatter.FormatCompact(LongestSessionSeconds);

    public AppCategory Category
    {
        get => _category;
        set
        {
            if (SetProperty(ref _category, value))
            {
                Record.Category = value;
                _ = _onCategoryChanged(AppId, value);
            }
        }
    }

    public bool IsExcluded
    {
        get => _isExcluded;
        set
        {
            if (SetProperty(ref _isExcluded, value))
            {
                Record.IsExcluded = value;
                _ = _onExclusionChanged(AppId, value);
            }
        }
    }
}

public sealed class ApplicationsViewModel : ObservableObject, IDisposable
{
    private readonly IUsageRepository _usageRepository;
    private readonly IUsageTracker _tracker;
    private readonly UsageAnalyticsService _analyticsService;
    private readonly AppIconService _iconService;
    private readonly ThemeService _themeService;
    private readonly EventHandler<AppThemeMode> _themeChangedHandler;

    private readonly List<ApplicationListItemViewModel> _allItems = [];
    private CancellationTokenSource? _detailCts;
    private string _searchText = string.Empty;
    private string _selectedCategoryFilter = "All";
    private string _selectedSortOrder = "Today";
    private ApplicationListItemViewModel? _selectedApp;
    private bool _hasApps;
    private bool _hasDetailHistory;
    private bool _isLoading = true;
    private bool _hasLoadedOnce;
    private bool _hasError;
    private string _errorMessage = string.Empty;

    private readonly ObservableValue[] _detailValues;
    private string[] _detailLabels = [];
    private ISeries[] _detailSeries;
    private Axis[] _detailXAxes = [];
    private Axis[] _detailYAxes = [];
    private SolidColorPaint _tooltipBgPaint = new(new SKColor(0x1C, 0x1C, 0x1E));
    private SolidColorPaint _tooltipTextPaint = new(new SKColor(0xF5, 0xF5, 0xF5));

    public ApplicationsViewModel(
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

        _detailValues = Enumerable.Range(0, 14).Select(_ => new ObservableValue(0)).ToArray();
        _detailLabels = new string[14];
        _detailSeries =
        [
            new ColumnSeries<ObservableValue>
            {
                Values = _detailValues,
                Name = "Active",
                Fill = new SolidColorPaint(new SKColor(0xC4, 0xF0, 0x6A)),
                Rx = 3,
                Ry = 3,
                MaxBarWidth = 14,
                AnimationsSpeed = TimeSpan.Zero,
                XToolTipLabelFormatter = point =>
                {
                    var idx = (int)Math.Round(point.Coordinate.SecondaryValue);
                    return idx >= 0 && idx < _detailLabels.Length && !string.IsNullOrWhiteSpace(_detailLabels[idx])
                        ? _detailLabels[idx]
                        : string.Empty;
                },
                YToolTipLabelFormatter = point =>
                    DurationFormatter.FormatCompact((long)Math.Round(point.Coordinate.PrimaryValue * 60))
            }
        ];

        _themeChangedHandler = (_, _) => RebuildDetailAxes();
        _themeService.ThemeChanged += _themeChangedHandler;
        RebuildDetailAxes();

        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        SortByColumnCommand = new RelayCommand(param =>
        {
            if (param is string sortKey)
                SelectedSortOrder = sortKey;
        });
    }

    public ObservableCollection<ApplicationListItemViewModel> FilteredApplications { get; } = [];
    public IReadOnlyList<AppCategory> AvailableCategories { get; } = Enum.GetValues<AppCategory>();
    public IReadOnlyList<string> CategoryFilters { get; } =
    [
        "All",
        "Productive",
        "Entertainment",
        "Social",
        "Gaming",
        "Education",
        "Communication",
        "Neutral"
    ];

    public IReadOnlyList<string> SortOptions { get; } =
    [
        "Today",
        "7 Days",
        "30 Days",
        "Name"
    ];

    public AsyncRelayCommand RefreshCommand { get; }
    public RelayCommand SortByColumnCommand { get; }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
                ApplyFiltersAndSort();
        }
    }

    public string SelectedCategoryFilter
    {
        get => _selectedCategoryFilter;
        set
        {
            if (SetProperty(ref _selectedCategoryFilter, value))
                ApplyFiltersAndSort();
        }
    }

    public string SelectedSortOrder
    {
        get => _selectedSortOrder;
        set
        {
            if (SetProperty(ref _selectedSortOrder, value))
                ApplyFiltersAndSort();
        }
    }

    public ApplicationListItemViewModel? SelectedApp
    {
        get => _selectedApp;
        set
        {
            if (SetProperty(ref _selectedApp, value))
                _ = LoadSelectedAppDetailHistoryAsync(value);
        }
    }

    public bool HasApps { get => _hasApps; private set => SetProperty(ref _hasApps, value); }
    public bool HasDetailHistory { get => _hasDetailHistory; private set => SetProperty(ref _hasDetailHistory, value); }
    public bool IsLoading { get => _isLoading; private set => SetProperty(ref _isLoading, value); }
    public bool HasError { get => _hasError; private set => SetProperty(ref _hasError, value); }
    public string ErrorMessage { get => _errorMessage; private set => SetProperty(ref _errorMessage, value); }

    public ISeries[] DetailSeries => _detailSeries;
    public Axis[] DetailXAxes { get => _detailXAxes; private set => SetProperty(ref _detailXAxes, value); }
    public Axis[] DetailYAxes { get => _detailYAxes; private set => SetProperty(ref _detailYAxes, value); }
    public SolidColorPaint TooltipBackgroundPaint { get => _tooltipBgPaint; private set => SetProperty(ref _tooltipBgPaint, value); }
    public SolidColorPaint TooltipTextPaint { get => _tooltipTextPaint; private set => SetProperty(ref _tooltipTextPaint, value); }

    public async Task RefreshAsync()
    {
        if (!_hasLoadedOnce)
            IsLoading = true;

        try
        {
            HasError = false;
            ErrorMessage = string.Empty;

            await _tracker.FlushPendingAsync();

        var today = DateOnly.FromDateTime(DateTime.Now);
        var weekStart = today.AddDays(-6);
        var monthStart = today.AddDays(-29);
        var weekStartStr = weekStart.ToString("yyyy-MM-dd");

        var apps = await _usageRepository.GetAllApplicationsAsync();
        var todayRows = await _usageRepository.GetDailyUsageAsync(today);
        var monthRows = await _usageRepository.GetUsageRangeAsync(monthStart, today);

        var todayByApp = todayRows.ToDictionary(r => r.AppId);
        var monthByApp = monthRows.GroupBy(r => r.AppId).ToDictionary(
            g => g.Key,
            g => new
            {
                MonthSeconds = g.Sum(x => x.TotalActiveSeconds),
                WeekSeconds = g.Where(x => string.CompareOrdinal(x.LocalDate, weekStartStr) >= 0).Sum(x => x.TotalActiveSeconds),
                Launches = g.Sum(x => x.SessionCount),
                Longest = g.Max(x => x.LongestSessionSeconds),
                ActiveDays = g.Count(x => x.TotalActiveSeconds > 0)
            });

        var selectedId = SelectedApp?.AppId;
        _allItems.Clear();

        foreach (var app in apps)
        {
            todayByApp.TryGetValue(app.Id, out var t);
            monthByApp.TryGetValue(app.Id, out var m);

            var longest = Math.Max(t?.LongestSessionSeconds ?? 0, m?.Longest ?? 0);

            _allItems.Add(new ApplicationListItemViewModel(
                app,
                t?.TotalActiveSeconds ?? 0,
                m?.WeekSeconds ?? 0,
                m?.MonthSeconds ?? 0,
                t?.SessionCount ?? 0,
                m?.Launches ?? 0,
                longest,
                m?.ActiveDays ?? 0,
                _iconService.GetIcon(app.ExecutablePath),
                UpdateCategoryAsync,
                UpdateExclusionAsync));
        }

        ApplyFiltersAndSort();

        if (selectedId.HasValue)
        {
            SelectedApp = FilteredApplications.FirstOrDefault(x => x.AppId == selectedId.Value);
        }
        SelectedApp ??= FilteredApplications.FirstOrDefault();
        _hasLoadedOnce = true;
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Applications", "Refresh", "Failed loading applications.", ex);
            HasError = true;
            ErrorMessage = "Unable to load applications. Please try again.";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void ApplyFiltersAndSort()
    {
        var query = SearchText.Trim();
        var catFilter = SelectedCategoryFilter;

        var matched = _allItems.Where(item =>
        {
            if (!string.IsNullOrEmpty(query) &&
                !item.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.ExecutableName.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.Equals(catFilter, "All", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(item.Category.ToString(), catFilter, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        });

        IEnumerable<ApplicationListItemViewModel> sorted = SelectedSortOrder switch
        {
            "7 Days" => matched.OrderByDescending(x => x.WeekSeconds).ThenByDescending(x => x.TodaySeconds),
            "30 Days" => matched.OrderByDescending(x => x.MonthSeconds).ThenByDescending(x => x.WeekSeconds),
            "Name" => matched.OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase),
            _ => matched.OrderByDescending(x => x.TodaySeconds).ThenByDescending(x => x.WeekSeconds)
        };

        FilteredApplications.Clear();
        foreach (var item in sorted)
        {
            FilteredApplications.Add(item);
        }

        HasApps = FilteredApplications.Count > 0;
    }

    private async Task LoadSelectedAppDetailHistoryAsync(ApplicationListItemViewModel? item)
    {
        var previousCts = _detailCts;
        _detailCts = new CancellationTokenSource();
        var ct = _detailCts.Token;
        previousCts?.Cancel();
        previousCts?.Dispose();

        if (item is null)
        {
            HasDetailHistory = false;
            return;
        }

        try
        {
            var today = DateOnly.FromDateTime(DateTime.Now);
            var history = await _analyticsService.BuildApplicationHistoryAsync(item.Record, today, historyDays: 14, ct);
            if (ct.IsCancellationRequested || SelectedApp?.AppId != item.AppId)
                return;

            var anyPositive = false;
            for (var i = 0; i < 14 && i < history.DailyHistory.Count; i++)
            {
                var pt = history.DailyHistory[i];
                _detailLabels[i] = pt.ShortDateLabel;
                _detailValues[i].Value = pt.ActiveMinutes;
                if (pt.ActiveSeconds > 0) anyPositive = true;
            }

            HasDetailHistory = anyPositive;
            RebuildDetailAxes();
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer app selection or view disposal.
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Applications", "DetailHistory", "Failed loading application detail history.", ex);
            HasDetailHistory = false;
        }
    }

    private void RebuildDetailAxes()
    {
        var isDark = _themeService.CurrentTheme == AppThemeMode.Dark;
        var labelPaint = new SolidColorPaint(isDark ? new SKColor(0xA3, 0xA3, 0xA3) : new SKColor(0x66, 0x66, 0x66));
        var gridPaint = new SolidColorPaint(isDark ? new SKColor(0x24, 0x24, 0x24) : new SKColor(0xEA, 0xEA, 0xEA))
        {
            StrokeThickness = 1
        };

        if (_detailSeries.Length > 0 && _detailSeries[0] is ColumnSeries<ObservableValue> detailCol)
            detailCol.Fill = new SolidColorPaint(isDark ? new SKColor(0xC4, 0xF0, 0x6A) : new SKColor(0x4D, 0x7C, 0x0F));

        TooltipBackgroundPaint = new SolidColorPaint(isDark ? new SKColor(0x20, 0x20, 0x20) : new SKColor(0xFF, 0xFF, 0xFF));
        TooltipTextPaint = new SolidColorPaint(isDark ? new SKColor(0xF5, 0xF5, 0xF5) : new SKColor(0x17, 0x17, 0x17));

        var axisLabels = _detailLabels
            .Select((lbl, idx) => idx == 0 || idx == 4 || idx == 9 || idx == _detailLabels.Length - 1 ? lbl : string.Empty)
            .ToArray();

        DetailXAxes =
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

        DetailYAxes =
        [
            new Axis
            {
                MinLimit = 0,
                LabelsPaint = labelPaint,
                TextSize = 12,
                Labeler = val => $"{val:0}m",
                SeparatorsPaint = gridPaint
            }
        ];
    }

    private async Task UpdateCategoryAsync(long appId, AppCategory category)
    {
        try
        {
            await _usageRepository.UpdateApplicationCategoryAsync(appId, category, userAssigned: true);
            _tracker.InvalidateAppCache();
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Applications", "UpdateCategory", "Failed updating application category.", ex);
            ErrorMessage = "Could not save application category change.";
        }
    }

    private async Task UpdateExclusionAsync(long appId, bool isExcluded)
    {
        try
        {
            await _usageRepository.UpdateApplicationExclusionAsync(appId, isExcluded);
            _tracker.InvalidateAppCache();
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Applications", "UpdateExclusion", "Failed updating application exclusion.", ex);
            ErrorMessage = "Could not save application exclusion setting.";
        }
    }

    public void Dispose()
    {
        _detailCts?.Cancel();
        _detailCts?.Dispose();
        _detailCts = null;
        _themeService.ThemeChanged -= _themeChangedHandler;
    }
}
