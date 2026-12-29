using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using MindTrack.App.Services;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;

namespace MindTrack.App.ViewModels;

public sealed class FocusBlockCandidateViewModel : ObservableObject
{
    private bool _isSelected;

    public string ExecutableName { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public ImageSource? Icon { get; init; }
    public string Initial => string.IsNullOrWhiteSpace(DisplayName) ? "?" : DisplayName[..1].ToUpperInvariant();

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class FocusHistoryRowViewModel
{
    public string DateText { get; init; } = string.Empty;
    public string Objective { get; init; } = string.Empty;
    public string DurationText { get; init; } = string.Empty;
    public string ModeText { get; init; } = string.Empty;
    public string StatusText { get; init; } = string.Empty;
    public int BlockedAttempts { get; init; }
}

public sealed class FocusViewModel : ObservableObject, IDisposable
{
    private readonly IFocusManager _focusManager;
    private readonly IFocusRepository _focusRepository;
    private readonly IUsageRepository _usageRepository;
    private readonly AppIconService _iconService;
    private readonly EventHandler<FocusRuntimeState> _stateChangedHandler;
    private readonly EventHandler<string> _distractionHandler;

    private int _selectedDurationMinutes = 25;
    private int _customDurationMinutes = 30;
    private bool _isCustomDuration;
    private int _selectedBreakMinutes = 5;
    private string _objectiveInput = "Deep Work";
    private bool _isStrictMode = true;
    private string _customExeInput = string.Empty;
    private string _blockedWebsitesInput = string.Empty;

    private bool _isSessionRunning;
    private bool _isPaused;
    private bool _isInPostFocusBreak;
    private string _countdownText = "25:00";
    private string _activeObjective = "Deep Work";
    private string _stateBadgeText = "STRICT SHIELD";
    private int _blockedAttempts;
    private string _lastDistractionAlert = string.Empty;
    private Geometry _progressRingGeometry = Geometry.Empty;

    private string _todaySessionsText = "0";
    private string _todayFocusedText = "0m";
    private string _streakText = "0 days";
    private bool _hasHistory;
    private bool _isLoading = true;
    private bool _hasLoadedOnce;
    private bool _hasError;
    private string _errorMessage = string.Empty;
    private bool _disposed;

    public FocusViewModel(
        IFocusManager focusManager,
        IFocusRepository focusRepository,
        IUsageRepository usageRepository,
        AppIconService iconService)
    {
        _focusManager = focusManager;
        _focusRepository = focusRepository;
        _usageRepository = usageRepository;
        _iconService = iconService;

        SelectDurationCommand = new RelayCommand(p =>
        {
            if (p is string s && int.TryParse(s, out var mins))
            {
                IsCustomDuration = false;
                SelectedDurationMinutes = mins;
            }
            else
            {
                IsCustomDuration = true;
                SelectedDurationMinutes = CustomDurationMinutes;
            }
        });

        SelectBreakCommand = new RelayCommand(p =>
        {
            if (p is string s && int.TryParse(s, out var mins))
                SelectedBreakMinutes = mins;
        });

        AddCustomExeCommand = new RelayCommand(AddCustomExecutable);
        StartFocusCommand = new AsyncRelayCommand(StartFocusAsync);
        PauseResumeCommand = new RelayCommand(() =>
        {
            if (_focusManager.CurrentState.IsPaused) _focusManager.ResumeFocus();
            else _focusManager.PauseFocus();
        });
        EndSessionCommand = new AsyncRelayCommand(async () =>
        {
            await _focusManager.StopFocusAsync(completed: false);
            await RefreshHistoryAndStatsAsync();
        });
        RetryCommand = new AsyncRelayCommand(LoadAsync);

        _stateChangedHandler = (_, state) =>
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (_disposed)
                    return;
                ApplyRuntimeState(state);
            });
        _distractionHandler = (_, msg) =>
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (_disposed)
                    return;
                LastDistractionAlert = msg;
            });

        _focusManager.StateChanged += _stateChangedHandler;
        _focusManager.DistractionDetected += _distractionHandler;

        ApplyRuntimeState(_focusManager.CurrentState);
    }

    public ObservableCollection<FocusBlockCandidateViewModel> BlockCandidates { get; } = [];
    public ObservableCollection<FocusHistoryRowViewModel> RecentSessions { get; } = [];

    public RelayCommand SelectDurationCommand { get; }
    public RelayCommand SelectBreakCommand { get; }
    public RelayCommand AddCustomExeCommand { get; }
    public AsyncRelayCommand StartFocusCommand { get; }
    public RelayCommand PauseResumeCommand { get; }
    public AsyncRelayCommand EndSessionCommand { get; }
    public AsyncRelayCommand RetryCommand { get; }

    public int SelectedDurationMinutes
    {
        get => _selectedDurationMinutes;
        set
        {
            if (SetProperty(ref _selectedDurationMinutes, Math.Clamp(value, 1, 240)))
            {
                OnPropertyChanged(nameof(IdleCountdownText));
                OnPropertyChanged(nameof(IsPreset15));
                OnPropertyChanged(nameof(IsPreset25));
                OnPropertyChanged(nameof(IsPreset45));
                OnPropertyChanged(nameof(IsPreset60));
            }
        }
    }

    public string IdleCountdownText => $"{SelectedDurationMinutes:D2}:00";

    public int CustomDurationMinutes
    {
        get => _customDurationMinutes;
        set
        {
            var clamped = Math.Clamp(value, 5, 240);
            if (SetProperty(ref _customDurationMinutes, clamped) && IsCustomDuration)
                SelectedDurationMinutes = clamped;
        }
    }

    public bool IsCustomDuration
    {
        get => _isCustomDuration;
        set
        {
            if (SetProperty(ref _isCustomDuration, value))
            {
                OnPropertyChanged(nameof(IsPreset15));
                OnPropertyChanged(nameof(IsPreset25));
                OnPropertyChanged(nameof(IsPreset45));
                OnPropertyChanged(nameof(IsPreset60));
            }
        }
    }

    public bool IsPreset15 => !IsCustomDuration && SelectedDurationMinutes == 15;
    public bool IsPreset25 => !IsCustomDuration && SelectedDurationMinutes == 25;
    public bool IsPreset45 => !IsCustomDuration && SelectedDurationMinutes == 45;
    public bool IsPreset60 => !IsCustomDuration && SelectedDurationMinutes == 60;

    public int SelectedBreakMinutes
    {
        get => _selectedBreakMinutes;
        set
        {
            if (SetProperty(ref _selectedBreakMinutes, value))
            {
                OnPropertyChanged(nameof(IsBreak0));
                OnPropertyChanged(nameof(IsBreak5));
                OnPropertyChanged(nameof(IsBreak10));
                OnPropertyChanged(nameof(IsBreak15));
            }
        }
    }

    public bool IsBreak0 => SelectedBreakMinutes == 0;
    public bool IsBreak5 => SelectedBreakMinutes == 5;
    public bool IsBreak10 => SelectedBreakMinutes == 10;
    public bool IsBreak15 => SelectedBreakMinutes == 15;

    public string ObjectiveInput { get => _objectiveInput; set => SetProperty(ref _objectiveInput, value); }
    public bool IsStrictMode { get => _isStrictMode; set => SetProperty(ref _isStrictMode, value); }
    public string CustomExeInput { get => _customExeInput; set => SetProperty(ref _customExeInput, value); }
    public string BlockedWebsitesInput { get => _blockedWebsitesInput; set => SetProperty(ref _blockedWebsitesInput, value); }

    public bool IsSessionRunning { get => _isSessionRunning; private set => SetProperty(ref _isSessionRunning, value); }
    public bool IsPaused
    {
        get => _isPaused;
        private set
        {
            if (SetProperty(ref _isPaused, value))
                OnPropertyChanged(nameof(PauseResumeLabel));
        }
    }
    public string PauseResumeLabel => IsPaused ? "Resume" : "Pause";
    public bool IsInPostFocusBreak { get => _isInPostFocusBreak; private set => SetProperty(ref _isInPostFocusBreak, value); }
    public string CountdownText { get => _countdownText; private set => SetProperty(ref _countdownText, value); }
    public string ActiveObjective { get => _activeObjective; private set => SetProperty(ref _activeObjective, value); }
    public string StateBadgeText { get => _stateBadgeText; private set => SetProperty(ref _stateBadgeText, value); }
    public int BlockedAttempts { get => _blockedAttempts; private set => SetProperty(ref _blockedAttempts, value); }
    public string LastDistractionAlert { get => _lastDistractionAlert; private set => SetProperty(ref _lastDistractionAlert, value); }
    public Geometry ProgressRingGeometry { get => _progressRingGeometry; private set => SetProperty(ref _progressRingGeometry, value); }

    public string TodaySessionsText { get => _todaySessionsText; private set => SetProperty(ref _todaySessionsText, value); }
    public string TodayFocusedText { get => _todayFocusedText; private set => SetProperty(ref _todayFocusedText, value); }
    public string StreakText { get => _streakText; private set => SetProperty(ref _streakText, value); }
    public bool HasHistory { get => _hasHistory; private set => SetProperty(ref _hasHistory, value); }
    public bool IsLoading { get => _isLoading; private set => SetProperty(ref _isLoading, value); }
    public bool HasError { get => _hasError; private set => SetProperty(ref _hasError, value); }
    public string ErrorMessage { get => _errorMessage; private set => SetProperty(ref _errorMessage, value); }

    public async Task LoadAsync()
    {
        if (!_hasLoadedOnce)
            IsLoading = true;

        try
        {
            HasError = false;
            ErrorMessage = string.Empty;

            var apps = await _usageRepository.GetAllApplicationsAsync();
            var existingSelected = BlockCandidates
                .Where(c => c.IsSelected)
                .Select(c => c.ExecutableName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (existingSelected.Count == 0)
            {
                // Pre-suggest distracting categories without forcing them unless user keeps them checked or picks apps.
                foreach (var app in apps.Where(a => a.Category is AppCategory.Gaming or AppCategory.Social or AppCategory.Entertainment))
                {
                    existingSelected.Add(app.ExecutableName);
                }
            }

            BlockCandidates.Clear();
            foreach (var app in apps.OrderBy(a => a.DisplayName))
            {
                BlockCandidates.Add(new FocusBlockCandidateViewModel
                {
                    ExecutableName = app.ExecutableName,
                    DisplayName = app.DisplayName,
                    Icon = _iconService.GetIcon(app.ExecutablePath),
                    IsSelected = existingSelected.Contains(app.ExecutableName)
                });
            }

            await RefreshHistoryAndStatsAsync();
            _hasLoadedOnce = true;
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Focus", "Load", "Failed loading focus mode data.", ex);
            HasError = true;
            ErrorMessage = "Unable to load focus settings and history. Please try again.";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task RefreshHistoryAndStatsAsync()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var todaySummary = await _usageRepository.GetFocusSummaryAsync(today);
        var streak = await _focusRepository.GetFocusStreakDaysAsync(today);
        var recent = await _focusRepository.GetRecentFocusSessionsAsync(15);

        TodaySessionsText = todaySummary.CompletedSessions.ToString();
        TodayFocusedText = DurationFormatter.FormatCompact(todaySummary.TotalFocusedSeconds);
        StreakText = streak == 1 ? "1 day" : $"{streak} days";

        RecentSessions.Clear();
        foreach (var s in recent)
        {
            RecentSessions.Add(new FocusHistoryRowViewModel
            {
                DateText = s.StartUtc.ToLocalTime().ToString("MMM d, HH:mm"),
                Objective = string.IsNullOrWhiteSpace(s.Objective) ? "Deep Focus" : s.Objective,
                DurationText = DurationFormatter.FormatCompact(s.CompletedSeconds),
                ModeText = s.Mode == FocusEnforcementMode.Strict ? "Strict" : "Flexible",
                StatusText = s.Status.ToString(),
                BlockedAttempts = s.BlockedAttempts
            });
        }
        HasHistory = RecentSessions.Count > 0;
    }

    private void AddCustomExecutable()
    {
        var raw = CustomExeInput.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(raw))
            return;

        if (!raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            raw += ".exe";

        var existing = BlockCandidates.FirstOrDefault(c => c.ExecutableName.Equals(raw, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            existing.IsSelected = true;
        }
        else
        {
            BlockCandidates.Insert(0, new FocusBlockCandidateViewModel
            {
                ExecutableName = raw,
                DisplayName = AppCategorizer.ResolveFriendlyName(raw),
                IsSelected = true
            });
        }

        CustomExeInput = string.Empty;
    }

    private async Task StartFocusAsync()
    {
        LastDistractionAlert = string.Empty;
        var blockedExes = BlockCandidates
            .Where(c => c.IsSelected)
            .Select(c => c.ExecutableName)
            .ToList();

        var blockedWebsites = BlockedWebsitesInput
            .Split([',', ';', '\n', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        var config = new FocusSessionConfig
        {
            DurationMinutes = IsCustomDuration ? CustomDurationMinutes : SelectedDurationMinutes,
            BreakMinutes = SelectedBreakMinutes,
            Objective = string.IsNullOrWhiteSpace(ObjectiveInput) ? "Deep Focus" : ObjectiveInput.Trim(),
            EnforcementMode = IsStrictMode ? FocusEnforcementMode.Strict : FocusEnforcementMode.Flexible,
            BlockedExecutables = blockedExes,
            BlockedWebsites = blockedWebsites
        };

        await _focusManager.StartFocusAsync(config);
    }

    private void ApplyRuntimeState(FocusRuntimeState state)
    {
        var wasRunning = IsSessionRunning;
        IsSessionRunning = state.IsRunning;
        IsPaused = state.IsPaused;
        IsInPostFocusBreak = state.IsInPostFocusBreak;
        ActiveObjective = state.IsInPostFocusBreak ? "Post-Focus Break" : state.Objective;
        BlockedAttempts = state.BlockedAttempts;

        StateBadgeText = state.IsInPostFocusBreak
            ? "RECOVERY BREAK"
            : (state.EnforcementMode == FocusEnforcementMode.Strict ? "STRICT SHIELD (MINIMIZES BLOCKED APPS)" : "FLEXIBLE REMINDER (SOFT-BLOCK)");

        var ts = TimeSpan.FromSeconds(Math.Max(0, state.RemainingSeconds));
        CountdownText = ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";

        ProgressRingGeometry = BuildArcGeometry(state.Progress);

        if (wasRunning && !state.IsRunning)
        {
            _ = RefreshHistoryAndStatsAsync();
        }
    }

    private static Geometry BuildArcGeometry(double progress)
    {
        if (progress <= 0.001)
            return Geometry.Empty;

        var clamped = Math.Clamp(progress, 0.0, 0.9999);
        const double cx = 110;
        const double cy = 110;
        const double r = 98;

        var angleRad = (clamped * 360.0 - 90.0) * Math.PI / 180.0;
        var startPoint = new Point(cx, cy - r);
        var endPoint = new Point(cx + (r * Math.Cos(angleRad)), cy + (r * Math.Sin(angleRad)));
        var isLargeArc = clamped >= 0.5;

        var figure = new PathFigure { StartPoint = startPoint, IsClosed = false };
        figure.Segments.Add(new ArcSegment(
            endPoint,
            new Size(r, r),
            0,
            isLargeArc,
            SweepDirection.Clockwise,
            isStroked: true));

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        geometry.Freeze();
        return geometry;
    }

    public void Dispose()
    {
        _disposed = true;
        _focusManager.StateChanged -= _stateChangedHandler;
        _focusManager.DistractionDetected -= _distractionHandler;
    }
}
