using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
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

public sealed class P1AuditRegressionTests : IDisposable
{
    private readonly string _tempDir;

    public P1AuditRegressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"MindTrackP1Tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task H1_RunBackgroundStep_FlushesReconcilesAndRetriesHookOnMonotonicElapsed_EvenWhenWallClockMovesBackward()
    {
        var options = new DatabaseOptions(Path.Combine(_tempDir, "h1_monotonic.db"), Path.Combine(_tempDir, "backups"));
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

        var app1 = new ForegroundAppInfo(101, "code.exe", "VS Code", null, DateTimeOffset.UtcNow);
        var app2 = new ForegroundAppInfo(102, "firefox.exe", "Firefox", null, DateTimeOffset.UtcNow);
        var fg = new TestForegroundMonitor { Current = app1, HookActive = false, TryStartSucceeds = false };
        var idle = new TestIdleDetector();
        var sys = new TestSystemMonitor();

        await using var engine = new UsageTrackingEngine(
            fg,
            idle,
            sys,
            usageRepo,
            settingsRepo,
            new Milestone1InsightsService());

        var flushedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.UsageDataFlushed += (_, _) => flushedTcs.TrySetResult();

        ForegroundAppInfo? reconciledTo = null;
        engine.CurrentAppChanged += (_, app) => reconciledTo = app;

        await engine.StartAsync();

        // Simulate foreground changing without hook notification, hook recovery becoming possible,
        // and wall clock jumping backward by 2 hours while monotonic Stopwatch advances by 35 seconds.
        fg.Current = app2;
        fg.TryStartSucceeds = true;
        var initialTryStarts = fg.TryStartCalls;

        var backwardWallClock = DateTimeOffset.UtcNow.AddHours(-2);
        var mono35sLater = Stopwatch.GetTimestamp() + (35 * Stopwatch.Frequency);

        await engine.RunBackgroundStepAsync(backwardWallClock, mono35sLater);

        Assert.True(fg.TryStartCalls > initialTryStarts, "Hook recovery retry must trigger on monotonic elapsed time even when wall clock moved backward.");
        Assert.True(fg.HookActive, "Hook should recover during step.");
        Assert.Equal("firefox.exe", reconciledTo?.ExecutableName);
        Assert.True(flushedTcs.Task.IsCompletedSuccessfully, "Periodic flush must still fire on monotonic elapsed time when wall clock moved backward.");

        var backwardLocal = DateOnly.FromDateTime(backwardWallClock.LocalDateTime);
        var currentLocal = DateOnly.FromDateTime(DateTimeOffset.UtcNow.LocalDateTime);
        var minDate = backwardLocal < currentLocal ? backwardLocal : currentLocal;
        var maxDate = backwardLocal > currentLocal ? backwardLocal : currentLocal;
        var rows = await usageRepo.GetUsageRangeAsync(minDate, maxDate);
        Assert.Contains(rows, r => r.ExecutableName == "code.exe" && r.TotalActiveSeconds > 0);
    }

    [Fact]
    public async Task H6_StopBackendServicesAsync_StopsAndFlushesTrackerFirstBeforeOtherServices()
    {
        var callOrder = new List<string>();
        var services = new ServiceCollection();
        services.AddSingleton<IUsageTracker>(new OrderRecordingUsageTracker(callOrder));
        services.AddSingleton<IFocusManager>(new OrderRecordingFocusManager(callOrder));
        services.AddSingleton<IBrowserBridgeService>(new OrderRecordingBrowserBridge(callOrder));
        services.AddSingleton<IWellbeingMonitor>(new OrderRecordingWellbeingMonitor(callOrder));

        await using var provider = services.BuildServiceProvider();
        await global::MindTrack.App.App.StopBackendServicesAsync(provider);

        Assert.Equal("Tracker.Stop", callOrder[0]);
        Assert.Equal(
            new[]
            {
                "Tracker.Stop",
                "Focus.Stop",
                "Focus.Dispose",
                "Bridge.Stop",
                "Bridge.Dispose",
                "Monitor.Stop",
                "Monitor.Dispose",
                "Tracker.Dispose"
            },
            callOrder);
    }

    [Fact]
    public async Task H2_RunMaintenanceCycleAsync_BacksUpOncePerLocalDayAndPurgesExpiredRows()
    {
        var dbPath = Path.Combine(_tempDir, "h2_maintenance.db");
        var backupDir = Path.Combine(_tempDir, "h2_backups");
        var options = new DatabaseOptions(dbPath, backupDir);

        var services = new ServiceCollection();
        services.AddSingleton(options);
        services.AddSingleton<SqliteConnectionFactory>();
        services.AddSingleton<SqliteUsageRepository>();
        services.AddSingleton<IUsageRepository>(sp => sp.GetRequiredService<SqliteUsageRepository>());
        services.AddSingleton<ISettingsRepository, SqliteSettingsRepository>();
        services.AddSingleton<ISettingsService, SettingsService>();

        await using var provider = services.BuildServiceProvider();
        var repo = provider.GetRequiredService<IUsageRepository>();
        var settingsRepo = provider.GetRequiredService<ISettingsRepository>();
        await repo.InitializeAsync();
        await settingsRepo.SaveSettingsAsync(new UserSettings
        {
            HasCompletedOnboarding = true,
            AutoBackupEnabled = true,
            DataRetentionDays = 7
        });

        var app = await repo.UpsertApplicationAsync("oldapp.exe", "Old App", null, AppCategory.Neutral, DateTimeOffset.UtcNow.AddDays(-6));
        // Insert a 6-day-old session relative to today so retention keeps it today and purges it +2 days later.
        var day1 = DateTime.Now;
        var oldDate = DateOnly.FromDateTime(day1).AddDays(-6);
        await repo.PersistSessionsBatchAsync(new[]
        {
            new UsageSession
            {
                AppId = app.Id,
                ExecutableName = "oldapp.exe",
                DisplayName = "Old App",
                LocalDate = oldDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                LocalHour = 10,
                StartUtc = DateTimeOffset.UtcNow.AddDays(-6),
                EndUtc = DateTimeOffset.UtcNow.AddDays(-6).AddSeconds(60),
                ActiveSeconds = 60
            }
        });

        await global::MindTrack.App.App.RunMaintenanceCycleAsync(provider, day1);
        Assert.Single(Directory.GetFiles(backupDir, "*.db"));
        Assert.NotEmpty(await repo.GetDailyUsageAsync(oldDate));

        // Same day skips redundant backup because today's backup prefix already exists.
        await global::MindTrack.App.App.RunMaintenanceCycleAsync(provider, day1);
        Assert.Single(Directory.GetFiles(backupDir, "*.db"));

        // Advancing two days creates a new daily backup and purges the now 8-day-old row.
        await Task.Delay(1100);
        var day3 = day1.AddDays(2);
        await global::MindTrack.App.App.RunMaintenanceCycleAsync(provider, day3);
        Assert.Equal(2, Directory.GetFiles(backupDir, "*.db").Length);
        Assert.Empty(await repo.GetDailyUsageAsync(oldDate));
    }

    [Fact]
    public async Task H4_StartupAndNativeHost_RepairStalePathsWhenPortableFolderMoves()
    {
        var registry = new InMemoryRegistryStore();
        var runKeyPath = @"Software\MindTrackTests\Run";
        var chromeKeyPath = @"Software\Google\Chrome\NativeMessagingHosts\com.mindtrack.bridge";
        var edgeKeyPath = @"Software\Microsoft\Edge\NativeMessagingHosts\com.mindtrack.bridge";

        var oldExe = Path.Combine(_tempDir, "old", "MindTrack.exe");
        var newExe = Path.Combine(_tempDir, "new", "MindTrack.exe");
        var oldNativeHost = Path.Combine(_tempDir, "old", "MindTrack.NativeHost.exe");
        var newNativeHost = Path.Combine(_tempDir, "new", "MindTrack.NativeHost.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(newNativeHost)!);
        File.WriteAllText(newNativeHost, string.Empty);
        var manifestDir = Path.Combine(_tempDir, "nm");
        Directory.CreateDirectory(manifestDir);

        // 1. Seed stale startup registry path, then repair with Startup enabled.
        registry.SetStringValue(runKeyPath, "MindTrack", $"\"{oldExe}\" --minimized");

        var startupMgr = new RegistryStartupManager(runKeyPath, newExe, registry);
        startupMgr.RepairStartupPathIfEnabled(startupEnabled: true);
        Assert.Equal($"\"{newExe}\" --minimized", registry.GetStringValue(runKeyPath, "MindTrack"));

        // When disabled, stale entry is left alone rather than re-enabling startup.
        registry.SetStringValue(runKeyPath, "MindTrack", $"\"{oldExe}\" --minimized");
        startupMgr.RepairStartupPathIfEnabled(startupEnabled: false);
        Assert.Equal($"\"{oldExe}\" --minimized", registry.GetStringValue(runKeyPath, "MindTrack"));

        // 2. Seed stale Native Messaging manifest preserving a custom extension origin, then StartAsync bridge.
        var customOrigin = "chrome-extension://abcdefghijklmnopabcdefghijklmnop/";
        var manifestPath = Path.Combine(manifestDir, $"{BrowserBridgeServer.NativeHostName}.json");
        File.WriteAllText(
            manifestPath,
            JsonSerializer.Serialize(new
            {
                name = BrowserBridgeServer.NativeHostName,
                description = "stale",
                path = oldNativeHost,
                type = "stdio",
                allowed_origins = new[] { $"chrome-extension://{BrowserBridgeServer.DefaultPinnedExtensionId}/", customOrigin }
            }));
        registry.SetStringValue(chromeKeyPath, null, manifestPath);

        var options = new DatabaseOptions(Path.Combine(_tempDir, "h4.db"), Path.Combine(_tempDir, "h4_backups"));
        var factory = new SqliteConnectionFactory(options);
        var websiteRepo = new SqliteWebsiteRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);
        await new SqliteUsageRepository(factory).InitializeAsync();

        var tracker = new OrderRecordingUsageTracker([]);
        var focus = new OrderRecordingFocusManager([]);
        await using var bridge = new BrowserBridgeServer(
            websiteRepo,
            settingsRepo,
            wellbeingRepo,
            tracker,
            focus,
            pipeNameOverride: $"MindTrack_H4Test_{Guid.NewGuid():N}",
            settingsService: null,
            chromeKeyPathOverride: chromeKeyPath,
            edgeKeyPathOverride: edgeKeyPath,
            nativeHostExePathOverride: newNativeHost,
            manifestDirectoryOverride: manifestDir,
            registryOverride: registry,
            ipcSecretPathOverride: Path.Combine(_tempDir, "h4_ipc-secret.key"));

        Assert.False(bridge.CurrentStatus.IsNativeHostRegistered);
        await bridge.StartAsync();

        Assert.True(bridge.CurrentStatus.IsNativeHostRegistered);
        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        Assert.Equal(newNativeHost, doc.RootElement.GetProperty("path").GetString());
        var origins = doc.RootElement.GetProperty("allowed_origins").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Contains(customOrigin, origins);

        await bridge.StopAsync();
    }

    [Fact]
    public async Task H3_WebsiteHistoryGeneration_RejectsStaleHeartbeatsAndClearsBackupsWhenRequested()
    {
        var dbPath = Path.Combine(_tempDir, "h3.db");
        var backupDir = Path.Combine(_tempDir, "h3_backups");
        var options = new DatabaseOptions(dbPath, backupDir);
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var websiteRepo = new SqliteWebsiteRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);
        await usageRepo.InitializeAsync();

        var settingsService = new SettingsService(settingsRepo);
        await settingsService.UpdateAsync(s =>
        {
            s.HasCompletedOnboarding = true;
            s.WebsiteTrackingEnabled = true;
            s.WebsiteHistoryGeneration = 1;
        });

        var tracker = new OrderRecordingUsageTracker([]);
        var focus = new OrderRecordingFocusManager([]);
        await using var bridge = new BrowserBridgeServer(
            websiteRepo,
            settingsRepo,
            wellbeingRepo,
            tracker,
            focus,
            pipeNameOverride: $"MindTrack_H3Test_{Guid.NewGuid():N}",
            settingsService: settingsService);

        // 1. Seed a heartbeat and create a backup file.
        var okRespJson = await bridge.ProcessIncomingMessageJsonAsync(JsonSerializer.Serialize(new
        {
            type = "heartbeat",
            domain = "example.com",
            browser = "Google Chrome",
            activeSeconds = 30,
            visitDelta = 1,
            historyGeneration = 1
        }));
        using (var doc = JsonDocument.Parse(okRespJson))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(1, doc.RootElement.GetProperty("websiteHistoryGeneration").GetInt64());
        }

        await usageRepo.CreateDatabaseBackupAsync(backupDir);
        Assert.Single(Directory.GetFiles(backupDir, "mindtrack-backup-*.db"));

        // 2. Clear website history with backup deletion + bump generation to 2.
        await websiteRepo.ClearWebsiteHistoryAsync(deleteBackups: true);
        await settingsService.UpdateAsync(s => s.WebsiteHistoryGeneration++);

        Assert.Empty(Directory.GetFiles(backupDir, "mindtrack-backup-*.db"));
        Assert.Empty(await websiteRepo.GetAllWebsitesAsync());

        // 3. A queued heartbeat from old generation 1 must NOT re-insert the deleted domain.
        var staleRespJson = await bridge.ProcessIncomingMessageJsonAsync(JsonSerializer.Serialize(new
        {
            type = "heartbeat",
            domain = "example.com",
            browser = "Google Chrome",
            activeSeconds = 45,
            visitDelta = 1,
            historyGeneration = 1
        }));
        using (var staleDoc = JsonDocument.Parse(staleRespJson))
        {
            Assert.Equal(2, staleDoc.RootElement.GetProperty("websiteHistoryGeneration").GetInt64());
        }
        Assert.Empty(await websiteRepo.GetAllWebsitesAsync());
        Assert.Null(bridge.CurrentStatus.LastDomain);

        // 4. Current generation 2 records normally.
        await bridge.ProcessIncomingMessageJsonAsync(JsonSerializer.Serialize(new
        {
            type = "heartbeat",
            domain = "github.com",
            browser = "Google Chrome",
            activeSeconds = 15,
            visitDelta = 1,
            historyGeneration = 2
        }));
        var sites = await websiteRepo.GetAllWebsitesAsync();
        var site = Assert.Single(sites);
        Assert.Equal("github.com", site.Domain);
    }

    [Fact]
    public async Task ProcessChurn_NativeHostRunMessageLoop_ProcessesMultipleMessagesOverPersistentPipeAndRecoversOnReconnect()
    {
        var dbPath = Path.Combine(_tempDir, "native_persistent.db");
        var options = new DatabaseOptions(dbPath, Path.Combine(_tempDir, "native_backups"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var websiteRepo = new SqliteWebsiteRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);
        await usageRepo.InitializeAsync();

        var settingsService = new SettingsService(settingsRepo);
        await settingsService.UpdateAsync(s =>
        {
            s.HasCompletedOnboarding = true;
            s.WebsiteTrackingEnabled = true;
        });

        var pipeName = $"MindTrack_NativePersist_{Guid.NewGuid():N}";
        var tracker = new OrderRecordingUsageTracker([]);
        var focus = new OrderRecordingFocusManager([]);

        var secretPath = Path.Combine(_tempDir, "churn_ipc-secret.key");
        await using var bridge = new BrowserBridgeServer(
            websiteRepo,
            settingsRepo,
            wellbeingRepo,
            tracker,
            focus,
            pipeNameOverride: pipeName,
            settingsService: settingsService,
            chromeKeyPathOverride: null,
            edgeKeyPathOverride: null,
            nativeHostExePathOverride: null,
            manifestDirectoryOverride: null,
            ipcSecretPathOverride: secretPath);

        await bridge.StartAsync();

        static byte[] FrameMessage(string json)
        {
            var payload = Encoding.UTF8.GetBytes(json);
            var frame = new byte[4 + payload.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), payload.Length);
            payload.CopyTo(frame.AsSpan(4));
            return frame;
        }

        await using var client = new MindTrack.NativeHost.Program.PersistentPipeBridgeClient(pipeName, secretPath);

        // Pass two framed messages into a single RunMessageLoopAsync invocation (simulating connectNative persistent port).
        var msg1 = FrameMessage("""{"type":"status","browser":"Google Chrome"}""");
        var msg2 = FrameMessage("""{"type":"heartbeat","domain":"learn.microsoft.com","browser":"Google Chrome","activeSeconds":25,"visitDelta":1}""");
        var combined = new byte[msg1.Length + msg2.Length];
        msg1.CopyTo(combined, 0);
        msg2.CopyTo(combined, msg1.Length);

        using var stdin = new MemoryStream(combined);
        using var stdout = new MemoryStream();
        await MindTrack.NativeHost.Program.RunMessageLoopAsync(stdin, stdout, client);

        stdout.Position = 0;
        var lenBuf = new byte[4];

        Assert.True(await MindTrack.NativeHost.Program.ReadExactAsync(stdout, lenBuf, 4));
        var len1 = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        var respBuf1 = new byte[len1];
        Assert.True(await MindTrack.NativeHost.Program.ReadExactAsync(stdout, respBuf1, len1));
        using (var doc1 = JsonDocument.Parse(respBuf1))
        {
            Assert.True(doc1.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(doc1.RootElement.GetProperty("websiteTrackingEnabled").GetBoolean());
        }

        Assert.True(await MindTrack.NativeHost.Program.ReadExactAsync(stdout, lenBuf, 4));
        var len2 = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        var respBuf2 = new byte[len2];
        Assert.True(await MindTrack.NativeHost.Program.ReadExactAsync(stdout, respBuf2, len2));
        using (var doc2 = JsonDocument.Parse(respBuf2))
        {
            Assert.True(doc2.RootElement.GetProperty("ok").GetBoolean());
        }

        var recorded = Assert.Single(await websiteRepo.GetAllWebsitesAsync());
        Assert.Equal("learn.microsoft.com", recorded.Domain);

        // Verify transparent reconnect when pipe resets.
        await bridge.StopAsync();
        await bridge.StartAsync();

        var afterRestartJson = await client.ForwardAsync("""{"type":"status","browser":"Microsoft Edge"}""");
        using (var doc3 = JsonDocument.Parse(afterRestartJson))
        {
            Assert.True(doc3.RootElement.GetProperty("ok").GetBoolean());
        }

        await bridge.StopAsync();
    }

    [Fact]
    public async Task FocusCrashRecovery_SavesAtStartCheckpointsPeriodicallyAndRecoversOnNextLaunch()
    {
        var dbPath = Path.Combine(_tempDir, "focus_crash.db");
        var options = new DatabaseOptions(dbPath, Path.Combine(_tempDir, "focus_backups"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);
        await usageRepo.InitializeAsync();

        var fg = new TestForegroundMonitor();
        var blocker = new NoOpFocusWindowBlocker();
        var notify = new NoOpFocusNotificationService();

        var manager = new FocusSessionManager(fg, blocker, wellbeingRepo, settingsRepo, notify);
        await manager.StartFocusAsync(new FocusSessionConfig
        {
            DurationMinutes = 25,
            BreakMinutes = 0,
            Objective = "Crash Resilience",
            EnforcementMode = FocusEnforcementMode.Strict,
            BlockedExecutables = ["discord.exe"]
        });

        // 1. Immediately after start, row exists in DB as Active.
        var atStart = await wellbeingRepo.GetRecentFocusSessionsAsync(10);
        var activeRow = Assert.Single(atStart);
        Assert.Equal(FocusSessionStatus.Active, activeRow.Status);
        Assert.Equal("Crash Resilience", activeRow.Objective);
        Assert.Equal(0, activeRow.CompletedSeconds);

        // 2. Periodic checkpoint updates elapsed seconds without creating duplicate rows.
        await manager.FlushCheckpointAsync(overrideCompletedSeconds: 420);
        var afterCheckpoint = await wellbeingRepo.GetRecentFocusSessionsAsync(10);
        var updatedRow = Assert.Single(afterCheckpoint);
        Assert.Equal(activeRow.Id, updatedRow.Id);
        Assert.Equal(420, updatedRow.CompletedSeconds);
        Assert.Equal(FocusSessionStatus.Active, updatedRow.Status);

        // 3. Simulate abrupt process kill (no StopFocusAsync/DisposeAsync), followed by next launch recovery.
        var recoveredCount = await wellbeingRepo.RecoverInterruptedFocusSessionsAsync();
        Assert.Equal(1, recoveredCount);

        var afterRecovery = await wellbeingRepo.GetRecentFocusSessionsAsync(10);
        var recoveredRow = Assert.Single(afterRecovery);
        Assert.Equal(FocusSessionStatus.Cancelled, recoveredRow.Status);
        Assert.Equal(420, recoveredRow.CompletedSeconds);

        // 4. On the relaunched instance, starting and stopping a fresh session normally creates and completes its own row.
        await using var relaunchedManager = new FocusSessionManager(fg, blocker, wellbeingRepo, settingsRepo, notify);
        await relaunchedManager.StartFocusAsync(new FocusSessionConfig { DurationMinutes = 15, BreakMinutes = 0, Objective = "Clean Finish" });
        await relaunchedManager.StopFocusAsync(completed: true);
        var finalRows = await wellbeingRepo.GetRecentFocusSessionsAsync(10);
        Assert.Equal(2, finalRows.Count);
        Assert.Contains(finalRows, r => r.Objective == "Clean Finish" && r.Status == FocusSessionStatus.Completed);

        await manager.DisposeAsync();
    }

    private sealed class NoOpFocusWindowBlocker : IWindowBlocker
    {
        public bool TryMinimizeForegroundWindow(int expectedProcessId, string executableName) => true;
    }

    private sealed class NoOpFocusNotificationService : INotificationService
    {
        public void ShowNotification(string title, string message, bool isWarning = false) { }
    }

    private sealed class InMemoryRegistryStore : IRegistryValueStore
    {
        private readonly Dictionary<(string Key, string Name), string> _values = new();

        public string? GetStringValue(string subKeyPath, string? valueName = null) =>
            _values.TryGetValue((subKeyPath, valueName ?? string.Empty), out var v) ? v : null;

        public void SetStringValue(string subKeyPath, string? valueName, string value) =>
            _values[(subKeyPath, valueName ?? string.Empty)] = value;

        public void DeleteValue(string subKeyPath, string valueName) =>
            _values.Remove((subKeyPath, valueName));
    }

    private sealed class OrderRecordingUsageTracker(List<string> log) : IUsageTracker
    {
        public TrackingState CurrentState => TrackingState.Active;
        public ForegroundAppInfo? CurrentApp => null;
        public bool IsPaused => false;
        public event EventHandler<TrackingState>? TrackingStateChanged { add { } remove { } }
        public event EventHandler<ForegroundAppInfo?>? CurrentAppChanged { add { } remove { } }
        public event EventHandler? UsageDataFlushed { add { } remove { } }
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct = default) { log.Add("Tracker.Stop"); return Task.CompletedTask; }
        public Task PauseAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ResumeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task FlushPendingAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void ReloadSettings(UserSettings settings) { }
        public void InvalidateAppCache() { }
        public Task<DashboardSnapshot> GetDashboardSnapshotAsync(DateOnly date, CancellationToken ct = default) =>
            Task.FromResult(new DashboardSnapshot());
        public Task<IReadOnlyDictionary<string, long>> GetTodayActiveSecondsByAppAsync(DateOnly date, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());
        public ValueTask DisposeAsync() { log.Add("Tracker.Dispose"); return ValueTask.CompletedTask; }
    }

    private sealed class OrderRecordingFocusManager(List<string> log) : IFocusManager
    {
        public FocusRuntimeState CurrentState => new(false, false, false, 0, 0, 0, string.Empty, FocusEnforcementMode.Strict, 0, []);
        public event EventHandler<FocusRuntimeState>? StateChanged { add { } remove { } }
        public event EventHandler<string>? DistractionDetected { add { } remove { } }
        public Task StartFocusAsync(FocusSessionConfig config, CancellationToken ct = default) => Task.CompletedTask;
        public void PauseFocus() { }
        public void ResumeFocus() { }
        public Task StopFocusAsync(bool completed = false, CancellationToken ct = default) { log.Add("Focus.Stop"); return Task.CompletedTask; }
        public ValueTask DisposeAsync() { log.Add("Focus.Dispose"); return ValueTask.CompletedTask; }
    }

    private sealed class OrderRecordingBrowserBridge(List<string> log) : IBrowserBridgeService
    {
        public BrowserBridgeStatus CurrentStatus => new(false, false, null, null, null, false, string.Empty);
        public event EventHandler<BrowserBridgeStatus>? StatusChanged { add { } remove { } }
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct = default) { log.Add("Bridge.Stop"); return Task.CompletedTask; }
        public bool RegisterNativeMessagingHosts(string? extensionId = null) => true;
        public Task<string> ProcessIncomingMessageJsonAsync(string json, CancellationToken ct = default) => Task.FromResult("{}");
        public ValueTask DisposeAsync() { log.Add("Bridge.Dispose"); return ValueTask.CompletedTask; }
    }

    private sealed class OrderRecordingWellbeingMonitor(List<string> log) : IWellbeingMonitor
    {
        public event EventHandler<ActiveBreakPrompt>? BreakDue { add { } remove { } }
        public event EventHandler<UsageLimitStatus>? LimitAlertTriggered { add { } remove { } }
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct = default) { log.Add("Monitor.Stop"); return Task.CompletedTask; }
        public Task<IReadOnlyList<UsageLimitStatus>> GetCurrentLimitStatusesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<UsageLimitStatus>>([]);
        public IReadOnlyDictionary<long, int> GetBreakSecondsRemainingSnapshot() => new Dictionary<long, int>();
        public Task SnoozeBreakAsync(long ruleId, int snoozeMinutes = 5, CancellationToken ct = default) => Task.CompletedTask;
        public Task CompleteBreakAsync(long ruleId, CancellationToken ct = default) => Task.CompletedTask;
        public Task DismissBreakAsync(long ruleId, CancellationToken ct = default) => Task.CompletedTask;
        public Task TriggerManualBreakAsync(long ruleId, CancellationToken ct = default) => Task.CompletedTask;
        public Task GrantExtraTimeAsync(long limitId, int extraMinutes = 15, CancellationToken ct = default) => Task.CompletedTask;
        public Task ReloadRulesAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() { log.Add("Monitor.Dispose"); return ValueTask.CompletedTask; }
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

    private sealed class TestForegroundMonitor : IForegroundMonitor
    {
        public bool IsHookActive => HookActive;
        public bool HookActive { get; set; }
        public bool TryStartSucceeds { get; set; } = true;
        public int TryStartCalls { get; private set; }
        public ForegroundAppInfo? Current { get; set; }

        public event EventHandler<ForegroundAppInfo?>? ForegroundChanged { add { } remove { } }
        public event EventHandler<string>? HookFaulted { add { } remove { } }

        public bool TryStart(out string? errorReason)
        {
            TryStartCalls++;
            if (TryStartSucceeds)
            {
                HookActive = true;
                errorReason = null;
                return true;
            }

            HookActive = false;
            errorReason = "simulated failure";
            return false;
        }

        public void Start() => TryStart(out _);
        public void Stop() => HookActive = false;
        public void Dispose() { }
        public ForegroundAppInfo? GetCurrentForegroundApp() => Current;
    }

    private sealed class TestIdleDetector : IIdleDetector
    {
        public TimeSpan GetTimeSinceLastInput() => TimeSpan.Zero;
        public bool IsIdle(TimeSpan threshold) => false;
        public bool IsIdle(TimeSpan threshold, bool keepActiveDuringMedia, int foregroundPid, string? foregroundExe) => false;
        public IdleEvaluation EvaluateIdle(TimeSpan threshold, bool keepActiveDuringMedia, int foregroundPid, string? foregroundExe) =>
            new(false, TimeSpan.Zero, false);
    }

    private sealed class TestSystemMonitor : ISystemEventMonitor
    {
        public bool IsSessionLocked => false;
        public bool IsSystemSuspended => false;
        public event EventHandler<bool>? SessionLockChanged { add { } remove { } }
        public event EventHandler<bool>? PowerStateChanged { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }
}
