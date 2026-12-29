using System.Collections.ObjectModel;
using System.Globalization;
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

public sealed record RoutineHourOption(string Label, int Hour);

public sealed class AchievementRowViewModel
{
    public string Title { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string ProgressText { get; init; } = string.Empty;
    public double ProgressRatio { get; init; }
    public bool IsUnlocked { get; init; }
    public string StatusBadge => IsUnlocked ? "Unlocked" : "In Progress";
}

public sealed class InsightsViewModel : ObservableObject, IDisposable
{
    private readonly IUsageTracker _tracker;
    private readonly ISettingsService _settingsService;
    private readonly InsightsHubOrchestrator _orchestrator;
    private readonly ThemeService _themeService;
    private readonly EventHandler<AppThemeMode> _themeChangedHandler;

    private bool _isLoading;
    private bool _isPageLoading = true;
    private bool _hasLoadedOnce;
    private bool _hasError;
    private string _errorMessage = string.Empty;
    private bool _hasInsights;
    private int _todayScore;
    private string _scoreDeltaText = "First day scored";
    private string _weeklyAvgText = "—";
    private string _scoreExplanation = "Collecting today's wellbeing breakdown...";
    private int _goalPts;
    private int _prodPts;
    private int _focusPts;
    private int _breakPts;
    private int _routinePts;

    private bool _hasPredictionData;
    private string _predictionStatusMessage = string.Empty;
    private string _expectedDailyText = "—";
    private string _expectedWeeklyText = "—";
    private string _exceedProbText = "—";
    private string _trendDirectionText = "Steady";

    private int _bedtimeHour = 23;
    private int _wakeUpHour = 7;
    private bool _bedtimeRemindersEnabled = true;
    private string _todayLateNightText = "0m";
    private string _weekLateNightText = "0m";
    private string _routineConsistencyText = "100%";
    private string _routineNote = string.Empty;

    private bool _gamificationEnabled = true;
    private string _challengeTitle = "Weekly Focus Habit";
    private string _challengeProgressText = "0 / 3";
    private double _challengePercent;
    private string _focusStreakText = "0 days";

    private string[] _lastTrendLabels = [];
    private ISeries[] _trendSeries = [];
    private Axis[] _trendXAxes = [];
    private Axis[] _trendYAxes = [];
    private SolidColorPaint _tooltipBgPaint = new(new SKColor(0x20, 0x20, 0x20));
    private SolidColorPaint _tooltipTextPaint = new(new SKColor(0xF5, 0xF5, 0xF5));

    public InsightsViewModel(
        IUsageTracker tracker,
        ISettingsService settingsService,
        InsightsHubOrchestrator orchestrator,
        ThemeService themeService)
    {
        _tracker = tracker;
        _settingsService = settingsService;
        _orchestrator = orchestrator;
        _themeService = themeService;

        _themeChangedHandler = (_, _) => RebuildAxes(_lastTrendLabels);
        _themeService.ThemeChanged += _themeChangedHandler;

        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        RebuildAxes([]);
    }

    public ObservableCollection<SmartInsightItem> SmartInsights { get; } = [];
    public ObservableCollection<AchievementRowViewModel> Achievements { get; } = [];

    public IReadOnlyList<RoutineHourOption> BedtimeHours { get; } =
    [
        new("9:00 PM (21:00)", 21),
        new("10:00 PM (22:00)", 22),
        new("11:00 PM (23:00)", 23),
        new("12:00 AM (00:00)", 0),
        new("1:00 AM (01:00)", 1)
    ];

    public IReadOnlyList<RoutineHourOption> WakeUpHours { get; } =
    [
        new("5:00 AM (05:00)", 5),
        new("6:00 AM (06:00)", 6),
        new("7:00 AM (07:00)", 7),
        new("8:00 AM (08:00)", 8),
        new("9:00 AM (09:00)", 9),
        new("10:00 AM (10:00)", 10)
    ];

    public AsyncRelayCommand RefreshCommand { get; }

    public int TodayScore { get => _todayScore; private set => SetProperty(ref _todayScore, value); }
    public string ScoreDeltaText { get => _scoreDeltaText; private set => SetProperty(ref _scoreDeltaText, value); }
    public string WeeklyAvgText { get => _weeklyAvgText; private set => SetProperty(ref _weeklyAvgText, value); }
    public string ScoreExplanation { get => _scoreExplanation; private set => SetProperty(ref _scoreExplanation, value); }
    public int GoalPts { get => _goalPts; private set => SetProperty(ref _goalPts, value); }
    public int ProdPts { get => _prodPts; private set => SetProperty(ref _prodPts, value); }
    public int FocusPts { get => _focusPts; private set => SetProperty(ref _focusPts, value); }
    public int BreakPts { get => _breakPts; private set => SetProperty(ref _breakPts, value); }
    public int RoutinePts { get => _routinePts; private set => SetProperty(ref _routinePts, value); }

    public bool HasPredictionData { get => _hasPredictionData; private set => SetProperty(ref _hasPredictionData, value); }
    public string PredictionStatusMessage { get => _predictionStatusMessage; private set => SetProperty(ref _predictionStatusMessage, value); }
    public string ExpectedDailyText { get => _expectedDailyText; private set => SetProperty(ref _expectedDailyText, value); }
    public string ExpectedWeeklyText { get => _expectedWeeklyText; private set => SetProperty(ref _expectedWeeklyText, value); }
    public string ExceedProbText { get => _exceedProbText; private set => SetProperty(ref _exceedProbText, value); }
    public string TrendDirectionText { get => _trendDirectionText; private set => SetProperty(ref _trendDirectionText, value); }

    public RoutineHourOption SelectedBedtimeOption
    {
        get => BedtimeHours.FirstOrDefault(h => h.Hour == _bedtimeHour) ?? BedtimeHours[2];
        set
        {
            if (value is not null && _bedtimeHour != value.Hour)
            {
                _bedtimeHour = value.Hour;
                OnPropertyChanged();
                if (!_isLoading) _ = SaveRoutineAndRefreshAsync();
            }
        }
    }

    public RoutineHourOption SelectedWakeUpOption
    {
        get => WakeUpHours.FirstOrDefault(h => h.Hour == _wakeUpHour) ?? WakeUpHours[2];
        set
        {
            if (value is not null && _wakeUpHour != value.Hour)
            {
                _wakeUpHour = value.Hour;
                OnPropertyChanged();
                if (!_isLoading) _ = SaveRoutineAndRefreshAsync();
            }
        }
    }

    public bool BedtimeRemindersEnabled
    {
        get => _bedtimeRemindersEnabled;
        set
        {
            if (SetProperty(ref _bedtimeRemindersEnabled, value) && !_isLoading)
                _ = SaveRoutineAndRefreshAsync();
        }
    }

    public string TodayLateNightText { get => _todayLateNightText; private set => SetProperty(ref _todayLateNightText, value); }
    public string WeekLateNightText { get => _weekLateNightText; private set => SetProperty(ref _weekLateNightText, value); }
    public string RoutineConsistencyText { get => _routineConsistencyText; private set => SetProperty(ref _routineConsistencyText, value); }
    public string RoutineNote { get => _routineNote; private set => SetProperty(ref _routineNote, value); }

    public bool GamificationEnabled
    {
        get => _gamificationEnabled;
        set
        {
            if (SetProperty(ref _gamificationEnabled, value) && !_isLoading)
                _ = SaveRoutineAndRefreshAsync();
        }
    }

    public string ChallengeTitle { get => _challengeTitle; private set => SetProperty(ref _challengeTitle, value); }
    public string ChallengeProgressText { get => _challengeProgressText; private set => SetProperty(ref _challengeProgressText, value); }
    public double ChallengePercent { get => _challengePercent; private set => SetProperty(ref _challengePercent, value); }
    public string FocusStreakText { get => _focusStreakText; private set => SetProperty(ref _focusStreakText, value); }
    public bool IsPageLoading { get => _isPageLoading; private set => SetProperty(ref _isPageLoading, value); }
    public bool HasError { get => _hasError; private set => SetProperty(ref _hasError, value); }
    public string ErrorMessage { get => _errorMessage; private set => SetProperty(ref _errorMessage, value); }
    public bool HasInsights { get => _hasInsights; private set => SetProperty(ref _hasInsights, value); }

    public ISeries[] TrendSeries { get => _trendSeries; private set => SetProperty(ref _trendSeries, value); }
    public Axis[] TrendXAxes { get => _trendXAxes; private set => SetProperty(ref _trendXAxes, value); }
    public Axis[] TrendYAxes { get => _trendYAxes; private set => SetProperty(ref _trendYAxes, value); }
    public SolidColorPaint TooltipBackgroundPaint { get => _tooltipBgPaint; private set => SetProperty(ref _tooltipBgPaint, value); }
    public SolidColorPaint TooltipTextPaint { get => _tooltipTextPaint; private set => SetProperty(ref _tooltipTextPaint, value); }

    public async Task RefreshAsync()
    {
        if (!_hasLoadedOnce)
            IsPageLoading = true;

        _isLoading = true;
        try
        {
            HasError = false;
            ErrorMessage = string.Empty;
            var settings = await _settingsService.GetCurrentAsync();
            _bedtimeHour = settings.BedtimeHour;
            _wakeUpHour = settings.WakeUpHour;
            _bedtimeRemindersEnabled = settings.BedtimeRemindersEnabled;
            _gamificationEnabled = settings.GamificationEnabled;
            OnPropertyChanged(nameof(SelectedBedtimeOption));
            OnPropertyChanged(nameof(SelectedWakeUpOption));
            OnPropertyChanged(nameof(BedtimeRemindersEnabled));
            OnPropertyChanged(nameof(GamificationEnabled));
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Insights", "RefreshSettings", "Failed reading routine settings.", ex);
        }
        finally
        {
            _isLoading = false;
        }

        try
        {
            await _tracker.FlushPendingAsync();
            var today = DateOnly.FromDateTime(DateTime.Now);
            var snapshot = await _tracker.GetDashboardSnapshotAsync(today);
            var hub = await _orchestrator.BuildHubReportAsync(today, snapshot);

        // Score
        var score = hub.Wellbeing.Today;
        TodayScore = score.Score;
        GoalPts = score.GoalAdherencePoints;
        ProdPts = score.ProductivityPoints;
        FocusPts = score.FocusPoints;
        BreakPts = score.BreakPoints;
        RoutinePts = score.RoutinePoints;
        ScoreExplanation = string.IsNullOrWhiteSpace(score.Explanation)
            ? "Transparent score calculated from your daily habits."
            : score.Explanation;

        WeeklyAvgText = $"{hub.Wellbeing.WeeklyAverageScore:0.#} / 100";
        if (hub.Wellbeing.ScoreDelta.HasValue)
        {
            var d = hub.Wellbeing.ScoreDelta.Value;
            ScoreDeltaText = d == 0 ? "Same as yesterday" : $"{(d > 0 ? "+" : "")}{d} vs yesterday";
        }
        else
        {
            ScoreDeltaText = "First scored day";
        }

        // Monthly Score Trend Chart
        var trendRecords = hub.Wellbeing.MonthlyTrend;
        var vals = trendRecords.Select(r => new ObservableValue(r.Score)).ToArray();
        var labels = trendRecords.Select(r =>
            DateOnly.TryParseExact(r.LocalDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
                ? dt.ToString("MMM d")
                : r.LocalDate).ToArray();
        _lastTrendLabels = labels;
        var isDark = _themeService.CurrentTheme == AppThemeMode.Dark;
        var lineStroke = isDark ? new SKColor(0xC4, 0xF0, 0x6A) : new SKColor(0x4D, 0x7C, 0x0F);
        var lineArea = isDark ? new SKColor(0xC4, 0xF0, 0x6A, 30) : new SKColor(0x4D, 0x7C, 0x0F, 22);
        var pointFill = isDark ? new SKColor(0x17, 0x17, 0x17) : new SKColor(0xFF, 0xFF, 0xFF);

        TrendSeries =
        [
            new LineSeries<ObservableValue>
            {
                Values = vals,
                Name = "Score",
                Stroke = new SolidColorPaint(lineStroke, 2f),
                Fill = new SolidColorPaint(lineArea),
                GeometrySize = 5,
                GeometryFill = new SolidColorPaint(pointFill),
                GeometryStroke = new SolidColorPaint(lineStroke, 1.8f),
                AnimationsSpeed = TimeSpan.Zero,
                YToolTipLabelFormatter = p => $"{p.Coordinate.PrimaryValue:0} / 100"
            }
        ];
        RebuildAxes(labels);

        // Predictions
        HasPredictionData = hub.Prediction.HasSufficientData;
        PredictionStatusMessage = hub.Prediction.StatusMessage;
        ExpectedDailyText = DurationFormatter.FormatCompact(hub.Prediction.ExpectedDailyActiveSeconds);
        ExpectedWeeklyText = DurationFormatter.FormatCompact(hub.Prediction.ExpectedWeeklyActiveSeconds);
        ExceedProbText = $"{hub.Prediction.ExceedDailyGoalProbabilityPercent}%";
        TrendDirectionText = hub.Prediction.UsageTrendDirection;

        // Insights
        SmartInsights.Clear();
        foreach (var item in hub.Insights)
            SmartInsights.Add(item);
        HasInsights = SmartInsights.Count > 0;

        // Routine
        TodayLateNightText = DurationFormatter.FormatCompact(hub.Routine.TodayLateNightSeconds);
        WeekLateNightText = DurationFormatter.FormatCompact(hub.Routine.ThisWeekLateNightSeconds);
        RoutineConsistencyText = $"{hub.Routine.ConsistencyPercent:0}%";
        RoutineNote = hub.Routine.SummaryNote;

        // Gamification
        FocusStreakText = hub.FocusStreakDays == 1 ? "1 day" : $"{hub.FocusStreakDays} days";
        if (hub.WeeklyChallenge is not null)
        {
            ChallengeTitle = hub.WeeklyChallenge.Title;
            ChallengeProgressText = $"{hub.WeeklyChallenge.Current} / {hub.WeeklyChallenge.Target} sessions";
            ChallengePercent = hub.WeeklyChallenge.Ratio * 100.0;
        }

        Achievements.Clear();
        foreach (var a in hub.Achievements)
        {
            Achievements.Add(new AchievementRowViewModel
            {
                Title = a.Title,
                Description = a.Description,
                ProgressText = $"{a.ProgressCurrent} / {a.ProgressTarget}",
                ProgressRatio = a.ProgressTarget > 0 ? Math.Clamp((double)a.ProgressCurrent / a.ProgressTarget * 100.0, 0, 100) : 0,
                IsUnlocked = a.IsUnlocked
            });
        }
        _hasLoadedOnce = true;
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Insights", "Refresh", "Failed loading wellbeing insights.", ex);
            HasError = true;
            ErrorMessage = "Unable to load insights and wellbeing data. Please try again.";
        }
        finally
        {
            IsPageLoading = false;
        }
    }

    private async Task SaveRoutineAndRefreshAsync()
    {
        await _settingsService.UpdateAsync(settings =>
        {
            settings.BedtimeHour = _bedtimeHour;
            settings.BedtimeMinute = 0;
            settings.WakeUpHour = _wakeUpHour;
            settings.WakeUpMinute = 0;
            settings.BedtimeRemindersEnabled = _bedtimeRemindersEnabled;
            settings.GamificationEnabled = _gamificationEnabled;
        });
        await RefreshAsync();
    }

    private void RebuildAxes(string[] labels)
    {
        var isDark = _themeService.CurrentTheme == AppThemeMode.Dark;
        var labelPaint = new SolidColorPaint(isDark ? new SKColor(0xA3, 0xA3, 0xA3) : new SKColor(0x66, 0x66, 0x66));
        var gridPaint = new SolidColorPaint(isDark ? new SKColor(0x24, 0x24, 0x24) : new SKColor(0xEA, 0xEA, 0xEA))
        {
            StrokeThickness = 1
        };

        var lineStroke = isDark ? new SKColor(0xC4, 0xF0, 0x6A) : new SKColor(0x4D, 0x7C, 0x0F);
        var lineArea = isDark ? new SKColor(0xC4, 0xF0, 0x6A, 30) : new SKColor(0x4D, 0x7C, 0x0F, 22);
        var pointFill = isDark ? new SKColor(0x17, 0x17, 0x17) : new SKColor(0xFF, 0xFF, 0xFF);
        foreach (var series in TrendSeries)
        {
            if (series is LineSeries<ObservableValue> line)
            {
                line.Stroke = new SolidColorPaint(lineStroke, 2f);
                line.Fill = new SolidColorPaint(lineArea);
                line.GeometryFill = new SolidColorPaint(pointFill);
                line.GeometryStroke = new SolidColorPaint(lineStroke, 1.8f);
            }
        }

        TooltipBackgroundPaint = new SolidColorPaint(isDark ? new SKColor(0x20, 0x20, 0x20) : new SKColor(0xFF, 0xFF, 0xFF));
        TooltipTextPaint = new SolidColorPaint(isDark ? new SKColor(0xF5, 0xF5, 0xF5) : new SKColor(0x17, 0x17, 0x17));

        var axisLabels = new string[labels.Length];
        if (labels.Length <= 8)
        {
            Array.Copy(labels, axisLabels, labels.Length);
        }
        else
        {
            var step = Math.Max(1, labels.Length / 5);
            var lastIdx = -100;
            for (var i = 0; i < labels.Length; i++)
            {
                var isLast = i == labels.Length - 1;
                if ((i % step == 0 && (!isLast || i - lastIdx >= Math.Max(2, step))) || (isLast && i - lastIdx >= 2))
                {
                    axisLabels[i] = labels[i];
                    lastIdx = i;
                }
                else
                {
                    axisLabels[i] = string.Empty;
                }
            }
        }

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

        TrendYAxes =
        [
            new Axis
            {
                MinLimit = 0,
                MaxLimit = 100,
                LabelsPaint = labelPaint,
                TextSize = 12,
                SeparatorsPaint = gridPaint
            }
        ];
    }

    public void Dispose()
    {
        _themeService.ThemeChanged -= _themeChangedHandler;
    }
}
