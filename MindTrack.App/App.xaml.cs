using System.Diagnostics;
using System.Runtime.InteropServices;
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
    private const string MutexName = "Global\\MindTrack_SingleInstance_Mutex";
    private const string ShowEventName = "MindTrack_SingleInstance_ShowEvent";

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

    private ServiceProvider? _serviceProvider;
    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _showWindowEvent;
    private CancellationTokenSource? _ipcWatchCts;
    private MainWindow? _activeWindow;
    private MainViewModel? _activeViewModel;
    private bool _isShuttingDown;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        RegisterExceptionHandlers();

        _singleInstanceMutex = new Mutex(true, MutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            try
            {
                using var existingEvent = EventWaitHandle.OpenExisting(ShowEventName);
                existingEvent.Set();
            }
            catch
            {
                // Ignore if primary instance is still initializing.
            }
            Shutdown(0);
            return;
        }

        _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);

        var services = new ServiceCollection();
        ConfigureServices(services);
        _serviceProvider = services.BuildServiceProvider();

        try
        {
            var usageRepo = _serviceProvider.GetRequiredService<IUsageRepository>();
            await usageRepo.InitializeAsync();

            var settingsRepo = _serviceProvider.GetRequiredService<ISettingsRepository>();
            var settings = await settingsRepo.GetSettingsAsync();

            var themeService = _serviceProvider.GetRequiredService<ThemeService>();
            themeService.ApplyTheme(settings.ThemeMode);

            if (settings.AutoBackupEnabled)
            {
                _ = EnsureDailyBackupAsync(usageRepo, _serviceProvider.GetRequiredService<DatabaseOptions>());
            }

            if (settings.DataRetentionDays is >= 7 and < 3650)
            {
                var cutoff = DateOnly.FromDateTime(DateTime.Now).AddDays(-settings.DataRetentionDays);
                _ = usageRepo.PurgeHistoryOlderThanAsync(cutoff);
            }

            var tracker = _serviceProvider.GetRequiredService<IUsageTracker>();
            await tracker.StartAsync();

            var trayService = _serviceProvider.GetRequiredService<TrayIconService>();
            trayService.Initialize();

            var wellbeingMonitor = _serviceProvider.GetRequiredService<IWellbeingMonitor>();
            await wellbeingMonitor.StartAsync();

            var browserBridge = _serviceProvider.GetRequiredService<IBrowserBridgeService>();
            await browserBridge.StartAsync();
            trayService.OpenRequested += (_, _) => Dispatcher.BeginInvoke(() => _ = ShowOrCreateWindowAsync());
            trayService.ViewScreenTimeRequested += (_, _) => Dispatcher.BeginInvoke(() => _ = ShowOrCreateWindowAsync(NavPage.Overview));
            trayService.StartFocusRequested += (_, _) => Dispatcher.BeginInvoke(() => _ = ShowOrCreateWindowAsync(NavPage.Focus));
            trayService.PauseResumeRequested += (_, _) => Dispatcher.BeginInvoke(async () =>
            {
                if (tracker.IsPaused)
                    await tracker.ResumeAsync();
                else
                    await tracker.PauseAsync();

                if (_activeViewModel is not null)
                    await _activeViewModel.Overview.RefreshAsync();

                await RefreshBackgroundTrayAsync(tracker, trayService);
            });
            trayService.ExitRequested += (_, _) => Dispatcher.BeginInvoke(async () => await ShutdownApplicationAsync());

            tracker.UsageDataFlushed += (_, _) =>
                Dispatcher.BeginInvoke(() => _ = RefreshBackgroundTrayAsync(tracker, trayService));

            await RefreshBackgroundTrayAsync(tracker, trayService);
            StartSingleInstanceListener();

            var startMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
            if (!startMinimized)
            {
                await ShowOrCreateWindowAsync();
            }
            else
            {
                TrimWorkingSet();
            }
        }
        catch (Exception ex)
        {
            LogException("OnStartup", ex);
            MessageBox.Show(
                $"MindTrack failed to start:\n\n{ex.Message}",
                "MindTrack Startup Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            await ShutdownApplicationAsync();
        }
    }

    private async Task ShowOrCreateWindowAsync(NavPage? targetPage = null)
    {
        if (_serviceProvider is null || _isShuttingDown)
            return;

        if (_activeWindow is null)
        {
            _activeViewModel = _serviceProvider.GetRequiredService<MainViewModel>();
            await _activeViewModel.InitializeAsync();

            var window = _serviceProvider.GetRequiredService<MainWindow>();
            _activeWindow = window;
            MainWindow = window;

            window.Closed += async (_, _) =>
            {
                var minimizeToTray = window.MinimizeToTrayOnClose;
                _activeWindow = null;
                _activeViewModel = null;
                MainWindow = null;

                if (_isShuttingDown)
                    return;

                if (minimizeToTray)
                {
                    TrimWorkingSet();
                }
                else
                {
                    await ShutdownApplicationAsync();
                }
            };

            window.Show();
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

    private static async Task RefreshBackgroundTrayAsync(IUsageTracker tracker, TrayIconService trayService)
    {
        try
        {
            var snapshot = await tracker.GetDashboardSnapshotAsync(DateOnly.FromDateTime(DateTime.Now));
            var activeStr = DurationFormatter.FormatCompact(snapshot.TotalActiveSeconds);
            var stateTag = tracker.IsPaused ? "Paused" : "Active";
            trayService.UpdateStatus(
                $"MindTrack — Today: {activeStr} ({stateTag})",
                $"{activeStr} active",
                tracker.IsPaused);
        }
        catch
        {
            // Keep tray updates resilient.
        }
    }

    private static void TrimWorkingSet()
    {
        GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
        try
        {
            using var proc = Process.GetCurrentProcess();
            SetProcessWorkingSetSize(proc.Handle, new IntPtr(-1), new IntPtr(-1));
        }
        catch
        {
            // Best-effort memory trim.
        }
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton(new DatabaseOptions());
        services.AddSingleton<SqliteConnectionFactory>();
        services.AddSingleton<IUsageRepository, SqliteUsageRepository>();
        services.AddSingleton<ISettingsRepository, SqliteSettingsRepository>();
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

        // Transient UI views/viewmodels allow releasing SkiaSharp/WPF visual memory when minimized to tray.
        services.AddTransient<OverviewViewModel>();
        services.AddTransient<ScreenTimeViewModel>();
        services.AddTransient<ApplicationsViewModel>();
        services.AddTransient<WebsitesViewModel>();
        services.AddTransient<FocusViewModel>();
        services.AddTransient<LimitsViewModel>();
        services.AddTransient<BreaksViewModel>();
        services.AddTransient<InsightsViewModel>();
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<MainViewModel>();
        services.AddTransient<MainWindow>();
    }

    private void StartSingleInstanceListener()
    {
        _ipcWatchCts = new CancellationTokenSource();
        var ct = _ipcWatchCts.Token;
        Task.Run(() =>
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

    private static async Task EnsureDailyBackupAsync(IUsageRepository repo, DatabaseOptions options)
    {
        try
        {
            var backupDir = options.BackupDirectory;
            if (System.IO.Directory.Exists(backupDir))
            {
                var todayPrefix = $"mindtrack-backup-{DateTime.Now:yyyyMMdd}";
                if (System.IO.Directory.GetFiles(backupDir, $"{todayPrefix}*.db").Length > 0)
                    return;
            }
            await repo.CreateDatabaseBackupAsync(backupDir);
        }
        catch
        {
            // Best-effort startup backup.
        }
    }

    private async Task ShutdownApplicationAsync()
    {
        if (_isShuttingDown)
            return;
        _isShuttingDown = true;

        _ipcWatchCts?.Cancel();
        _ipcWatchCts?.Dispose();
        _ipcWatchCts = null;

        if (_serviceProvider is not null)
        {
            if (_activeWindow is not null)
            {
                _activeWindow.Close();
                _activeWindow = null;
            }

            _activeViewModel?.Dispose();
            _activeViewModel = null;

            var focusManager = _serviceProvider.GetService<IFocusManager>();
            if (focusManager is not null)
            {
                await focusManager.StopFocusAsync(completed: false);
                await focusManager.DisposeAsync();
            }

            var browserBridge = _serviceProvider.GetService<IBrowserBridgeService>();
            if (browserBridge is not null)
            {
                await browserBridge.StopAsync();
                await browserBridge.DisposeAsync();
            }

            var wellbeingMonitor = _serviceProvider.GetService<IWellbeingMonitor>();
            if (wellbeingMonitor is not null)
            {
                await wellbeingMonitor.StopAsync();
                await wellbeingMonitor.DisposeAsync();
            }

            var tray = _serviceProvider.GetService<TrayIconService>();
            tray?.Dispose();

            var tracker = _serviceProvider.GetService<IUsageTracker>();
            if (tracker is not null)
            {
                await tracker.StopAsync();
                await tracker.DisposeAsync();
            }

            var eventHost = _serviceProvider.GetService<Win32EventHost>();
            eventHost?.Dispose();

            _serviceProvider.Dispose();
            _serviceProvider = null;
        }

        _showWindowEvent?.Dispose();
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        Shutdown(0);
    }

    private void RegisterExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            LogException("DispatcherUnhandledException", args.Exception);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                LogException("AppDomainUnhandledException", ex);
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogException("UnobservedTaskException", args.Exception);
            args.SetObserved();
        };
    }

    private static void LogException(string source, Exception ex)
    {
        try
        {
            var envDir = Environment.GetEnvironmentVariable("MINDTRACK_DATA_DIR");
            var dir = !string.IsNullOrWhiteSpace(envDir)
                ? envDir
                : System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "MindTrack");
            System.IO.Directory.CreateDirectory(dir);
            var logPath = System.IO.Path.Combine(dir, "mindtrack-errors.log");
            var entry = $"[{DateTimeOffset.Now:O}] [{source}] {ex}{Environment.NewLine}";
            System.IO.File.AppendAllText(logPath, entry);
        }
        catch
        {
            // Ignore logging failures.
        }
    }
}
