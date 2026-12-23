using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using MindTrack.App.Services;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;

namespace MindTrack.App.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly IUsageTracker _tracker;
    private readonly ISettingsRepository _settingsRepository;
    private readonly IWellbeingMonitor _wellbeingMonitor;
    private readonly ThemeService _themeService;
    private readonly TrayIconService _trayIconService;
    private readonly DispatcherTimer _uiRefreshTimer;
    private readonly EventHandler<TrackingState> _trackingStateHandler;
    private readonly EventHandler _usageFlushedHandler;
    private readonly EventHandler<ActiveBreakPrompt> _breakDueHandler;

    private NavPage _activePage = NavPage.Overview;
    private object? _currentViewModel;
    private bool _isSidebarCollapsed;
    private double _sidebarWidth = 220;

    private string _trackingStatusLabel = "Tracking Active";
    private TrackingState _trackingState = TrackingState.Stopped;
    private bool _isDarkTheme = true;
    private bool _minimizeToTray = true;

    private bool _isGoalModalOpen;
    private int _goalEditorMinutes = 360;

    private bool _isBreakModalOpen;
    private int _breakSecondsRemaining;
    private string _breakCountdownText = "05:00";
    private DispatcherTimer? _breakTimer;
    private bool _wasPausedBeforeBreak;

    private ActiveBreakPrompt? _activeBreakPrompt;
    private bool _isBreakToastOpen;

    public MainViewModel(
        IUsageTracker tracker,
        ISettingsRepository settingsRepository,
        IWellbeingMonitor wellbeingMonitor,
        ThemeService themeService,
        TrayIconService trayIconService,
        OverviewViewModel overviewVm,
        ScreenTimeViewModel screenTimeVm,
        ApplicationsViewModel applicationsVm,
        WebsitesViewModel websitesVm,
        FocusViewModel focusVm,
        LimitsViewModel limitsVm,
        BreaksViewModel breaksVm,
        InsightsViewModel insightsVm,
        SettingsViewModel settingsVm,
        AppIconService iconService)
    {
        _tracker = tracker;
        _settingsRepository = settingsRepository;
        _wellbeingMonitor = wellbeingMonitor;
        _themeService = themeService;
        _trayIconService = trayIconService;

        Overview = overviewVm;
        ScreenTime = screenTimeVm;
        Applications = applicationsVm;
        Websites = websitesVm;
        Focus = focusVm;
        Limits = limitsVm;
        Breaks = breaksVm;
        Insights = insightsVm;
        Settings = settingsVm;

        Overview.NavigateRequested += NavigateTo;
        Overview.OpenGoalModalRequested += OpenGoalModal;
        Overview.OpenBreakModalRequested += OpenBreakModal;

        NavItems =
        [
            new(NavPage.Overview, "Overview", "IconOverview"),
            new(NavPage.ScreenTime, "Screen Time", "IconScreenTime"),
            new(NavPage.Applications, "Applications", "IconApplications"),
            new(NavPage.Websites, "Websites", "IconWebsites"),
            new(NavPage.Focus, "Focus", "IconFocus"),
            new(NavPage.Limits, "Limits", "IconLimits"),
            new(NavPage.Breaks, "Breaks", "IconBreaks"),
            new(NavPage.Insights, "Insights", "IconInsights"),
            new(NavPage.Settings, "Settings", "IconSettings")
        ];

        NavigateCommand = new RelayCommand(param =>
        {
            if (param is NavPage page)
                NavigateTo(page);
        });
        ToggleSidebarCommand = new RelayCommand(ToggleSidebar);
        ToggleThemeCommand = new AsyncRelayCommand(ToggleThemeAsync);
        SaveGoalCommand = new AsyncRelayCommand(SaveGoalAsync);
        CloseGoalModalCommand = new RelayCommand(() => IsGoalModalOpen = false);
        StartBreakCommand = new RelayCommand(param =>
        {
            var mins = param is string s && int.TryParse(s, out var parsed) ? parsed : 5;
            StartBreak(mins);
        });
        EndBreakCommand = new AsyncRelayCommand(EndBreakAsync);
        CompleteToastBreakCommand = new AsyncRelayCommand(CompleteToastBreakAsync);
        SnoozeToastBreakCommand = new AsyncRelayCommand(SnoozeToastBreakAsync);
        DismissToastBreakCommand = new AsyncRelayCommand(DismissToastBreakAsync);

        _uiRefreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _uiRefreshTimer.Tick += async (_, _) => await RefreshVisibleViewAsync();

        _trackingStateHandler = (_, state) =>
            Application.Current?.Dispatcher.BeginInvoke(() => UpdateTrackingStatus(state));
        _usageFlushedHandler = (_, _) =>
            Application.Current?.Dispatcher.BeginInvoke(() => _ = UpdateTrayStatusAsync());
        _breakDueHandler = (_, prompt) =>
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                ActiveBreakPrompt = prompt;
                IsBreakToastOpen = true;
            });

        _tracker.TrackingStateChanged += _trackingStateHandler;
        _tracker.UsageDataFlushed += _usageFlushedHandler;
        _wellbeingMonitor.BreakDue += _breakDueHandler;

        NavigateTo(NavPage.Overview);
    }

    public ObservableCollection<NavItemViewModel> NavItems { get; }

    public OverviewViewModel Overview { get; }
    public ScreenTimeViewModel ScreenTime { get; }
    public ApplicationsViewModel Applications { get; }
    public WebsitesViewModel Websites { get; }
    public FocusViewModel Focus { get; }
    public LimitsViewModel Limits { get; }
    public BreaksViewModel Breaks { get; }
    public InsightsViewModel Insights { get; }
    public SettingsViewModel Settings { get; }

    public RelayCommand NavigateCommand { get; }
    public RelayCommand ToggleSidebarCommand { get; }
    public AsyncRelayCommand ToggleThemeCommand { get; }
    public AsyncRelayCommand SaveGoalCommand { get; }
    public RelayCommand CloseGoalModalCommand { get; }
    public RelayCommand StartBreakCommand { get; }
    public AsyncRelayCommand EndBreakCommand { get; }
    public AsyncRelayCommand CompleteToastBreakCommand { get; }
    public AsyncRelayCommand SnoozeToastBreakCommand { get; }
    public AsyncRelayCommand DismissToastBreakCommand { get; }

    public ActiveBreakPrompt? ActiveBreakPrompt
    {
        get => _activeBreakPrompt;
        private set
        {
            if (SetProperty(ref _activeBreakPrompt, value))
            {
                OnPropertyChanged(nameof(BreakToastTitle));
                OnPropertyChanged(nameof(BreakToastMessage));
            }
        }
    }

    public bool IsBreakToastOpen { get => _isBreakToastOpen; private set => SetProperty(ref _isBreakToastOpen, value); }
    public string BreakToastTitle => ActiveBreakPrompt?.Rule.Title ?? string.Empty;
    public string BreakToastMessage => ActiveBreakPrompt?.Rule.Message ?? string.Empty;

    public string AppVersion => "v0.1.0";

    public object? CurrentViewModel
    {
        get => _currentViewModel;
        private set => SetProperty(ref _currentViewModel, value);
    }

    public bool IsSidebarCollapsed
    {
        get => _isSidebarCollapsed;
        private set
        {
            if (SetProperty(ref _isSidebarCollapsed, value))
                SidebarWidth = value ? 68 : 220;
        }
    }

    public double SidebarWidth
    {
        get => _sidebarWidth;
        private set => SetProperty(ref _sidebarWidth, value);
    }

    public string TrackingStatusLabel
    {
        get => _trackingStatusLabel;
        private set => SetProperty(ref _trackingStatusLabel, value);
    }

    public TrackingState TrackingState
    {
        get => _trackingState;
        private set => SetProperty(ref _trackingState, value);
    }

    public bool IsDarkTheme
    {
        get => _isDarkTheme;
        private set => SetProperty(ref _isDarkTheme, value);
    }

    public bool MinimizeToTrayEnabled => _minimizeToTray;

    public bool IsGoalModalOpen
    {
        get => _isGoalModalOpen;
        set => SetProperty(ref _isGoalModalOpen, value);
    }

    public int GoalEditorMinutes
    {
        get => _goalEditorMinutes;
        set
        {
            var clamped = Math.Clamp(value, 15, 1440);
            if (SetProperty(ref _goalEditorMinutes, clamped))
                OnPropertyChanged(nameof(GoalEditorFormatted));
        }
    }

    public string GoalEditorFormatted => DurationFormatter.FormatCompact(GoalEditorMinutes * 60L);

    public bool IsBreakModalOpen
    {
        get => _isBreakModalOpen;
        private set => SetProperty(ref _isBreakModalOpen, value);
    }

    public string BreakCountdownText
    {
        get => _breakCountdownText;
        private set => SetProperty(ref _breakCountdownText, value);
    }

    public async Task InitializeAsync()
    {
        var settings = await _settingsRepository.GetSettingsAsync();
        _themeService.ApplyTheme(settings.ThemeMode);
        IsDarkTheme = settings.ThemeMode == AppThemeMode.Dark;
        _minimizeToTray = settings.MinimizeToTray;
        GoalEditorMinutes = settings.DailyGoalMinutes;

        Settings.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SettingsViewModel.MinimizeToTray))
                _minimizeToTray = Settings.MinimizeToTray;
            else if (args.PropertyName == nameof(SettingsViewModel.IsDarkTheme))
                IsDarkTheme = Settings.IsDarkTheme;
        };

        UpdateTrackingStatus(_tracker.CurrentState);
        await RefreshVisibleViewAsync();
        await UpdateTrayStatusAsync();
        _uiRefreshTimer.Start();
    }

    public void SetWindowActive(bool isVisible)
    {
        if (isVisible)
        {
            if (!_uiRefreshTimer.IsEnabled)
                _uiRefreshTimer.Start();
            _ = RefreshVisibleViewAsync();
        }
        else
        {
            _uiRefreshTimer.Stop();
        }
    }

    public void NavigateTo(NavPage page)
    {
        _activePage = page;
        foreach (var item in NavItems)
        {
            item.IsSelected = item.Page == page;
        }

        CurrentViewModel = page switch
        {
            NavPage.Overview => Overview,
            NavPage.ScreenTime => ScreenTime,
            NavPage.Applications => Applications,
            NavPage.Websites => Websites,
            NavPage.Focus => Focus,
            NavPage.Limits => Limits,
            NavPage.Breaks => Breaks,
            NavPage.Insights => Insights,
            NavPage.Settings => Settings,
            _ => Overview
        };

        _ = RefreshPageOnNavigateAsync(page);
    }

    private async Task RefreshPageOnNavigateAsync(NavPage page)
    {
        switch (page)
        {
            case NavPage.Applications:
                await Applications.RefreshAsync();
                break;
            case NavPage.Websites:
                await Websites.RefreshAsync();
                break;
            case NavPage.ScreenTime:
                await ScreenTime.RefreshAsync();
                break;
            case NavPage.Focus:
                await Focus.LoadAsync();
                break;
            case NavPage.Limits:
                await Limits.RefreshAsync();
                break;
            case NavPage.Breaks:
                await Breaks.RefreshAsync();
                break;
            case NavPage.Insights:
                await Insights.RefreshAsync();
                break;
            case NavPage.Settings:
                await Settings.LoadAsync();
                break;
            default:
                await RefreshVisibleViewAsync();
                break;
        }
    }

    public void OpenGoalModal()
    {
        _ = LoadGoalAndOpenAsync();
    }

    public void OpenBreakModal()
    {
        StartBreak(5);
    }

    private async Task LoadGoalAndOpenAsync()
    {
        var s = await _settingsRepository.GetSettingsAsync();
        GoalEditorMinutes = s.DailyGoalMinutes;
        IsGoalModalOpen = true;
    }

    private async Task SaveGoalAsync()
    {
        var s = await _settingsRepository.GetSettingsAsync();
        s.DailyGoalMinutes = GoalEditorMinutes;
        await _settingsRepository.SaveSettingsAsync(s);
        _tracker.ReloadSettings(s);
        IsGoalModalOpen = false;
        await Overview.RefreshAsync();
    }

    private void StartBreak(int minutes)
    {
        _wasPausedBeforeBreak = _tracker.IsPaused;
        if (!_wasPausedBeforeBreak)
        {
            _ = _tracker.PauseAsync();
        }

        _breakSecondsRemaining = Math.Max(60, minutes * 60);
        UpdateBreakCountdownText();
        IsBreakModalOpen = true;

        _breakTimer?.Stop();
        _breakTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _breakTimer.Tick += async (_, _) =>
        {
            _breakSecondsRemaining--;
            if (_breakSecondsRemaining <= 0)
            {
                await EndBreakAsync();
            }
            else
            {
                UpdateBreakCountdownText();
            }
        };
        _breakTimer.Start();
    }

    private async Task EndBreakAsync()
    {
        _breakTimer?.Stop();
        _breakTimer = null;
        IsBreakModalOpen = false;

        if (!_wasPausedBeforeBreak)
        {
            await _tracker.ResumeAsync();
        }
        await RefreshVisibleViewAsync();
    }

    private void UpdateBreakCountdownText()
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, _breakSecondsRemaining));
        BreakCountdownText = $"{(int)ts.TotalMinutes:D2}:{ts.Seconds:D2}";
    }

    private void ToggleSidebar() => IsSidebarCollapsed = !IsSidebarCollapsed;

    private async Task ToggleThemeAsync()
    {
        var s = await _settingsRepository.GetSettingsAsync();
        s.ThemeMode = s.ThemeMode == AppThemeMode.Dark ? AppThemeMode.Light : AppThemeMode.Dark;
        await _settingsRepository.SaveSettingsAsync(s);
        _themeService.ApplyTheme(s.ThemeMode);
        IsDarkTheme = s.ThemeMode == AppThemeMode.Dark;
        if (_activePage == NavPage.Settings)
        {
            await Settings.LoadAsync();
        }
    }

    private async Task RefreshVisibleViewAsync()
    {
        switch (_activePage)
        {
            case NavPage.Overview:
                await Overview.RefreshAsync();
                break;
            case NavPage.ScreenTime:
                if (!ScreenTime.IsCustomRange && ScreenTime.ToDateTime.Date == DateTime.Today)
                    await ScreenTime.RefreshAsync();
                break;
            case NavPage.Breaks:
                await Breaks.RefreshAsync();
                break;
            case NavPage.Websites:
                await Websites.RefreshAsync();
                break;
            case NavPage.Insights:
                break;
        }

        UpdateTrackingStatus(_tracker.CurrentState);
        await UpdateTrayStatusAsync();
    }

    private void UpdateTrackingStatus(TrackingState state)
    {
        TrackingState = state;
        TrackingStatusLabel = state switch
        {
            TrackingState.Active => "Tracking Active",
            TrackingState.Idle => "User Idle",
            TrackingState.Paused => "Tracking Paused",
            TrackingState.Locked => "Session Locked",
            TrackingState.Suspended => "Suspended",
            TrackingState.Recovering => "Recovering Tracking",
            TrackingState.Error => "Tracking Error",
            _ => "Stopped"
        };
    }

    private async Task UpdateTrayStatusAsync()
    {
        var snapshot = await _tracker.GetDashboardSnapshotAsync(DateOnly.FromDateTime(DateTime.Now));
        var activeStr = DurationFormatter.FormatCompact(snapshot.TotalActiveSeconds);
        var stateTag = _tracker.CurrentState switch
        {
            TrackingState.Active => "Active",
            TrackingState.Idle => "Idle",
            TrackingState.Paused => "Paused",
            TrackingState.Locked => "Locked",
            TrackingState.Recovering => "Recovering",
            TrackingState.Error => "Error",
            _ => "Tracking"
        };
        _trayIconService.UpdateStatus(
            $"MindTrack — Today: {activeStr} ({stateTag})",
            $"{activeStr} active",
            _tracker.IsPaused);
    }

    private async Task CompleteToastBreakAsync()
    {
        if (ActiveBreakPrompt is not null)
        {
            await _wellbeingMonitor.CompleteBreakAsync(ActiveBreakPrompt.Rule.Id);
            var secs = ActiveBreakPrompt.Rule.BreakDurationSeconds;
            IsBreakToastOpen = false;
            if (secs >= 60)
                StartBreak(secs / 60);
        }
        IsBreakToastOpen = false;
        if (_activePage == NavPage.Breaks)
            await Breaks.RefreshAsync();
    }

    private async Task SnoozeToastBreakAsync()
    {
        if (ActiveBreakPrompt is not null)
            await _wellbeingMonitor.SnoozeBreakAsync(ActiveBreakPrompt.Rule.Id, 5);
        IsBreakToastOpen = false;
        if (_activePage == NavPage.Breaks)
            await Breaks.RefreshAsync();
    }

    private async Task DismissToastBreakAsync()
    {
        if (ActiveBreakPrompt is not null)
            await _wellbeingMonitor.DismissBreakAsync(ActiveBreakPrompt.Rule.Id);
        IsBreakToastOpen = false;
        if (_activePage == NavPage.Breaks)
            await Breaks.RefreshAsync();
    }

    public void Dispose()
    {
        _uiRefreshTimer.Stop();
        _breakTimer?.Stop();
        _tracker.TrackingStateChanged -= _trackingStateHandler;
        _tracker.UsageDataFlushed -= _usageFlushedHandler;
        _wellbeingMonitor.BreakDue -= _breakDueHandler;
        Overview.Dispose();
        ScreenTime.Dispose();
        Applications.Dispose();
        Websites.Dispose();
        Focus.Dispose();
        Insights.Dispose();
    }
}
