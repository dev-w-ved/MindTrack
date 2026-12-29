using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using MindTrack.App.Services;
using MindTrack.App.ViewModels;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Services;
using MindTrack.Data.Database;
using MindTrack.Data.Repositories;
using MindTrack.Intelligence;
using MindTrack.Intelligence.Analytics;
using MindTrack.Intelligence.Predictions;
using MindTrack.Intelligence.WellbeingScore;
using MindTrack.Tracking.ForegroundMonitor;
using MindTrack.Tracking.IdleDetection;
using MindTrack.Tracking.ProcessMonitor;
using MindTrack.Tracking.SessionManager;
using MindTrack.Tracking.WindowsIntegration;

namespace MindTrack.App;

public partial class App : Application
{
    private const string MutexName = "Local\\MindTrack_SingleInstance_Mutex";
    private const string ShowEventName = "Local\\MindTrack_SingleInstance_ShowEvent";

    private readonly SemaphoreSlim _windowLifecycleLock = new(1, 1);
    private readonly object _alertSync = new();
    private ServiceProvider? _serviceProvider;
    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    private EventWaitHandle? _showWindowEvent;
    private CancellationTokenSource? _ipcWatchCts;
    private Task? _ipcWatchTask;
    private CancellationTokenSource? _maintenanceCts;
    private Task? _maintenanceTask;
    private Task? _startupMaintenanceTask;
    private IServiceScope? _activeWindowScope;
    private MainWindow? _activeWindow;
    private MainViewModel? _activeViewModel;
    private bool _backendStarted;
    private bool _isShuttingDown;
    private int _emergencyStopSignaled;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        EnsurePrivateDataDirectoryAcl(new DatabaseOptions());
        RegisterExceptionHandlers();
        SessionEnding += OnAppSessionEnding;

        _singleInstanceMutex = new Mutex(true, MutexName, out var isFirstInstance);
        _ownsMutex = isFirstInstance;
        if (!isFirstInstance)
        {
            try
            {
                using var existingEvent = EventWaitHandle.OpenExisting(ShowEventName);
                existingEvent.Set();
            }
            catch (Exception ex)
            {
                MindTrack.Core.Services.MindTrackLogger.Warning("App", "SingleInstance", "Existing instance window event handle could not be signaled.", ex);
            }
            Shutdown(0);
            return;
        }

        _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);

        var services = new ServiceCollection();
        ConfigureServices(services);
        _serviceProvider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true
        });

        try
        {
            EnsurePrivateDataDirectoryAcl(_serviceProvider.GetRequiredService<DatabaseOptions>());
            var usageRepo = _serviceProvider.GetRequiredService<IUsageRepository>();
            await usageRepo.InitializeAsync();

            var recoveredFocusCount = await _serviceProvider.GetRequiredService<IFocusRepository>().RecoverInterruptedFocusSessionsAsync();
            if (recoveredFocusCount > 0)
            {
                MindTrackLogger.Info("Focus", "CrashRecovery", $"Recovered {recoveredFocusCount} interrupted focus session(s) from prior run.");
            }

            var settingsService = _serviceProvider.GetRequiredService<ISettingsService>();
            var settings = await settingsService.GetCurrentAsync();
            _serviceProvider.GetRequiredService<IStartupManager>().RepairStartupPathIfEnabled(settings.StartWithWindows);

            var themeService = _serviceProvider.GetRequiredService<ThemeService>();
            themeService.ApplyTheme(settings.ThemeMode);

            if (!string.IsNullOrWhiteSpace(usageRepo.RecoveryNotice))
            {
                MessageBox.Show(
                    usageRepo.RecoveryNotice,
                    $"{BrandInfo.ProductName} Database Recovery",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }

            _startupMaintenanceTask = RunMaintenanceCycleAsync(_serviceProvider);
            StartPeriodicMaintenanceLoop();

            var tracker = _serviceProvider.GetRequiredService<IUsageTracker>();
            var trayService = _serviceProvider.GetRequiredService<TrayIconService>();
            trayService.Initialize();

            trayService.OpenRequested += (_, _) => Dispatcher.BeginInvoke(() => _ = ShowOrCreateWindowAsync());
            trayService.ViewScreenTimeRequested += (_, _) => Dispatcher.BeginInvoke(() => _ = ShowOrCreateWindowAsync(NavPage.Overview));
            trayService.StartFocusRequested += (_, _) => Dispatcher.BeginInvoke(() => _ = ShowOrCreateWindowAsync(NavPage.Focus));
            trayService.PauseResumeRequested += (_, _) => Dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    if (!_backendStarted)
                        return;

                    if (tracker.IsPaused)
                        await tracker.ResumeAsync();
                    else
                        await tracker.PauseAsync();

                    if (_activeViewModel is not null)
                        await _activeViewModel.Overview.RefreshAsync();

                    await RefreshBackgroundTrayAsync(tracker, trayService);
                }
                catch (Exception ex)
                {
                    LogException("TrayPauseResume", ex);
                }
            });
            trayService.ExitRequested += (_, _) => Dispatcher.BeginInvoke(async () => await ShutdownApplicationAsync());

            tracker.UsageDataFlushed += (_, _) =>
                Dispatcher.BeginInvoke(() => _ = RefreshBackgroundTrayAsync(tracker, trayService));

            var lastPersistenceAlertUtc = DateTimeOffset.MinValue;
            tracker.PersistenceHealthChanged += (_, health) =>
            {
                if (health.IsDatabaseHealthy)
                    return;

                var now = DateTimeOffset.UtcNow;
                lock (_alertSync)
                {
                    if (now - lastPersistenceAlertUtc < TimeSpan.FromMinutes(1))
                        return;
                    lastPersistenceAlertUtc = now;
                }

                var title = health.IsJournalQuotaExceeded
                    ? $"{BrandInfo.ProductName} — Recovery Storage Full"
                    : $"{BrandInfo.ProductName} — Storage Unavailable";

                Dispatcher.BeginInvoke(() =>
                {
                    trayService.ShowNotification(
                        title,
                        health.WarningMessage ?? $"Database unavailable ({health.UnprotectedSliceCount} slice(s) unprotected). Tracking paused safely.",
                        isWarning: true);
                    _ = RefreshBackgroundTrayAsync(tracker, trayService);
                });
            };

            StartSingleInstanceListener();

            if (settings.HasCompletedOnboarding)
            {
                await EnsureBackendServicesStartedAsync();
                await RefreshBackgroundTrayAsync(tracker, trayService);

                var startMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
                if (!startMinimized)
                {
                    await ShowOrCreateWindowAsync();
                }
            }
            else
            {
                // Always display first-run consent UI and start no tracking before explicit user consent.
                trayService.UpdateStatus($"{BrandInfo.ProductName} — Setup Required", "Awaiting consent", isPaused: true);
                await ShowOrCreateWindowAsync();
            }
        }
        catch (Exception ex)
        {
            LogException("OnStartup", ex);
            MessageBox.Show(
                $"{BrandInfo.ProductName} could not start cleanly. Diagnostic details were written to the local logs folder.",
                $"{BrandInfo.ProductName} Startup Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            await ShutdownApplicationAsync();
        }
    }

    private async Task EnsureBackendServicesStartedAsync()
    {
        if (_backendStarted || _serviceProvider is null || _isShuttingDown)
            return;

        var tracker = _serviceProvider.GetRequiredService<IUsageTracker>();
        await tracker.StartAsync();

        var wellbeingMonitor = _serviceProvider.GetRequiredService<IWellbeingMonitor>();
        await wellbeingMonitor.StartAsync();

        var browserBridge = _serviceProvider.GetRequiredService<IBrowserBridgeService>();
        await browserBridge.StartAsync();

        _backendStarted = true;

        var trayService = _serviceProvider.GetRequiredService<TrayIconService>();
        await RefreshBackgroundTrayAsync(tracker, trayService);
    }

    private async Task ShowOrCreateWindowAsync(NavPage? targetPage = null)
    {
        if (_serviceProvider is null || _isShuttingDown)
            return;

        await _windowLifecycleLock.WaitAsync().ConfigureAwait(true);
        try
        {
            if (_serviceProvider is null || _isShuttingDown)
                return;

            if (_activeWindow is null)
            {
                var windowScope = _serviceProvider.CreateScope();
                _activeWindowScope = windowScope;
                try
                {
                    var scopedProvider = windowScope.ServiceProvider;
                    _activeViewModel = scopedProvider.GetRequiredService<MainViewModel>();
                    _activeViewModel.OnOnboardingAcceptedAsync = EnsureBackendServicesStartedAsync;
                    _activeViewModel.OnOnboardingDeclinedAsync = ShutdownApplicationAsync;
                    await _activeViewModel.InitializeAsync().ConfigureAwait(true);

                    if (_isShuttingDown || _serviceProvider is null)
                    {
                        _activeViewModel.Dispose();
                        _activeViewModel = null;
                        _activeWindowScope = null;
                        windowScope.Dispose();
                        return;
                    }

                    var window = scopedProvider.GetRequiredService<MainWindow>();
                    _activeWindow = window;
                    MainWindow = window;

                    window.Closed += async (_, _) =>
                    {
                        var minimizeToTray = window.MinimizeToTrayOnClose;
                        _activeWindow = null;
                        _activeViewModel = null;
                        MainWindow = null;

                        var scopeToDispose = _activeWindowScope;
                        _activeWindowScope = null;
                        scopeToDispose?.Dispose();

                        if (_isShuttingDown)
                            return;

                        if (minimizeToTray && _backendStarted)
                        {
                            return;
                        }
                        else
                        {
                            await ShutdownApplicationAsync();
                        }
                    };

                    window.Show();
                }
                catch
                {
                    _activeWindowScope = null;
                    _activeViewModel = null;
                    windowScope.Dispose();
                    throw;
                }
            }
            else
            {
                _activeWindow.ShowFromTray();
            }

            if (targetPage.HasValue && _activeViewModel is not null)
            {
                _activeViewModel.NavigateTo(targetPage.Value);
            }
        }
        finally
        {
            _windowLifecycleLock.Release();
        }
    }

    private static async Task RefreshBackgroundTrayAsync(IUsageTracker tracker, TrayIconService trayService)
    {
        try
        {
            var activeSeconds = await tracker.GetTodayTotalActiveSecondsAsync(DateOnly.FromDateTime(DateTime.Now));
            var activeStr = DurationFormatter.FormatCompact(activeSeconds);
            var stateTag = tracker.CurrentState switch
            {
                MindTrack.Core.Models.TrackingState.Active => "Active",
                MindTrack.Core.Models.TrackingState.Idle => "Idle",
                MindTrack.Core.Models.TrackingState.Paused => tracker.IsOnBreak ? "Break" : "Paused",
                MindTrack.Core.Models.TrackingState.Locked => "Locked",
                MindTrack.Core.Models.TrackingState.Recovering => "Recovering",
                MindTrack.Core.Models.TrackingState.Error => tracker.PersistenceHealth.IsJournalQuotaExceeded ? "Storage Full" : "Error",
                MindTrack.Core.Models.TrackingState.Suspended => "Suspended",
                MindTrack.Core.Models.TrackingState.Unknown => "Unknown",
                MindTrack.Core.Models.TrackingState.Stopped => "Stopped",
                _ => "Unknown"
            };
            trayService.UpdateStatus(
                $"{BrandInfo.ProductName} — Today: {activeStr} ({stateTag})",
                $"{activeStr} active",
                tracker.IsPaused);
        }
        catch (Exception ex)
        {
            MindTrack.Core.Services.MindTrackLogger.Warning("Tray", "Refresh", "Failed updating tray status.", ex);
        }
    }

    internal static void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton(new DatabaseOptions());
        services.AddSingleton<SqliteConnectionFactory>();
        services.AddSingleton<IUsageRepository, SqliteUsageRepository>();
        services.AddSingleton<ISettingsRepository, SqliteSettingsRepository>();
        services.AddSingleton<ISettingsService, SettingsService>();
        services.AddSingleton<IWebsiteRepository, SqliteWebsiteRepository>();
        services.AddSingleton<SqliteWellbeingRepository>();
        services.AddSingleton<IFocusRepository>(sp => sp.GetRequiredService<SqliteWellbeingRepository>());
        services.AddSingleton<ILimitsRepository>(sp => sp.GetRequiredService<SqliteWellbeingRepository>());
        services.AddSingleton<IBreaksRepository>(sp => sp.GetRequiredService<SqliteWellbeingRepository>());
        services.AddSingleton<IWellbeingDataRepository>(sp => sp.GetRequiredService<SqliteWellbeingRepository>());

        services.AddSingleton<WindowProcessResolver>();
        services.AddSingleton<Win32EventHost>();
        services.AddSingleton<IForegroundMonitor>(sp => sp.GetRequiredService<Win32EventHost>());
        services.AddSingleton<ISystemEventMonitor>(sp => sp.GetRequiredService<Win32EventHost>());
        services.AddSingleton<IIdleDetector, Win32IdleDetector>();
        services.AddSingleton<IStartupManager, RegistryStartupManager>();
        services.AddSingleton<IWindowBlocker, Win32WindowBlocker>();

        services.AddSingleton<IInsightsService, Milestone1InsightsService>();
        services.AddSingleton<UsageAnalyticsService>();
        services.AddSingleton<PredictiveAnalyticsService>();
        services.AddSingleton<GamificationService>();
        services.AddSingleton<InsightsHubOrchestrator>();
        services.AddSingleton<IUsageTracker, UsageTrackingEngine>();

        services.AddSingleton<ThemeService>();
        services.AddSingleton<AppIconService>();
        services.AddSingleton<TrayIconService>();
        services.AddSingleton<INotificationService>(sp => sp.GetRequiredService<TrayIconService>());
        services.AddSingleton<IFocusManager, FocusSessionManager>();
        services.AddSingleton<IWellbeingMonitor, WellbeingMonitorService>();
        services.AddSingleton<IBrowserBridgeService, BrowserBridgeServer>();

        // One DI scope per opened MainWindow ensures all ViewModels and UI resources are disposed and reclaimed on close.
        services.AddScoped<OverviewViewModel>();
        services.AddScoped<ScreenTimeViewModel>();
        services.AddScoped<ApplicationsViewModel>();
        services.AddScoped<WebsitesViewModel>();
        services.AddScoped<FocusViewModel>();
        services.AddScoped<LimitsViewModel>();
        services.AddScoped<BreaksViewModel>();
        services.AddScoped<InsightsViewModel>();
        services.AddScoped<SettingsViewModel>();
        services.AddScoped<MainViewModel>();
        services.AddScoped<MainWindow>();
    }

    private void StartSingleInstanceListener()
    {
        _ipcWatchCts = new CancellationTokenSource();
        var ct = _ipcWatchCts.Token;
        _ipcWatchTask = Task.Run(() =>
        {
            while (!ct.IsCancellationRequested && _showWindowEvent is not null)
            {
                var signaled = WaitHandle.WaitAny([_showWindowEvent, ct.WaitHandle]);
                if (signaled == 0)
                {
                    Dispatcher.BeginInvoke(() => _ = ShowOrCreateWindowAsync());
                }
            }
        }, ct);
    }

    private void StartPeriodicMaintenanceLoop()
    {
        if (_serviceProvider is null || _maintenanceCts is not null)
            return;

        var cts = new CancellationTokenSource();
        _maintenanceCts = cts;
        var provider = _serviceProvider;
        _maintenanceTask = Task.Run(() => RunPeriodicMaintenanceLoopAsync(provider, cts.Token));
    }

    private static async Task RunPeriodicMaintenanceLoopAsync(IServiceProvider provider, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(6));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await RunMaintenanceCycleAsync(provider, ct: ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Database", "PeriodicMaintenance", "Background maintenance loop stopped unexpectedly.", ex);
        }
    }

    internal static async Task RunMaintenanceCycleAsync(
        IServiceProvider provider,
        DateTime? localNowOverride = null,
        CancellationToken ct = default)
    {
        var repo = provider.GetService<IUsageRepository>();
        var settingsService = provider.GetService<ISettingsService>();
        var dbOptions = provider.GetService<DatabaseOptions>();
        if (repo is null || settingsService is null)
            return;

        MindTrack.Core.Models.UserSettings settings;
        try
        {
            settings = await settingsService.GetCurrentAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Database", "MaintenanceSettings", "Failed loading settings for maintenance cycle.", ex);
            return;
        }

        // Never create local backup copies before explicit user onboarding consent.
        if (!settings.HasCompletedOnboarding)
            return;

        var localNow = localNowOverride ?? DateTime.Now;
        if (settings.AutoBackupEnabled && dbOptions is { } backupOptions)
        {
            await EnsureDailyBackupAsync(repo, backupOptions, localNow, ct).ConfigureAwait(false);
        }

        if (settings.DataRetentionDays is >= 7 and < 3650)
        {
            var cutoff = DateOnly.FromDateTime(localNow).AddDays(-settings.DataRetentionDays);
            var purged = await PurgeExpiredHistorySafeAsync(repo, cutoff, ct).ConfigureAwait(false);
            if (purged > 0)
            {
                provider.GetService<IUsageTracker>()?.InvalidateAppCache();
            }
        }
    }

    private static async Task EnsureDailyBackupAsync(IUsageRepository repo, DatabaseOptions options, DateTime localNow, CancellationToken ct = default)
    {
        try
        {
            var backupDir = options.BackupDirectory;
            if (System.IO.Directory.Exists(backupDir))
            {
                var todayPrefix = $"mindtrack-backup-{localNow:yyyyMMdd}";
                if (System.IO.Directory.GetFiles(backupDir, $"{todayPrefix}*.db").Length > 0)
                    return;
            }
            await repo.CreateDatabaseBackupAsync(backupDir, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            MindTrack.Core.Services.MindTrackLogger.Warning("Database", "AutoBackup", "Automatic maintenance backup failed.", ex);
        }
    }

    private static async Task<int> PurgeExpiredHistorySafeAsync(IUsageRepository repo, DateOnly cutoff, CancellationToken ct = default)
    {
        try
        {
            var result = await repo.PurgeHistoryOlderThanWithResultAsync(cutoff, ct).ConfigureAwait(false);
            if (!result.Success)
            {
                MindTrackLogger.Warning("Database", "RetentionPurge", $"Data retention cleanup failed: {result.ErrorMessage}");
                return 0;
            }
            return result.OrphanedAppsDeleted;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            MindTrack.Core.Services.MindTrackLogger.Warning("Database", "RetentionPurge", "Data retention cleanup failed.", ex);
            return 0;
        }
    }

    private void OnAppSessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        if (_isShuttingDown || _serviceProvider is null)
            return;

        // Flush and pause cleanly on WM_QUERYENDSESSION without tearing down singletons yet, so if Windows
        // or the user cancels logoff/shutdown, TYME stays healthy and can resume rather than wedging in zombie state.
        var provider = _serviceProvider;
        try
        {
            var flushTask = Task.Run(async () =>
            {
                var tracker = provider.GetService<IUsageTracker>();
                if (tracker is not null)
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(2000));
                    await tracker.PauseForMaintenanceAsync(cts.Token).ConfigureAwait(false);
                }

                if (provider.GetService<IFocusManager>() is { } focusMgr)
                {
                    using var fCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
                    await focusMgr.FlushCheckpointAsync(fCts.Token).ConfigureAwait(false);
                }
            });

            if (!flushTask.Wait(TimeSpan.FromMilliseconds(2800)))
            {
                MindTrackLogger.Warning("App", "SessionEnding", "Session-ending checkpoint wait reached 2.8s OS query budget.");
            }
        }
        catch (Exception ex)
        {
            LogException("SessionEnding", ex);
        }

        // If Windows logoff is vetoed and the process stays alive, resume tracking automatically once UI idles.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
            if (_isShuttingDown || _serviceProvider is null || !_backendStarted)
                return;

            try
            {
                var tracker = _serviceProvider.GetService<IUsageTracker>();
                if (tracker is not null)
                    await tracker.ResumeFromMaintenanceAsync().ConfigureAwait(true);
            }
            catch (Exception resumeEx)
            {
                LogException("SessionEndingAbortResume", resumeEx);
            }
        });
    }

    internal sealed record ShutdownPersistenceResult(
        bool PersistedToDatabase,
        bool PreservedInJournal,
        bool DataPreserved,
        Core.Models.FlushResult? TrackerResult,
        IReadOnlyList<string> ComponentErrors);

    internal static async Task StopBackendServicesAsync(IServiceProvider provider)
    {
        await StopBackendServicesWithResultAsync(provider).ConfigureAwait(false);
    }

    internal static async Task<ShutdownPersistenceResult> StopBackendServicesWithResultAsync(
        IServiceProvider provider,
        TimeSpan? trackerStopTimeout = null)
    {
        var errors = new List<string>();
        Core.Models.FlushResult? trackerResult = null;
        var dataPreserved = true;

        // Flush and stop the usage tracker first using a bounded cancellation budget so OS shutdown
        // still gives the recovery journal time to commit if SQLite is blocked.
        var tracker = provider.GetService<IUsageTracker>();
        if (tracker is not null)
        {
            using var stopCts = trackerStopTimeout is TimeSpan timeout && timeout > TimeSpan.Zero
                ? new CancellationTokenSource(timeout)
                : new CancellationTokenSource();
            try
            {
                trackerResult = await tracker.StopWithResultAsync(stopCts.Token).ConfigureAwait(false);
                if (!trackerResult.IsSuccess)
                {
                    dataPreserved = trackerResult.JournaledToDisk;
                    MindTrackLogger.Error(
                        "App",
                        "ShutdownTracker",
                        $"Tracker shutdown persistence reported {trackerResult.Status} (journaled={trackerResult.JournaledToDisk}): {trackerResult.ErrorMessage}");
                    errors.Add($"Tracker:{trackerResult.Status}:{trackerResult.ErrorMessage}");
                }
            }
            catch (Exception ex)
            {
                trackerResult = tracker.LastFlushResult;
                dataPreserved = trackerResult.IsSuccess || trackerResult.JournaledToDisk;
                errors.Add($"TrackerException:{ex.Message}");
                MindTrackLogger.Warning("App", "ShutdownTracker", "Failed stopping usage tracker cleanly on shutdown.", ex);
            }
        }

        var focusManager = provider.GetService<IFocusManager>();
        if (focusManager is not null)
        {
            try
            {
                await focusManager.StopFocusAsync(completed: false).ConfigureAwait(false);
                await focusManager.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                errors.Add($"FocusManager:{ex.Message}");
                MindTrackLogger.Warning("App", "ShutdownFocus", "Failed stopping focus manager cleanly on shutdown.", ex);
            }
        }

        var browserBridge = provider.GetService<IBrowserBridgeService>();
        if (browserBridge is not null)
        {
            try
            {
                await browserBridge.StopAsync().ConfigureAwait(false);
                await browserBridge.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                errors.Add($"BrowserBridge:{ex.Message}");
                MindTrackLogger.Warning("App", "ShutdownBridge", "Failed stopping browser bridge cleanly on shutdown.", ex);
            }
        }

        var wellbeingMonitor = provider.GetService<IWellbeingMonitor>();
        if (wellbeingMonitor is not null)
        {
            try
            {
                await wellbeingMonitor.StopAsync().ConfigureAwait(false);
                await wellbeingMonitor.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                errors.Add($"WellbeingMonitor:{ex.Message}");
                MindTrackLogger.Warning("App", "ShutdownWellbeing", "Failed stopping wellbeing monitor cleanly on shutdown.", ex);
            }
        }

        if (tracker is not null)
        {
            // Only attempt extra exit report SQLite writes when tracker persistence actually succeeded.
            if (trackerResult is null || trackerResult.IsSuccess)
            {
                try
                {
                    var today = DateOnly.FromDateTime(DateTime.Now);
                    var snapshot = await tracker.GetDashboardSnapshotAsync(today).ConfigureAwait(false);
                    if (snapshot.TotalActiveSeconds > 0)
                    {
                        var orchestrator = provider.GetService<InsightsHubOrchestrator>();
                        if (orchestrator is not null)
                            await orchestrator.BuildHubReportAsync(today, snapshot).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    MindTrackLogger.Warning("App", "ShutdownScore", "Best-effort wellbeing score persistence on exit failed.", ex);
                }
            }

            try
            {
                await tracker.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                errors.Add($"TrackerDispose:{ex.Message}");
                MindTrackLogger.Warning("App", "ShutdownTracker", "Failed disposing usage tracker cleanly on shutdown.", ex);
            }
        }

        var eventHost = provider.GetService<Win32EventHost>();
        if (eventHost is not null)
        {
            try
            {
                eventHost.Dispose();
            }
            catch (Exception ex)
            {
                errors.Add($"Win32EventHost:{ex.Message}");
                MindTrackLogger.Warning("App", "ShutdownEventHost", "Failed disposing Win32 event host cleanly on shutdown.", ex);
            }
        }

        var persistedDb = trackerResult is null || trackerResult.IsSuccess;
        var preservedJournal = trackerResult is { IsSuccess: false, JournaledToDisk: true };
        return new ShutdownPersistenceResult(persistedDb, preservedJournal, dataPreserved, trackerResult, errors);
    }

    private async Task ShutdownApplicationAsync()
    {
        if (_isShuttingDown)
            return;
        _isShuttingDown = true;

        if (_ipcWatchCts is not null)
        {
            _ipcWatchCts.Cancel();
            if (_ipcWatchTask is not null)
            {
                try { await _ipcWatchTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { /* Expected on shutdown. */ }
                _ipcWatchTask = null;
            }
            _ipcWatchCts.Dispose();
            _ipcWatchCts = null;
        }

        if (_maintenanceCts is not null)
        {
            _maintenanceCts.Cancel();
            if (_maintenanceTask is not null)
            {
                try { await _maintenanceTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { /* Expected on shutdown. */ }
                _maintenanceTask = null;
            }
            _maintenanceCts.Dispose();
            _maintenanceCts = null;
        }

        if (_startupMaintenanceTask is not null)
        {
            try { await _startupMaintenanceTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { /* Best-effort startup maintenance settle. */ }
            _startupMaintenanceTask = null;
        }

        if (_serviceProvider is not null)
        {
            if (_activeWindow is not null)
            {
                _activeWindow.Close();
                _activeWindow = null;
            }

            _activeViewModel?.Dispose();
            _activeViewModel = null;
            _activeWindowScope?.Dispose();
            _activeWindowScope = null;

            var tray = _serviceProvider.GetService<TrayIconService>();
            tray?.Dispose();

            var shutdownRes = await StopBackendServicesWithResultAsync(_serviceProvider, TimeSpan.FromSeconds(6));
            if (!shutdownRes.DataPreserved)
            {
                MindTrackLogger.Error(
                    "App",
                    "ShutdownDataLoss",
                    $"Application shutdown exited without database flush OR recovery journal backup: {shutdownRes.TrackerResult?.ErrorMessage}");
            }

            await _serviceProvider.DisposeAsync();
            _serviceProvider = null;
        }

        _showWindowEvent?.Dispose();
        _showWindowEvent = null;

        if (_ownsMutex && _singleInstanceMutex is not null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); }
            catch (ApplicationException) { /* Not owned on shutdown thread. */ }
            _ownsMutex = false;
        }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
        Shutdown(0);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        var provider = _serviceProvider;
        if (_backendStarted && !_isShuttingDown && provider is not null &&
            Interlocked.Exchange(ref _emergencyStopSignaled, 1) == 0)
        {
            try
            {
                Task.Run(() => StopBackendServicesWithResultAsync(provider, TimeSpan.FromSeconds(3))).Wait(TimeSpan.FromSeconds(4));
            }
            catch (Exception ex)
            {
                LogException("OnExitFallback", ex);
            }
        }
        base.OnExit(e);
    }

    private void RegisterExceptionHandlers()
    {
        var recentUiErrors = 0;
        var lastUiErrorUtc = DateTimeOffset.MinValue;
        var lastCommandErrorUtc = DateTimeOffset.MinValue;

        AsyncRelayCommand.UnhandledExceptionHandler = _ =>
        {
            var now = DateTimeOffset.UtcNow;
            if ((now - lastCommandErrorUtc) < TimeSpan.FromSeconds(5))
                return;
            lastCommandErrorUtc = now;

            Dispatcher.BeginInvoke(() =>
            {
                MessageBox.Show(
                    "That action could not be completed. Details were saved to the local diagnostic log (Settings -> Open Diagnostic Logs).",
                    $"{BrandInfo.ProductName} Action Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            });
        };

        DispatcherUnhandledException += (_, args) =>
        {
            LogException("DispatcherUnhandledException", args.Exception);

            var now = DateTimeOffset.UtcNow;
            recentUiErrors = (now - lastUiErrorUtc) <= TimeSpan.FromSeconds(10)
                ? recentUiErrors + 1
                : 1;
            lastUiErrorUtc = now;

            if (IsFatalException(args.Exception) || recentUiErrors > 3)
            {
                args.Handled = false;
                MessageBox.Show(
                    $"{BrandInfo.ProductName} encountered a critical unexpected error and needs to close.\n\nDiagnostic details were written to the local logs folder (Settings -> Open Diagnostic Logs).",
                    $"{BrandInfo.ProductName} Critical Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                LogException("AppDomainUnhandledException", ex);

            var provider = _serviceProvider;
            if (args.IsTerminating && _backendStarted && !_isShuttingDown && provider is not null &&
                Interlocked.Exchange(ref _emergencyStopSignaled, 1) == 0)
            {
                try
                {
                    Task.Run(() => StopBackendServicesWithResultAsync(provider, TimeSpan.FromMilliseconds(1500))).Wait(TimeSpan.FromSeconds(2));
                }
                catch (Exception emergencyEx)
                {
                    LogException("EmergencyShutdown", emergencyEx);
                }
            }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogException("UnobservedTaskException", args.Exception);
            args.SetObserved();
        };
    }

    private static bool IsFatalException(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is OutOfMemoryException
                or StackOverflowException
                or AccessViolationException
                or AppDomainUnloadedException
                or BadImageFormatException
                or InvalidProgramException)
            {
                return true;
            }
        }
        return false;
    }

    private static void EnsurePrivateDataDirectoryAcl(DatabaseOptions dbOptions)
    {
        try
        {
            var userSid = WindowsIdentity.GetCurrent().User;
            if (userSid is null)
                return;

            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

            var dataRoot = Path.GetDirectoryName(dbOptions.DatabasePath);
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(dataRoot))
            {
                targets.Add(dataRoot);
                targets.Add(Path.Combine(dataRoot, "logs"));
                targets.Add(Path.Combine(dataRoot, "recovery"));
                targets.Add(Path.Combine(dataRoot, "cache"));
            }
            if (!string.IsNullOrWhiteSpace(dbOptions.BackupDirectory))
                targets.Add(dbOptions.BackupDirectory);

            foreach (var dir in targets)
            {
                Directory.CreateDirectory(dir);
                var di = new DirectoryInfo(dir);
                var security = di.GetAccessControl();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                foreach (FileSystemAccessRule existingRule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                {
                    security.RemoveAccessRuleSpecific(existingRule);
                }

                const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
                security.AddAccessRule(new FileSystemAccessRule(userSid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
                security.AddAccessRule(new FileSystemAccessRule(systemSid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
                security.AddAccessRule(new FileSystemAccessRule(adminSid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
                di.SetAccessControl(security);
            }
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("App", "DataDirectoryAcl", "Could not harden local data directory permissions.", ex);
        }
    }

    private static void LogException(string source, Exception ex)
    {
        MindTrack.Core.Services.MindTrackLogger.Error("App", source, ex.Message, ex);
    }
}
