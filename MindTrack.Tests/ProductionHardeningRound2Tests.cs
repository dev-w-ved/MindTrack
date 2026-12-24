using System.Diagnostics;
using MindTrack.App.ViewModels;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;
using MindTrack.Data.Database;
using MindTrack.Data.Repositories;
using MindTrack.Intelligence;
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
        _tempDir = Path.Combine(Path.GetTempPath(), $"MindTrackHardeningR2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task DualInterfaceEventHost_WhenTryStartFails_DoesNotDoubleStartAndEntersFallbackRecoveryMode()
    {
        var options = new DatabaseOptions(Path.Combine(_tempDir, "dual_host.db"), Path.Combine(_tempDir, "dual_bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        await usageRepo.InitializeAsync();
        await settingsRepo.SaveSettingsAsync(new UserSettings { HasCompletedOnboarding = true, TrackingEnabled = true });

        var dualMonitor = new DualInterfaceTestMonitor { TryStartResult = false };
        var idle = new ControllableIdleDetector { Available = true, IdleDuration = TimeSpan.Zero };

        await using var engine = new UsageTrackingEngine(
            dualMonitor,
            idle,
            dualMonitor,
            usageRepo,
            settingsRepo,
            new Milestone1InsightsService());

        await engine.StartAsync();

        Assert.Equal(1, dualMonitor.TryStartCalls);
        Assert.Equal(0, dualMonitor.DirectStartCalls);
        Assert.Equal(TrackingState.Recovering, engine.CurrentState);

        // Calling StartAsync again while started must be idempotent.
        await engine.StartAsync();
        Assert.Equal(1, dualMonitor.TryStartCalls);
        Assert.Equal(0, dualMonitor.DirectStartCalls);

        await engine.StopAsync();
        Assert.Equal(TrackingState.Stopped, engine.CurrentState);
        Assert.True(dualMonitor.StopCalls >= 1);
    }

    [Fact]
    public async Task UsageTrackingEngine_WhenPartialStartFails_RollsBackSubscriptionsAndMonitor()
    {
        var options = new DatabaseOptions(Path.Combine(_tempDir, "partial_start.db"), Path.Combine(_tempDir, "partial_bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        await usageRepo.InitializeAsync();
        await settingsRepo.SaveSettingsAsync(new UserSettings { HasCompletedOnboarding = true, TrackingEnabled = true });

        var dualMonitor = new DualInterfaceTestMonitor { TryStartResult = true, ThrowOnGetForeground = true };
        var idle = new ControllableIdleDetector();

        await using var engine = new UsageTrackingEngine(
            dualMonitor,
            idle,
            dualMonitor,
            usageRepo,
            settingsRepo,
            new Milestone1InsightsService());

        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.StartAsync());

        Assert.Equal(0, dualMonitor.ForegroundSubscriberCount);
        Assert.Equal(0, dualMonitor.LockSubscriberCount);
        Assert.True(dualMonitor.StopCalls >= 1);
        Assert.Equal(TrackingState.Stopped, engine.CurrentState);

        // StopAsync after failed StartAsync must succeed safely.
        await engine.StopAsync();
    }

    [Fact]
    public async Task Win32IdleDetector_WhenInputApiFails_ReturnsMeasurementUnavailableAndDoesNotCountActiveTime()
    {
        var probe = new FailingIdleProbe();
        var detector = new Win32IdleDetector(probe);

        var eval = detector.EvaluateIdle(TimeSpan.FromMinutes(2), keepActiveDuringMedia: true, 123, "code.exe");
        Assert.True(eval.MeasurementUnavailable);
        Assert.True(eval.IsIdle);
        Assert.False(eval.KeptActiveByMediaOrController);

        var options = new DatabaseOptions(Path.Combine(_tempDir, "idle_fail.db"), Path.Combine(_tempDir, "idle_fail_bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        await usageRepo.InitializeAsync();
        await settingsRepo.SaveSettingsAsync(new UserSettings { HasCompletedOnboarding = true, TrackingEnabled = true });

        var fg = new DualInterfaceTestMonitor
        {
            TryStartResult = true,
            Current = new ForegroundAppInfo(123, "code.exe", "VS Code", null, DateTimeOffset.UtcNow)
        };

        await using var engine = new UsageTrackingEngine(
            fg,
            detector,
            fg,
            usageRepo,
            settingsRepo,
            new Milestone1InsightsService());

        await engine.StartAsync();
        Assert.Equal(TrackingState.Unknown, engine.CurrentState);

        // Advance monotonic time 10s while idle measurement remains unavailable; active seconds must stay 0.
        await engine.RunBackgroundStepAsync(DateTimeOffset.UtcNow, Stopwatch.GetTimestamp() + (10 * Stopwatch.Frequency));
        await engine.StopAsync();

        var today = DateOnly.FromDateTime(DateTime.Now);
        var rows = await usageRepo.GetDailyUsageAsync(today);
        Assert.Equal(0, rows.Sum(r => r.TotalActiveSeconds));
    }

    [Fact]
    public async Task AsyncRelayCommand_CatchesExceptionsRestoresIsExecutingAndIgnoresCancellation()
    {
        Exception? captured = null;
        var cmd = new AsyncRelayCommand(
            async () =>
            {
                await Task.Yield();
                throw new InvalidOperationException("boom");
            },
            onError: ex => captured = ex);

        Assert.True(cmd.CanExecute(null));
        await cmd.ExecuteAsync();

        Assert.IsType<InvalidOperationException>(captured);
        Assert.False(cmd.IsExecuting);
        Assert.True(cmd.CanExecute(null));

        Exception? cancelCaptured = null;
        var cancelCmd = new AsyncRelayCommand(
            () => Task.FromCanceled(new CancellationToken(canceled: true)),
            onError: ex => cancelCaptured = ex);

        await cancelCmd.ExecuteAsync();
        Assert.Null(cancelCaptured);
        Assert.False(cancelCmd.IsExecuting);
    }

    [Fact]
    public void MindTrackLogger_SanitizeMessage_RedactsUrlsFileUrisUserDirsAndSecrets()
    {
        var raw = @"Failed opening https://example.com/path?token=abc file:///C:/Users/alice/doc.pdf at C:\Users\alice\AppData\Local\MindTrack\mindtrack.db password=s3cr3t";
        var sanitized = MindTrackLogger.SanitizeMessage(raw);

        Assert.DoesNotContain("https://example.com", sanitized);
        Assert.DoesNotContain("file:///", sanitized);
        Assert.DoesNotContain(@"C:\Users\alice", sanitized);
        Assert.DoesNotContain("s3cr3t", sanitized);
        Assert.Contains("[redacted-url]", sanitized);
        Assert.Contains("[redacted-file-uri]", sanitized);
        Assert.Contains("[redacted-user-dir]", sanitized);
        Assert.Contains("password=[redacted]", sanitized);
    }

    [Fact]
    public async Task SqliteUsageRepository_BackupVerifiesIntegrityAndPrunesPreRestoreBackups()
    {
        var dbPath = Path.Combine(_tempDir, "backup_retention.db");
        var backupDir = Path.Combine(_tempDir, "backups");
        var options = new DatabaseOptions(dbPath, backupDir);
        var factory = new SqliteConnectionFactory(options);
        var repo = new SqliteUsageRepository(factory);
        await repo.InitializeAsync();

        Directory.CreateDirectory(backupDir);
        for (var i = 0; i < 7; i++)
        {
            var prePath = Path.Combine(backupDir, $"mindtrack-pre-restore-20260101-00000{i}-aaaaaa.db");
            File.WriteAllText(prePath, "placeholder");
            File.SetLastWriteTimeUtc(prePath, new DateTime(2026, 1, 1, 0, 0, i, DateTimeKind.Utc));
        }

        var created = await repo.CreateDatabaseBackupAsync(backupDir);
        Assert.True(File.Exists(created));
        Assert.True(File.Exists(dbPath));
        Assert.Equal(5, Directory.GetFiles(backupDir, "mindtrack-pre-restore-*.db").Length);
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

    private sealed class DualInterfaceTestMonitor : IForegroundMonitor, ISystemEventMonitor
    {
        private EventHandler<ForegroundAppInfo?>? _foregroundChanged;
        private EventHandler<bool>? _sessionLockChanged;

        public bool TryStartResult { get; set; } = true;
        public bool ThrowOnGetForeground { get; set; }
        public int TryStartCalls { get; private set; }
        public int DirectStartCalls { get; private set; }
        public int StopCalls { get; private set; }
        public int ForegroundSubscriberCount => _foregroundChanged?.GetInvocationList().Length ?? 0;
        public int LockSubscriberCount => _sessionLockChanged?.GetInvocationList().Length ?? 0;
        public bool IsHookActive { get; private set; }
        public ForegroundAppInfo? Current { get; set; }

        public event EventHandler<ForegroundAppInfo?>? ForegroundChanged
        {
            add => _foregroundChanged += value;
            remove => _foregroundChanged -= value;
        }

        public event EventHandler<string>? HookFaulted { add { } remove { } }

        public event EventHandler<bool>? SessionLockChanged
        {
            add => _sessionLockChanged += value;
            remove => _sessionLockChanged -= value;
        }

        public event EventHandler<bool>? PowerStateChanged { add { } remove { } }

        public bool TryStart(out string? error)
        {
            TryStartCalls++;
            if (TryStartResult)
            {
                IsHookActive = true;
                error = null;
                return true;
            }
            IsHookActive = false;
            error = "simulated hook failure";
            return false;
        }

        public void Start()
        {
            DirectStartCalls++;
            if (!TryStart(out var error))
                throw new InvalidOperationException(error);
        }

        public void Stop()
        {
            StopCalls++;
            IsHookActive = false;
        }

        public ForegroundAppInfo? GetCurrentForegroundApp()
        {
            if (ThrowOnGetForeground)
                throw new InvalidOperationException("simulated foreground resolve failure");
            return Current;
        }

        public void Dispose() => Stop();
    }

    private sealed class ControllableIdleDetector : IIdleDetector
    {
        public bool Available { get; set; } = true;
        public TimeSpan IdleDuration { get; set; } = TimeSpan.Zero;
        public TimeSpan GetTimeSinceLastInput() => Available ? IdleDuration : TimeSpan.Zero;
        public bool TryGetTimeSinceLastInput(out TimeSpan idleDuration)
        {
            idleDuration = Available ? IdleDuration : TimeSpan.Zero;
            return Available;
        }
        public bool IsIdle(TimeSpan threshold) => !Available || IdleDuration >= threshold;
        public IdleEvaluation EvaluateIdle(TimeSpan threshold, bool keepActiveDuringMedia, int foregroundPid, string? foregroundExe)
            => !Available
                ? new IdleEvaluation(true, TimeSpan.Zero, false, MeasurementUnavailable: true)
                : new IdleEvaluation(IdleDuration >= threshold, IdleDuration, false, MeasurementUnavailable: false);
    }

    private sealed class FailingIdleProbe : IIdleSystemProbe
    {
        public TimeSpan GetTimeSinceLastInput() => TimeSpan.Zero;
        public bool TryGetTimeSinceLastInput(out TimeSpan idleDuration)
        {
            idleDuration = TimeSpan.Zero;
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
