using System.Diagnostics;
using MindTrack.App.ViewModels;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;
using MindTrack.Data.Database;
using MindTrack.Data.Repositories;
using MindTrack.Intelligence;
using MindTrack.Intelligence.Analytics;
using MindTrack.Tracking.IdleDetection;
using MindTrack.Tracking.SessionManager;
using MindTrack.Tracking.WindowsIntegration;
using Xunit;

namespace MindTrack.Tests;

public sealed class ProductionHardeningRound2Tests : IDisposable
{
    private readonly string _tempDir;

    public ProductionHardeningRound2Tests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"MindTrackHardening2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task DualInterfaceEventHost_WhenTryStartFails_DoesNotDoubleStartAndEntersFallbackRecoveryMode()
    {
        var dbPath = Path.Combine(_tempDir, "dual_host.db");
        var options = new DatabaseOptions(dbPath, Path.Combine(_tempDir, "backups"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        await usageRepo.InitializeAsync();
        await settingsRepo.SaveSettingsAsync(new UserSettings
        {
            HasCompletedOnboarding = true,
            TrackingEnabled = true,
            IdleThresholdSeconds = 120
        });

        var dualHost = new DualInterfaceFaultingHost
        {
            Foreground = new ForegroundAppInfo(100, "notepad.exe", "Notepad", null, DateTimeOffset.UtcNow)
        };

        await using var engine = new UsageTrackingEngine(
            dualHost,
            new AlwaysActiveIdleDetector(),
            dualHost,
            usageRepo,
            settingsRepo,
            new Milestone1InsightsService());

        // Must NOT throw InvalidOperationException from double-starting Start() after TryStart() failed.
        await engine.StartAsync();

        Assert.Equal(1, dualHost.TryStartCalls);
        Assert.Equal(0, dualHost.StartCalls);
        Assert.Equal(TrackingState.Recovering, engine.CurrentState);

        await engine.StopAsync();
        Assert.Equal(1, dualHost.StopCalls);
    }

    [Fact]
    public async Task UsageTrackingEngine_WhenPartialStartFails_RollsBackSubscriptionsAndMonitor()
    {
        var dbPath = Path.Combine(_tempDir, "rollback.db");
        var options = new DatabaseOptions(dbPath, Path.Combine(_tempDir, "backups_rb"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        await usageRepo.InitializeAsync();
        await settingsRepo.SaveSettingsAsync(new UserSettings
        {
            HasCompletedOnboarding = true,
            TrackingEnabled = true
        });

        var fg = new HealthySeparateForegroundMonitor();
        var throwingSys = new ThrowingSystemEventMonitor();

        await using var engine = new UsageTrackingEngine(
            fg,
            new AlwaysActiveIdleDetector(),
            throwingSys,
            usageRepo,
            settingsRepo,
            new Milestone1InsightsService());

        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.StartAsync());

        Assert.Equal(TrackingState.Error, engine.CurrentState);
        Assert.Equal(0, fg.SubscribedForegroundHandlers);
        Assert.Equal(0, throwingSys.SubscribedLockHandlers);
        Assert.True(fg.Stopped);

        // StopAsync after failed StartAsync must complete safely without leaving stray state.
        await engine.StopAsync();
        Assert.Equal(TrackingState.Stopped, engine.CurrentState);
    }

    [Fact]
    public async Task Win32IdleDetector_WhenInputApiFails_ReturnsMeasurementUnavailableAndDoesNotCountActiveTime()
    {
        var probe = new FailingInputProbe();
        var detector = new Win32IdleDetector(probe);

        var eval = detector.EvaluateIdle(TimeSpan.FromSeconds(120), keepActiveDuringMedia: true, foregroundPid: 1, foregroundExe: "vlc.exe");
        Assert.True(eval.MeasurementUnavailable);
        Assert.False(eval.IsIdle);
        Assert.False(eval.KeptActiveByMediaOrController);

        var dbPath = Path.Combine(_tempDir, "unknown_state.db");
        var options = new DatabaseOptions(dbPath, Path.Combine(_tempDir, "backups_unk"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        await usageRepo.InitializeAsync();
        await settingsRepo.SaveSettingsAsync(new UserSettings
        {
            HasCompletedOnboarding = true,
            TrackingEnabled = true,
            IdleThresholdSeconds = 120
        });

        var fg = new HealthySeparateForegroundMonitor
        {
            Current = new ForegroundAppInfo(101, "notepad.exe", "Notepad", null, DateTimeOffset.UtcNow)
        };
        var sys = new QuietSystemMonitor();

        await using var engine = new UsageTrackingEngine(
            fg,
            detector,
            sys,
            usageRepo,
            settingsRepo,
            new Milestone1InsightsService());

        await engine.StartAsync();
        Assert.Equal(TrackingState.Unknown, engine.CurrentState);

        var t0 = Stopwatch.GetTimestamp();
        await engine.RunBackgroundStepAsync(DateTimeOffset.UtcNow.AddSeconds(10), t0 + (10 * Stopwatch.Frequency));
        await engine.StopAsync();

        var totalToday = await engine.GetTodayTotalActiveSecondsAsync(DateOnly.FromDateTime(DateTime.Now));
        Assert.Equal(0, totalToday);
    }

    [Fact]
    public async Task AsyncRelayCommand_CatchesExceptionsRestoresIsExecutingAndIgnoresCancellation()
    {
        Exception? captured = null;
        var previousHandler = AsyncRelayCommand.UnhandledExceptionHandler;
        try
        {
            AsyncRelayCommand.UnhandledExceptionHandler = ex => captured = ex;

            var throwingCmd = new AsyncRelayCommand(() => Task.FromException(new InvalidOperationException("boom")));
            throwingCmd.Execute(null);
            await Task.Delay(50);

            Assert.NotNull(captured);
            Assert.IsType<InvalidOperationException>(captured);
            Assert.True(throwingCmd.CanExecute(null));

            captured = null;
            var cancelledCmd = new AsyncRelayCommand(() => Task.FromException(new OperationCanceledException()));
            cancelledCmd.Execute(null);
            await Task.Delay(50);

            Assert.Null(captured);
            Assert.True(cancelledCmd.CanExecute(null));
        }
        finally
        {
            AsyncRelayCommand.UnhandledExceptionHandler = previousHandler;
        }
    }

    [Fact]
    public void MindTrackLogger_SanitizeMessage_RedactsUrlsFileUrisUserDirsAndSecrets()
    {
        var input = @"Failed fetching https://secret.example.com/path?q=1 from file://C:/Users/alice/doc.txt under C:\Users\Alice\AppData with token=abc123&password=xyz";
        var sanitized = MindTrackLogger.SanitizeMessage(input);

        Assert.DoesNotContain("https://secret.example.com", sanitized);
        Assert.DoesNotContain("file://", sanitized);
        Assert.DoesNotContain(@"C:\Users\Alice", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("abc123", sanitized);
        Assert.DoesNotContain("xyz", sanitized);
        Assert.Contains("[redacted-url]", sanitized);
        Assert.Contains("[redacted-file-uri]", sanitized);
        Assert.Contains("[redacted-user-dir]", sanitized);
        Assert.Contains("token=[redacted]", sanitized);
        Assert.Contains("password=[redacted]", sanitized);
    }

    [Fact]
    public async Task SqliteUsageRepository_BackupVerifiesIntegrityAndPrunesPreRestoreBackups()
    {
        var dbPath = Path.Combine(_tempDir, "backup_ret.db");
        var backupDir = Path.Combine(_tempDir, "backups_ret");
        var options = new DatabaseOptions(dbPath, backupDir);
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        await usageRepo.InitializeAsync();

        var backupPath = await usageRepo.CreateDatabaseBackupAsync(backupDir);
        Assert.True(File.Exists(backupPath));

        for (var i = 0; i < 8; i++)
        {
            var fakePreRestore = Path.Combine(backupDir, $"mindtrack-pre-restore-2026010{i}-000000.db");
            File.WriteAllText(fakePreRestore, "dummy");
            File.SetLastWriteTimeUtc(fakePreRestore, DateTime.UtcNow.AddMinutes(-20 + i));
        }

        Assert.True(await usageRepo.RestoreFromBackupAsync(backupPath));
        Assert.True(File.Exists(dbPath));
        var preRestoreFiles = Directory.GetFiles(backupDir, "mindtrack-pre-restore-*.db");
        Assert.True(preRestoreFiles.Length <= 5, $"Expected <= 5 pre-restore backups retained, got {preRestoreFiles.Length}");
    }

    [Fact]
    public async Task CsvSanitizer_AndReportExporter_NeutralizeFormulaInjectionAndPreservePlainValues()
    {
        Assert.Equal("\"'=CMD|'/C calc'!A0\"", CsvSanitizer.EscapeCell("=CMD|'/C calc'!A0"));
        Assert.Equal("\"'+1+1\"", CsvSanitizer.EscapeCell("+1+1"));
        Assert.Equal("\"'-2+3\"", CsvSanitizer.EscapeCell("-2+3"));
        Assert.Equal("\"'@SUM(A1:A2)\"", CsvSanitizer.EscapeCell("@SUM(A1:A2)"));
        Assert.Equal("\"'\tcmd\"", CsvSanitizer.EscapeCell("\tcmd"));
        Assert.Equal("\"'  =1\"", CsvSanitizer.EscapeCell("  =1"));
        Assert.Equal("\"Normal \"\"App\"\"\"", CsvSanitizer.EscapeCell("Normal \"App\""));

        var report = new AnalyticsReport
        {
            FromDate = new DateOnly(2026, 12, 24),
            ToDate = new DateOnly(2026, 12, 24),
            Applications =
            [
                new AppAnalyticsSummary(
                    AppId: 1,
                    ExecutableName: "+evil.exe",
                    DisplayName: "=HYPERLINK(\"http://evil\",\"Click\")",
                    ExecutablePath: null,
                    Category: AppCategory.Neutral,
                    ActiveSeconds: 60,
                    IdleSeconds: 0,
                    SessionCount: 1,
                    LongestSessionSeconds: 60,
                    PercentageOfTotal: 100)
            ]
        };

        var csvPath = Path.Combine(_tempDir, "formula_safe.csv");
        await ReportExporter.ExportCsvAsync(report, csvPath);
        var content = await File.ReadAllTextAsync(csvPath);
        Assert.Contains("\"'=HYPERLINK(", content);
        Assert.Contains("\"'+evil.exe\"", content);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup contention.
        }
    }

    private sealed class DualInterfaceFaultingHost : IForegroundMonitor, ISystemEventMonitor
    {
        public ForegroundAppInfo? Foreground { get; set; }
        public int TryStartCalls { get; private set; }
        public int StartCalls { get; private set; }
        public int StopCalls { get; private set; }
        public bool IsHookActive => false;

        public event EventHandler<ForegroundAppInfo?>? ForegroundChanged { add { } remove { } }
        public event EventHandler<string>? HookFaulted { add { } remove { } }
        public event EventHandler<bool>? SessionLockChanged { add { } remove { } }
        public event EventHandler<bool>? PowerStateChanged { add { } remove { } }

        public bool TryStart(out string? error)
        {
            TryStartCalls++;
            error = "SetWinEventHook simulated failure";
            return false;
        }

        public void Start()
        {
            StartCalls++;
            throw new InvalidOperationException("Double start should not happen on shared host.");
        }

        public void Stop() => StopCalls++;
        public ForegroundAppInfo? GetCurrentForegroundApp() => Foreground;
        public void Dispose() => Stop();
    }

    private sealed class HealthySeparateForegroundMonitor : IForegroundMonitor
    {
        public int SubscribedForegroundHandlers { get; private set; }
        public ForegroundAppInfo? Current { get; set; }
        public bool Stopped { get; private set; }

        public event EventHandler<ForegroundAppInfo?>? ForegroundChanged
        {
            add { SubscribedForegroundHandlers++; }
            remove { SubscribedForegroundHandlers--; }
        }
        public event EventHandler<string>? HookFaulted { add { } remove { } }

        public bool TryStart(out string? error) { error = null; return true; }
        public void Start() { }
        public void Stop() => Stopped = true;
        public ForegroundAppInfo? GetCurrentForegroundApp() => Current;
        public void Dispose() => Stop();
    }

    private sealed class ThrowingSystemEventMonitor : ISystemEventMonitor
    {
        public int SubscribedLockHandlers { get; private set; }
        public event EventHandler<bool>? SessionLockChanged
        {
            add { SubscribedLockHandlers++; }
            remove { SubscribedLockHandlers--; }
        }
        public event EventHandler<bool>? PowerStateChanged { add { } remove { } }
        public void Start() => throw new InvalidOperationException("System monitor failed");
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class QuietSystemMonitor : ISystemEventMonitor
    {
        public event EventHandler<bool>? SessionLockChanged { add { } remove { } }
        public event EventHandler<bool>? PowerStateChanged { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class AlwaysActiveIdleDetector : IIdleDetector
    {
        public TimeSpan GetTimeSinceLastInput() => TimeSpan.Zero;
        public bool IsIdle(TimeSpan threshold) => false;
    }

    private sealed class FailingInputProbe : IIdleSystemProbe
    {
        public bool TryGetTimeSinceLastInput(out TimeSpan elapsed)
        {
            elapsed = TimeSpan.Zero;
            return false;
        }
        public long GetMonotonicTicks() => Stopwatch.GetTimestamp();
        public bool TryGetNotificationState(out NativeMethods.QUERY_USER_NOTIFICATION_STATE state)
        {
            state = NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_ACCEPTS_NOTIFICATIONS;
            return true;
        }
        public bool TryGetForegroundWindowMetrics(out ForegroundWindowMetrics metrics)
        {
            metrics = default;
            return false;
        }
        public bool IsForegroundAudioPlaying(int foregroundPid, string? foregroundExe) => true;
        public bool IsControllerRecentlyActive(TimeSpan threshold, out bool physicallyMovedRecently)
        {
            physicallyMovedRecently = false;
            return false;
        }
    }
}
