using System.Collections.ObjectModel;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using MindTrack.App.Services;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;
using MindTrack.Data.Database;

namespace MindTrack.App.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly IUsageTracker _tracker;
    private readonly ISettingsService _settingsService;
    private readonly IWellbeingMonitor _wellbeingMonitor;
    private readonly ThemeService _themeService;
    private readonly TrayIconService _trayIconService;
    private readonly DatabaseOptions _databaseOptions;
    private readonly DispatcherTimer _uiRefreshTimer;
    private readonly EventHandler<TrackingState> _trackingStateHandler;
    private readonly EventHandler _usageFlushedHandler;
    private readonly EventHandler<ActiveBreakPrompt> _breakDueHandler;
    private readonly EventHandler<UserSettings> _settingsChangedHandler;

    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly CancellationTokenSource _lifecycleCts = new();
    private long _refreshGeneration;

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
    private long _breakEndMonoTicks;
    private string _breakCountdownText = "05:00";
    private DispatcherTimer? _breakTimer;

    private ActiveBreakPrompt? _activeBreakPrompt;
    private bool _isBreakToastOpen;

    private bool _isOnboardingOpen;
    private bool _onboardingEnableAppTracking = true;
    private bool _onboardingEnableWebsiteTracking;
    private int _onboardingDailyGoalMinutes = 360;
    private bool _disposed;

    public MainViewModel(
        IUsageTracker tracker,
        ISettingsService settingsService,
        IWellbeingMonitor wellbeingMonitor,
        ThemeService themeService,
        TrayIconService trayIconService,
        DatabaseOptions databaseOptions,
        OverviewViewModel overviewVm,
        ScreenTimeViewModel screenTimeVm,
        ApplicationsViewModel applicationsVm,
        WebsitesViewModel websitesVm,
        FocusViewModel focusVm,
        LimitsViewModel limitsVm,
        BreaksViewModel breaksVm,
        InsightsViewModel insightsVm,
        SettingsViewModel settingsVm)
    {
        _tracker = tracker;
        _settingsService = settingsService;
        _wellbeingMonitor = wellbeingMonitor;
        _themeService = themeService;
        _trayIconService = trayIconService;
        _databaseOptions = databaseOptions;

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
            new(NavPage.ScreenTime, "Analytics", "IconScreenTime"),
            new(NavPage.Applications, "Applications", "IconApplications"),
            new(NavPage.Websites, "Websites", "IconWebsites"),
            new(NavPage.Focus, "Focus Sessions", "IconFocus"),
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
        EndBreakCommand = new AsyncRelayCommand(EndBreakAsync);
        CompleteToastBreakCommand = new AsyncRelayCommand(CompleteToastBreakAsync);
        SnoozeToastBreakCommand = new AsyncRelayCommand(SnoozeToastBreakAsync);
        DismissToastBreakCommand = new AsyncRelayCommand(DismissToastBreakAsync);
        AcceptOnboardingCommand = new AsyncRelayCommand(AcceptOnboardingAsync);
        DeclineOnboardingCommand = new AsyncRelayCommand(DeclineOnboardingAsync);

        _uiRefreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(5)
        };
        _uiRefreshTimer.Tick += async (_, _) =>
        {
            try
            {
                await RefreshVisibleViewAsync(forceOverviewRefresh: false, isPeriodicTick: true);
            }
            catch (OperationCanceledException)
            {
                // Expected when shutting down or superseded.
            }
            catch (Exception ex)
            {
                MindTrackLogger.Warning("UI", "PeriodicRefresh", "Periodic UI refresh failed.", ex);
            }
        };

        _trackingStateHandler = (_, state) =>
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (_disposed)
                    return;
                var changed = state != _trackingState;
                UpdateTrackingStatus(state);
                if (changed && _activePage == NavPage.Overview)
                {
                    _ = Overview.RefreshAsync();
                }
            });
        _usageFlushedHandler = (_, _) =>
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (!_disposed)
                    _ = UpdateTrayStatusAsync();
            });
        _breakDueHandler = (_, prompt) =>
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (_disposed)
                    return;
                ActiveBreakPrompt = prompt;
                IsBreakToastOpen = true;
            });
        _settingsChangedHandler = (_, updated) =>
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (_disposed)
                    return;
                _minimizeToTray = updated.MinimizeToTray;
                _themeService.ApplyTheme(updated.ThemeMode);
                IsDarkTheme = updated.ThemeMode == AppThemeMode.Dark;
                GoalEditorMinutes = updated.DailyGoalMinutes;
            });

        _tracker.TrackingStateChanged += _trackingStateHandler;
        _tracker.UsageDataFlushed += _usageFlushedHandler;
        _wellbeingMonitor.BreakDue += _breakDueHandler;
        _settingsService.SettingsChanged += _settingsChangedHandler;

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
    public AsyncRelayCommand EndBreakCommand { get; }
    public AsyncRelayCommand CompleteToastBreakCommand { get; }
    public AsyncRelayCommand SnoozeToastBreakCommand { get; }
    public AsyncRelayCommand DismissToastBreakCommand { get; }
    public AsyncRelayCommand AcceptOnboardingCommand { get; }
    public AsyncRelayCommand DeclineOnboardingCommand { get; }

    public Func<Task>? OnOnboardingAcceptedAsync { get; set; }
    public Func<Task>? OnOnboardingDeclinedAsync { get; set; }

    public bool IsOnboardingOpen
    {
        get => _isOnboardingOpen;
        private set
        {
            if (SetProperty(ref _isOnboardingOpen, value))
                OnPropertyChanged(nameof(IsShellInteractive));
        }
    }
    public bool OnboardingEnableAppTracking { get => _onboardingEnableAppTracking; set => SetProperty(ref _onboardingEnableAppTracking, value); }
    public bool OnboardingEnableWebsiteTracking { get => _onboardingEnableWebsiteTracking; set => SetProperty(ref _onboardingEnableWebsiteTracking, value); }
    public int OnboardingDailyGoalMinutes
    {
        get => _onboardingDailyGoalMinutes;
        set
        {
            var clamped = Math.Clamp(value, 60, 720);
            if (SetProperty(ref _onboardingDailyGoalMinutes, clamped))
                OnPropertyChanged(nameof(OnboardingDailyGoalFormatted));
        }
    }
    public string OnboardingDailyGoalFormatted => DurationFormatter.FormatCompact(OnboardingDailyGoalMinutes * 60L);
    public string OnboardingDatabasePath => _databaseOptions.DatabasePath;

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

    public string AppVersion { get; } = ResolveAppVersionLabel();

    private static string ResolveAppVersionLabel()
    {
        var raw = typeof(MainViewModel).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(MainViewModel).Assembly.GetName().Version?.ToString(3)
            ?? "0.1.0";
        var clean = raw.Split('+')[0];
        return clean.StartsWith('v') ? clean : $"v{clean}";
    }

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
        set
        {
            if (SetProperty(ref _isGoalModalOpen, value))
                OnPropertyChanged(nameof(IsShellInteractive));
        }
    }

    public bool IsShellInteractive => !IsGoalModalOpen && !IsBreakModalOpen && !IsOnboardingOpen;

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
        private set
        {
            if (SetProperty(ref _isBreakModalOpen, value))
                OnPropertyChanged(nameof(IsShellInteractive));
        }
    }

    public string BreakCountdownText
    {
        get => _breakCountdownText;
        private set => SetProperty(ref _breakCountdownText, value);
    }

    public async Task InitializeAsync()
    {
        var settings = await _settingsService.GetCurrentAsync();
        _themeService.ApplyTheme(settings.ThemeMode);
        IsDarkTheme = settings.ThemeMode == AppThemeMode.Dark;
        _minimizeToTray = settings.MinimizeToTray;
        GoalEditorMinutes = settings.DailyGoalMinutes;

        OnboardingEnableAppTracking = true;
        OnboardingEnableWebsiteTracking = false;
        OnboardingDailyGoalMinutes = settings.DailyGoalMinutes;
        IsOnboardingOpen = !settings.HasCompletedOnboarding;

        if (_tracker.IsOnBreak && _tracker.BreakEndsAtUtc is DateTimeOffset endUtc && endUtc > DateTimeOffset.UtcNow)
        {
            StartBreakCountdownOverlay((int)Math.Ceiling((endUtc - DateTimeOffset.UtcNow).TotalSeconds));
        }

        UpdateTrackingStatus(_tracker.CurrentState);
        await RefreshVisibleViewAsync();
        await UpdateTrayStatusAsync();
        _uiRefreshTimer.Start();
    }

    private async Task AcceptOnboardingAsync()
    {
        await _settingsService.UpdateAsync(s =>
        {
            s.HasCompletedOnboarding = true;
            s.TrackingEnabled = OnboardingEnableAppTracking;
            s.WebsiteTrackingEnabled = OnboardingEnableWebsiteTracking;
            s.DailyGoalMinutes = OnboardingDailyGoalMinutes;
        });

        IsOnboardingOpen = false;
        if (OnOnboardingAcceptedAsync is not null)
        {
            await OnOnboardingAcceptedAsync();
        }

        UpdateTrackingStatus(_tracker.CurrentState);
        await RefreshVisibleViewAsync();
        await UpdateTrayStatusAsync();
    }

    private async Task DeclineOnboardingAsync()
    {
        if (OnOnboardingDeclinedAsync is not null)
        {
            await OnOnboardingDeclinedAsync();
        }
    }

    public void SetWindowActive(bool isVisible)
    {
        if (isVisible)
        {
            Overview.RefreshCurrentApplicationDisplay();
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
        await RunSingleFlightRefreshAsync(page, forceOverviewRefresh: true, isPeriodicTick: false, isExplicitNavigate: true).ConfigureAwait(true);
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
        var s = await _settingsService.GetCurrentAsync();
        GoalEditorMinutes = s.DailyGoalMinutes;
        IsGoalModalOpen = true;
    }

    private async Task SaveGoalAsync()
    {
        await _settingsService.UpdateAsync(s => s.DailyGoalMinutes = GoalEditorMinutes);
        IsGoalModalOpen = false;
        await Overview.RefreshAsync();
    }

    private void StartBreak(int minutes) =>
        _ = StartBreakDurationAsync(TimeSpan.FromMinutes(Math.Clamp(minutes, 1, 120)));

    private async Task StartBreakDurationAsync(TimeSpan duration)
    {
        var safeSeconds = (int)Math.Clamp(Math.Round(duration.TotalSeconds), 5, 7200);
        try
        {
            await _tracker.StartBreakAsync(TimeSpan.FromSeconds(safeSeconds)).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("UI", "StartBreak", "Failed transitioning tracker into break state.", ex);
        }
        if (!_disposed)
            StartBreakCountdownOverlay(safeSeconds);
    }

    private void StartBreakCountdownOverlay(int seconds)
    {
        var safeSeconds = Math.Max(1, seconds);
        _breakSecondsRemaining = safeSeconds;
        _breakEndMonoTicks = System.Diagnostics.Stopwatch.GetTimestamp() + (safeSeconds * System.Diagnostics.Stopwatch.Frequency);
        UpdateBreakCountdownText();
        IsBreakModalOpen = true;

        _breakTimer?.Stop();
        _breakTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _breakTimer.Tick += async (_, _) =>
        {
            if (_disposed)
            {
                _breakTimer?.Stop();
                return;
            }

            try
            {
                if (_tracker.IsOnBreak)
                {
                    var remSpan = System.Diagnostics.Stopwatch.GetElapsedTime(System.Diagnostics.Stopwatch.GetTimestamp(), _breakEndMonoTicks);
                    _breakSecondsRemaining = remSpan > TimeSpan.Zero ? (int)Math.Ceiling(remSpan.TotalSeconds) : 0;
                }
                else
                {
                    _breakSecondsRemaining = 0;
                }

                if (_breakSecondsRemaining <= 0)
                {
                    await EndBreakAsync();
                }
                else
                {
                    UpdateBreakCountdownText();
                }
            }
            catch (Exception ex)
            {
                MindTrackLogger.Error("UI", "BreakTimer", "Failed processing break countdown tick.", ex);
                _breakTimer?.Stop();
                IsBreakModalOpen = false;
            }
        };
        _breakTimer.Start();
    }

    private async Task EndBreakAsync()
    {
        _breakTimer?.Stop();
        _breakTimer = null;
        IsBreakModalOpen = false;

        await _tracker.EndBreakAsync();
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
        var updated = await _settingsService.UpdateAsync(s =>
            s.ThemeMode = s.ThemeMode == AppThemeMode.Dark ? AppThemeMode.Light : AppThemeMode.Dark);
        _themeService.ApplyTheme(updated.ThemeMode);
        IsDarkTheme = updated.ThemeMode == AppThemeMode.Dark;
    }

    private async Task RefreshVisibleViewAsync(bool forceOverviewRefresh = true, bool isPeriodicTick = false)
    {
        await RunSingleFlightRefreshAsync(_activePage, forceOverviewRefresh, isPeriodicTick).ConfigureAwait(true);
    }

    internal Task RunRefreshTickForTestAsync(bool isPeriodicTick = true, bool forceOverviewRefresh = false) =>
        RunSingleFlightRefreshAsync(_activePage, forceOverviewRefresh, isPeriodicTick);

    private async Task RunSingleFlightRefreshAsync(NavPage page, bool forceOverviewRefresh, bool isPeriodicTick, bool isExplicitNavigate = false)
    {
        if (_disposed || _lifecycleCts.IsCancellationRequested)
            return;

        var acquired = false;
        long generation;
        try
        {
            if (isPeriodicTick)
            {
                acquired = await _refreshLock.WaitAsync(0, _lifecycleCts.Token).ConfigureAwait(true);
                if (!acquired)
                    return;
                generation = Volatile.Read(ref _refreshGeneration);
            }
            else
            {
                generation = Interlocked.Increment(ref _refreshGeneration);
                await _refreshLock.WaitAsync(_lifecycleCts.Token).ConfigureAwait(true);
                acquired = true;
                if (_disposed || _lifecycleCts.IsCancellationRequested || Volatile.Read(ref _refreshGeneration) != generation)
                    return;
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (_disposed || _lifecycleCts.IsCancellationRequested)
                return;

            if (IsBreakModalOpen && !_tracker.IsOnBreak)
            {
                _breakTimer?.Stop();
                _breakTimer = null;
                IsBreakModalOpen = false;
            }

            if (isExplicitNavigate)
            {
                switch (page)
                {
                    case NavPage.Applications:
                        await Applications.RefreshAsync().ConfigureAwait(true);
                        break;
                    case NavPage.Websites:
                        await Websites.RefreshAsync().ConfigureAwait(true);
                        break;
                    case NavPage.ScreenTime:
                        await ScreenTime.RefreshAsync().ConfigureAwait(true);
                        break;
                    case NavPage.Focus:
                        await Focus.LoadAsync().ConfigureAwait(true);
                        break;
                    case NavPage.Limits:
                        await Limits.RefreshAsync().ConfigureAwait(true);
                        break;
                    case NavPage.Breaks:
                        await Breaks.RefreshAsync().ConfigureAwait(true);
                        break;
                    case NavPage.Insights:
                        await Insights.RefreshAsync().ConfigureAwait(true);
                        break;
                    case NavPage.Settings:
                        await Settings.LoadAsync().ConfigureAwait(true);
                        break;
                    default:
                        await Overview.RefreshAsync().ConfigureAwait(true);
                        break;
                }
            }
            else
            {
                var isTrackingActive = _tracker.CurrentState is TrackingState.Active or TrackingState.Recovering;
                switch (page)
                {
                    case NavPage.Overview:
                        if (isTrackingActive || forceOverviewRefresh)
                            await Overview.RefreshAsync().ConfigureAwait(true);
                        break;
                    case NavPage.ScreenTime:
                        if (isTrackingActive && !ScreenTime.IsCustomRange && ScreenTime.ToDateTime.Date == DateTime.Today)
                            await ScreenTime.RefreshWithoutFlushAsync().ConfigureAwait(true);
                        break;
                    case NavPage.Breaks:
                        if (isTrackingActive)
                            await Breaks.RefreshAsync().ConfigureAwait(true);
                        break;
                    case NavPage.Websites:
                        if (isTrackingActive)
                            await Websites.RefreshAsync().ConfigureAwait(true);
                        break;
                    case NavPage.Insights:
                        break;
                }
            }

            if (_disposed || _lifecycleCts.IsCancellationRequested)
                return;

            if (!isPeriodicTick && Volatile.Read(ref _refreshGeneration) != generation)
                return;

            UpdateTrackingStatus(_tracker.CurrentState);
            await UpdateTrayStatusAsync().ConfigureAwait(true);
        }
        finally
        {
            if (acquired)
            {
                try { _refreshLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private void UpdateTrackingStatus(TrackingState state)
    {
        TrackingState = state;
        TrackingStatusLabel = state switch
        {
            TrackingState.Active => "Tracking Active",
            TrackingState.Idle => "User Idle",
            TrackingState.Paused => _tracker.IsOnBreak ? "Mindful Break" : "Tracking Paused",
            TrackingState.Locked => "Session Locked",
            TrackingState.Suspended => "Suspended",
            TrackingState.Recovering => "Recovering Tracking",
            TrackingState.Error => _tracker.PersistenceHealth.IsJournalQuotaExceeded ? "Storage Full — Paused" : "Tracking Error",
            TrackingState.Unknown => "Signal Unavailable",
            _ => "Stopped"
        };
    }

    private async Task UpdateTrayStatusAsync()
    {
        var activeSeconds = await _tracker.GetTodayTotalActiveSecondsAsync(DateOnly.FromDateTime(DateTime.Now));
        var activeStr = DurationFormatter.FormatCompact(activeSeconds);
        var stateTag = _tracker.CurrentState switch
        {
            TrackingState.Active => "Active",
            TrackingState.Idle => "Idle",
            TrackingState.Paused => _tracker.IsOnBreak ? "Break" : "Paused",
            TrackingState.Locked => "Locked",
            TrackingState.Suspended => "Suspended",
            TrackingState.Recovering => "Recovering",
            TrackingState.Error => _tracker.PersistenceHealth.IsJournalQuotaExceeded ? "StorageFull" : "Error",
            TrackingState.Unknown => "Unknown",
            TrackingState.Stopped => "Stopped",
            _ => "Unknown"
        };
        _trayIconService.UpdateStatus(
            $"{BrandInfo.ProductName} — Today: {activeStr} ({stateTag})",
            $"{activeStr} active",
            _tracker.IsPaused);
    }

    private async Task CompleteToastBreakAsync()
    {
        if (ActiveBreakPrompt is not null)
        {
            await _wellbeingMonitor.CompleteBreakAsync(ActiveBreakPrompt.Rule.Id);
            var secs = Math.Max(5, ActiveBreakPrompt.Rule.BreakDurationSeconds);
            IsBreakToastOpen = false;
            await StartBreakDurationAsync(TimeSpan.FromSeconds(secs));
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
        if (_disposed)
            return;

        _disposed = true;
        _lifecycleCts.Cancel();
        _uiRefreshTimer.Stop();
        _breakTimer?.Stop();
        _tracker.TrackingStateChanged -= _trackingStateHandler;
        _tracker.UsageDataFlushed -= _usageFlushedHandler;
        _wellbeingMonitor.BreakDue -= _breakDueHandler;
        _settingsService.SettingsChanged -= _settingsChangedHandler;
        Overview.Dispose();
        ScreenTime.Dispose();
        Applications.Dispose();
        Websites.Dispose();
        Focus.Dispose();
        Limits.Dispose();
        Insights.Dispose();
        Settings.Dispose();
        _lifecycleCts.Dispose();
    }
}
