using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;
using MindTrack.Data.Database;
using MindTrack.Data.Repositories;
using MindTrack.Intelligence.Analytics;
using MindTrack.Intelligence.Predictions;
using MindTrack.Tracking.SessionManager;
using MindTrack.Tracking.WindowsIntegration;
using Xunit;

namespace MindTrack.Tests;

public sealed class ProductionHardeningRemediationTests : IDisposable
{
    private readonly string _tempDir;

    public ProductionHardeningRemediationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"TymeRemediation_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void Phase2_DesignSystemDocsAndThemeAssets_ReflectObsidianAndElectricLime()
    {
        var repoRoot = FindRepoRoot();
        var designDoc = File.ReadAllText(Path.Combine(repoRoot, "Documentation", "DesignSystem.md"));
        var readme = File.ReadAllText(Path.Combine(repoRoot, "README.md"));
        var darkTheme = File.ReadAllText(Path.Combine(repoRoot, "MindTrack.App", "Themes", "DarkTheme.xaml"));
        var lightTheme = File.ReadAllText(Path.Combine(repoRoot, "MindTrack.App", "Themes", "LightTheme.xaml"));

        Assert.Contains("#C4F06A", designDoc, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("#101010", designDoc, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("#6488F5", designDoc, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("#C4F06A", readme, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("-AllowUnsignedDevelopmentBuild", readme, StringComparison.Ordinal);

        Assert.Contains("TymeLogoImage", darkTheme, StringComparison.Ordinal);
        Assert.Contains("tyme-logo-dark.png", darkTheme, StringComparison.Ordinal);
        Assert.Contains("TymeLogoImage", lightTheme, StringComparison.Ordinal);
        Assert.Contains("tyme-logo-light.png", lightTheme, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Phase2_ReleaseScript_ValidatesPfxPasswordAndSignerThumbprintBeforePublish()
    {
        var repoRoot = FindRepoRoot();
        var scriptPath = Path.Combine(repoRoot, "Installer", "Build-Release.ps1");

        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=TYME Test Code Signing", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.3")], critical: true));
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

        var pfxPath = Path.Combine(_tempDir, "test-codesign.pfx");
        await File.WriteAllBytesAsync(pfxPath, cert.Export(X509ContentType.Pfx, "correct-password"));

        // Wrong PFX password must fail pre-flight without building or publishing.
        var wrongPwd = await RunPowerShellAsync(
            scriptPath,
            "-SkipTests -NoRestore",
            pfxPath: pfxPath,
            pfxPassword: "wrong-password");
        Assert.NotEqual(0, wrongPwd.ExitCode);
        Assert.Contains("Unable to load signing PFX", wrongPwd.Output, StringComparison.OrdinalIgnoreCase);

        // Wrong expected thumbprint must fail pre-flight even with valid PFX.
        var wrongExpected = await RunPowerShellAsync(
            scriptPath,
            "-SkipTests -NoRestore -ExpectedSignerThumbprint FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF",
            pfxPath: pfxPath,
            pfxPassword: "correct-password");
        Assert.NotEqual(0, wrongExpected.ExitCode);
        Assert.Contains("ExpectedSignerThumbprint", wrongExpected.Output, StringComparison.OrdinalIgnoreCase);

        // Inaccessible/exclusively-locked PFX must fail pre-flight cleanly.
        using (new FileStream(pfxPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var lockedPfx = await RunPowerShellAsync(
                scriptPath,
                "-SkipTests -NoRestore",
                pfxPath: pfxPath,
                pfxPassword: "correct-password");
            Assert.NotEqual(0, lockedPfx.ExitCode);
        }

        // Untrusted self-signed Authenticode signature must fail strict signtool verify /pa.
        var signtool = FindWindowsSdkSignTool();
        if (signtool is not null)
        {
            var hostSrc = Path.Combine(AppContext.BaseDirectory, "MindTrack.NativeHost.exe");
            Assert.True(File.Exists(hostSrc));
            var hostCopy = Path.Combine(_tempDir, "SignedProbe.exe");
            File.Copy(hostSrc, hostCopy, overwrite: true);

            var signPsi = new ProcessStartInfo(signtool)
            {
                Arguments = $"sign /fd SHA256 /f \"{pfxPath}\" /p \"correct-password\" \"{hostCopy}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using (var signProc = Process.Start(signPsi)!)
            {
                await signProc.WaitForExitAsync();
                Assert.Equal(0, signProc.ExitCode);
            }

            var verifyPsi = new ProcessStartInfo(signtool)
            {
                Arguments = $"verify /pa \"{hostCopy}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var verifyProc = Process.Start(verifyPsi)!;
            await verifyProc.WaitForExitAsync();
            Assert.NotEqual(0, verifyProc.ExitCode);
        }
    }

    private static string? FindWindowsSdkSignTool()
    {
        var kitsRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Windows Kits", "10", "bin");
        if (!Directory.Exists(kitsRoot))
            return null;
        return Directory.EnumerateFiles(kitsRoot, "signtool.exe", SearchOption.AllDirectories)
            .OrderByDescending(p => p.Contains(@"\x64\", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(p => p, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    [Fact]
    public async Task Phase3_UsageTrackingEngine_DisposeGuardsFlushStopReset_AndStartupEventsDoNotOrphanQueue()
    {
        var (usageRepo, settingsRepo, _) = await CreateRepositoriesAsync("engine_lifecycle.db");
        var fgMonitor = new StartupBurstForegroundMonitor();
        var idle = new StubIdleDetector();
        var sys = new StubSystemEventMonitor();

        await using var engine = new UsageTrackingEngine(fgMonitor, idle, sys, usageRepo, settingsRepo, new StubInsightsService());
        await engine.StartAsync();

        // Force flush and clean stop, then dispose and ensure post-dispose calls never throw ObjectDisposedException.
        var flushBeforeDispose = await engine.FlushPendingWithResultAsync();
        Assert.True(flushBeforeDispose.IsSuccess || flushBeforeDispose.Status == FlushStatus.Empty);

        await engine.DisposeAsync();
        var flushAfterDispose = await engine.FlushPendingWithResultAsync();
        Assert.Equal(FlushStatus.PermanentFailure, flushAfterDispose.Status);

        var stopAfterDispose = await engine.StopWithResultAsync();
        Assert.NotNull(stopAfterDispose);

        await engine.ResetTrackedStateAfterHistoryDeleteAsync();
    }

    [Fact]
    public void Phase4_IpcChannelProtocol_LegacyPlaintextSecretUpgradesToDpapiOnLoad()
    {
        var secretPath = Path.Combine(_tempDir, "legacy-secret.key");
        var originalKey = RandomNumberGenerator.GetBytes(32);
        File.WriteAllText(secretPath, Convert.ToBase64String(originalKey), Encoding.ASCII);

        var loaded = IpcChannelProtocol.LoadOrCreateSecretKey(secretPath);
        Assert.Equal(originalKey, loaded);

        if (OperatingSystem.IsWindows())
        {
            var rawOnDisk = File.ReadAllText(secretPath, Encoding.ASCII).Trim();
            Assert.StartsWith("DPAPI1:", rawOnDisk, StringComparison.Ordinal);

            var reloaded = IpcChannelProtocol.LoadOrCreateSecretKey(secretPath);
            Assert.Equal(originalKey, reloaded);
        }
    }

    [Fact]
    public async Task Phase4_BrowserBridgeServer_DeduplicatesBeforeWebsiteUpsert_AndResetsStaleLimitExtraTime()
    {
        var (usageRepo, settingsRepo, websiteRepo, limitsRepo, focusRepo) = await CreateAllRepositoriesAsync("bridge_sec.db");
        var settingsService = new SettingsService(settingsRepo);
        await settingsService.UpdateAsync(s => s.WebsiteTrackingEnabled = true);

        var tracker = new StubUsageTracker { CurrentState = TrackingState.Active };
        var focus = new FocusSessionManager(
            new StartupBurstForegroundMonitor(),
            new NoOpWindowBlocker(),
            focusRepo,
            settingsRepo,
            new RecordingNotificationService(),
            null,
            settingsService);

        var pipeName = $"TymeTestPipe.{Guid.NewGuid():N}";
        var secretPath = Path.Combine(_tempDir, "bridge-ipc.key");
        await using var bridge = new BrowserBridgeServer(
            websiteRepo,
            settingsRepo,
            limitsRepo,
            tracker,
            focus,
            pipeNameOverride: pipeName,
            settingsService: settingsService,
            chromeKeyPathOverride: null,
            edgeKeyPathOverride: null,
            nativeHostExePathOverride: null,
            manifestDirectoryOverride: _tempDir,
            registryOverride: new InMemoryRegistryStore(),
            ipcSecretPathOverride: secretPath);

        var reqId = Guid.NewGuid().ToString("N");
        var firstTime = DateTimeOffset.UtcNow.AddMinutes(-2);
        var secondTime = DateTimeOffset.UtcNow;

        var msg1 = JsonSerializer.Serialize(new
        {
            type = "heartbeat",
            domain = "example.org",
            activeSeconds = 30,
            visitDelta = 1,
            observedAtUtc = firstTime.ToString("O"),
            requestId = reqId
        });
        var msg2 = JsonSerializer.Serialize(new
        {
            type = "heartbeat",
            domain = "example.org",
            activeSeconds = 30,
            visitDelta = 1,
            observedAtUtc = secondTime.ToString("O"),
            requestId = reqId
        });

        await bridge.ProcessIncomingMessageJsonAsync(msg1);
        var sitesAfterFirst = await websiteRepo.GetAllWebsitesAsync();
        Assert.Single(sitesAfterFirst);
        var firstSeenStamp = sitesAfterFirst[0].LastSeenUtc;

        // Duplicate requestId must not re-count usage or mutate LastSeenUtc.
        await bridge.ProcessIncomingMessageJsonAsync(msg2);
        var sitesAfterSecond = await websiteRepo.GetAllWebsitesAsync();
        Assert.Equal(firstSeenStamp, sitesAfterSecond[0].LastSeenUtc);

        var today = DateOnly.FromDateTime(DateTime.Now);
        var totals = await websiteRepo.GetTodayActiveSecondsByDomainAsync(today);
        Assert.Equal(30, totals["example.org"]);

        // Configure yesterday's extra time that should NOT carry over to today in limitReachedDomains.
        await limitsRepo.UpsertLimitAsync(new UsageLimitRule
        {
            TargetType = LimitTargetType.Website,
            TargetKey = "example.org",
            DailyLimitMinutes = 1,
            ExtraMinutesToday = 30,
            LastResetLocalDate = today.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            IsEnabled = true
        });
        // Push recorded seconds over 60s (DailyLimitMinutes = 1) with new requestId.
        await bridge.ProcessIncomingMessageJsonAsync(JsonSerializer.Serialize(new
        {
            type = "heartbeat",
            domain = "sub.example.org",
            activeSeconds = 40,
            visitDelta = 1,
            requestId = Guid.NewGuid().ToString("N")
        }));

        var statusJson = await bridge.ProcessIncomingMessageJsonAsync("""{"type":"status","browser":"Chrome"}""");
        using var statusDoc = JsonDocument.Parse(statusJson);
        var reached = statusDoc.RootElement.GetProperty("limitReachedDomains").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains("example.org", reached);

        // ClearCachedStatus when no pipes are connected must report IsConnected == false.
        bridge.ClearCachedStatus();
        Assert.False(bridge.CurrentStatus.IsConnected);
    }

    [Theory]
    [InlineData("chrome-extension://lhhbeldiebmhccdjinllhfbbdeehoche/", true)]
    [InlineData("chrome-extension://lhhbeldiebmhccdjinllhfbbdeehochq/", false)]
    [InlineData("chrome-extension://short/", false)]
    [InlineData("chrome-extension://lhhbeldiebmhccdjinllhfbbdeehoche", false)]
    [InlineData("https://example.com/", false)]
    public void Phase4_NativeHost_OriginValidation_EnforcesExactExtensionFormat(string origin, bool expectedValid)
    {
        Assert.Equal(expectedValid, MindTrack.NativeHost.Program.IsValidExtensionOrigin(origin));
    }

    [Fact]
    public async Task Phase5_RetentionAndWebsiteRepositoryAndWalRestore_PreserveDataAndMetadata()
    {
        var (usageRepo, _, websiteRepo, _, _) = await CreateAllRepositoriesAsync("phase5_integrity.db");
        var now = DateTimeOffset.UtcNow;
        var oldSeen = now.AddDays(-60);
        var cutoff = DateOnly.FromDateTime(now.AddDays(-30).LocalDateTime);

        var excludedApp = await usageRepo.UpsertApplicationAsync("excluded.exe", "Excluded", @"C:\Apps\excluded.exe", AppCategory.Neutral, oldSeen);
        await usageRepo.UpdateApplicationExclusionAsync(excludedApp.Id, true);

        var categorizedApp = await usageRepo.UpsertApplicationAsync("custom.exe", "Custom", @"C:\Apps\custom.exe", AppCategory.Neutral, oldSeen);
        await usageRepo.UpdateApplicationCategoryAsync(categorizedApp.Id, AppCategory.Productive, userAssigned: true);

        _ = await usageRepo.UpsertApplicationAsync("orphan.exe", "Orphan", @"C:\Apps\orphan.exe", AppCategory.Neutral, oldSeen);

        var excludedSite = await websiteRepo.UpsertWebsiteAsync("keep-excluded.org", AppCategory.Neutral, oldSeen);
        await websiteRepo.UpdateWebsiteExclusionAsync(excludedSite.Id, true);
        var newerTime = oldSeen.AddDays(5);
        await websiteRepo.UpsertWebsiteAsync("keep-excluded.org", AppCategory.Neutral, newerTime);
        // Out-of-order older upsert must never regress LastSeenUtc.
        var afterOlderUpsert = await websiteRepo.UpsertWebsiteAsync("keep-excluded.org", AppCategory.Neutral, oldSeen.AddDays(-10));
        Assert.Equal(newerTime.ToUniversalTime(), afterOlderUpsert.LastSeenUtc.ToUniversalTime());

        _ = await websiteRepo.UpsertWebsiteAsync("orphan-site.org", AppCategory.Neutral, oldSeen);

        var purgeResult = await usageRepo.PurgeHistoryOlderThanWithResultAsync(cutoff);
        Assert.True(purgeResult.Success);

        var remainingApps = (await usageRepo.GetAllApplicationsAsync()).Select(a => a.ExecutableName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("excluded.exe", remainingApps);
        Assert.Contains("custom.exe", remainingApps);
        Assert.DoesNotContain("orphan.exe", remainingApps);

        var remainingSites = (await websiteRepo.GetAllWebsitesAsync()).Select(w => w.Domain).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("keep-excluded.org", remainingSites);
        Assert.DoesNotContain("orphan-site.org", remainingSites);

        // Prepare external WAL database whose latest rows reside in -wal (not yet checkpointed).
        var extBackupDir = Path.Combine(_tempDir, "ext_wal_source");
        Directory.CreateDirectory(extBackupDir);
        var extDbPath = Path.Combine(extBackupDir, "external.db");
        var extOptions = new DatabaseOptions(extDbPath, Path.Combine(extBackupDir, "backups"));
        var extFactory = new SqliteConnectionFactory(extOptions);
        var extUsage = new SqliteUsageRepository(extFactory);
        await extUsage.InitializeAsync();
        await extUsage.UpsertApplicationAsync("walonly.exe", "WAL Restored App", @"C:\Apps\walonly.exe", AppCategory.Productive, DateTimeOffset.UtcNow);
        // Do NOT checkpoint or clear pools on extDbPath yet: keep active WAL frames present alongside file copy.
        SqliteConnection.ClearAllPools();

        var restored = await usageRepo.RestoreFromBackupAsync(extDbPath);
        Assert.True(restored);

        var restoredApps = (await usageRepo.GetAllApplicationsAsync()).Select(a => a.ExecutableName).ToList();
        Assert.Contains("walonly.exe", restoredApps);
    }

    [Fact]
    public async Task Phase6_FocusNotificationSuppression_And_IdnAndSubdomainLimits()
    {
        var (_, settingsRepo, websiteRepo, limitsRepo, focusRepo) = await CreateAllRepositoriesAsync("phase6_wellbeing.db");
        var settingsService = new SettingsService(settingsRepo);
        await settingsService.UpdateAsync(s => s.ShowFocusNotifications = false);

        var notifications = new RecordingNotificationService();
        var blocker = new RecordingWindowBlocker();
        var fg = new StartupBurstForegroundMonitor();

        await using var focus = new FocusSessionManager(fg, blocker, focusRepo, settingsRepo, notifications, null, settingsService);
        await focus.StartFocusAsync(new FocusSessionConfig
        {
            DurationMinutes = 25,
            EnforcementMode = FocusEnforcementMode.Strict,
            BlockedExecutables = ["chrome"] // intentionally omitted .exe to verify normalization
        });

        fg.EmitForeground(new ForegroundAppInfo(42, "chrome.exe", "Google Chrome", @"C:\Program Files\Chrome\chrome.exe", DateTimeOffset.UtcNow));

        Assert.Equal(1, blocker.MinimizeCount);
        Assert.Equal(1, focus.CurrentState.BlockedAttempts);
        Assert.Empty(notifications.Notifications); // ShowFocusNotifications = false must silence Focus alerts

        // IDN punycode normalization & security bounds
        Assert.Equal("xn--mnchen-3ya.de", WebsiteCategorizer.NormalizeDomain("https://münchen.de/news"));
        Assert.Equal("xn--mnchen-3ya.de", WebsiteCategorizer.NormalizeDomain("münchen.de"));
        Assert.Equal(string.Empty, WebsiteCategorizer.NormalizeDomain("localhost"));

        // Subdomain usage rollup for website limit
        await limitsRepo.UpsertLimitAsync(new UsageLimitRule
        {
            TargetType = LimitTargetType.Website,
            TargetKey = "youtube.com",
            DailyLimitMinutes = 1,
            IsEnabled = true
        });
        var site = await websiteRepo.UpsertWebsiteAsync("m.youtube.com", AppCategory.Entertainment, DateTimeOffset.UtcNow);
        var today = DateOnly.FromDateTime(DateTime.Now);
        await websiteRepo.RecordWebsiteActivityAsync(site.Id, today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), DateTime.Now.Hour, 65, 1, DateTimeOffset.UtcNow);

        var tracker = new StubUsageTracker { CurrentState = TrackingState.Active };
        await using var monitor = new WellbeingMonitorService(tracker, websiteRepo, limitsRepo, new StubBreaksRepository(), settingsRepo, notifications);
        await monitor.ReloadRulesAsync();
        var statuses = await monitor.GetCurrentLimitStatusesAsync();
        Assert.Single(statuses);
        Assert.Equal(65, statuses[0].UsedSecondsToday);
        Assert.Equal(LimitWarningState.Reached100, statuses[0].WarningState);
    }

    [Fact]
    public void Phase7And10_LoggerSanitization_And_AnalyticsBoundsGuards()
    {
        var msgWithEscapedQuote = "{\"objective\":\"fix \\\"secret\\\" auth\", \"token\":\"abc\\\"123\"}";
        var sanitized = MindTrackLogger.SanitizeMessage(msgWithEscapedQuote);
        Assert.DoesNotContain("fix", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("abc", sanitized, StringComparison.Ordinal);

        var prevEnv = Environment.GetEnvironmentVariable("MINDTRACK_DATA_DIR");
        try
        {
            Environment.SetEnvironmentVariable("MINDTRACK_DATA_DIR", @"D:\CustomPrivateData\TYME");
            var pathMsg = MindTrackLogger.SanitizeMessage(@"Opened D:\CustomPrivateData\TYME\logs\mindtrack.log");
            Assert.DoesNotContain("CustomPrivateData", pathMsg, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MINDTRACK_DATA_DIR", prevEnv);
        }

        // PredictiveAnalytics negative todayActiveSeconds should never yield negative predictions
        var predictor = new PredictiveAnalyticsService(() => DateTimeOffset.UtcNow);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var rows = new List<DailyUsageSummary>
        {
            new() { LocalDate = today.AddDays(-3).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), AppId = 1, ExecutableName = "a.exe", DisplayName = "A", Category = AppCategory.Productive, TotalActiveSeconds = 3600, SessionCount = 1, LongestSessionSeconds = 3600, LastUsedUtc = DateTimeOffset.UtcNow },
            new() { LocalDate = today.AddDays(-2).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), AppId = 1, ExecutableName = "a.exe", DisplayName = "A", Category = AppCategory.Productive, TotalActiveSeconds = 3600, SessionCount = 1, LongestSessionSeconds = 3600, LastUsedUtc = DateTimeOffset.UtcNow },
            new() { LocalDate = today.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), AppId = 1, ExecutableName = "a.exe", DisplayName = "A", Category = AppCategory.Productive, TotalActiveSeconds = 3600, SessionCount = 1, LongestSessionSeconds = 3600, LastUsedUtc = DateTimeOffset.UtcNow },
        };
        var forecast = predictor.BuildForecast(today, -500, rows, 7200);
        Assert.True(forecast.HasSufficientData);
        Assert.True(forecast.ExpectedDailyActiveSeconds >= 0);
    }

    private async Task<(SqliteUsageRepository Usage, SqliteSettingsRepository Settings, SqliteWebsiteRepository Website)> CreateRepositoriesAsync(string dbName)
    {
        var dbPath = Path.Combine(_tempDir, dbName);
        var factory = new SqliteConnectionFactory(new DatabaseOptions(dbPath, Path.Combine(_tempDir, "backups_" + dbName)));
        var usage = new SqliteUsageRepository(factory);
        await usage.InitializeAsync();
        return (usage, new SqliteSettingsRepository(factory), new SqliteWebsiteRepository(factory));
    }

    private async Task<(SqliteUsageRepository Usage, SqliteSettingsRepository Settings, SqliteWebsiteRepository Website, SqliteWellbeingRepository Limits, SqliteWellbeingRepository Focus)> CreateAllRepositoriesAsync(string dbName)
    {
        var dbPath = Path.Combine(_tempDir, dbName);
        var factory = new SqliteConnectionFactory(new DatabaseOptions(dbPath, Path.Combine(_tempDir, "backups_" + dbName)));
        var usage = new SqliteUsageRepository(factory);
        await usage.InitializeAsync();
        var wellbeing = new SqliteWellbeingRepository(factory);
        return (
            usage,
            new SqliteSettingsRepository(factory),
            new SqliteWebsiteRepository(factory),
            wellbeing,
            wellbeing);
    }

    private static async Task<(int ExitCode, string Output)> RunPowerShellAsync(
        string scriptPath,
        string scriptArgs,
        string pfxPath = "",
        string pfxPassword = "")
    {
        var psi = new ProcessStartInfo("powershell")
        {
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" {scriptArgs}",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment["MINDTRACK_SIGN_CERT_THUMBPRINT"] = string.Empty;
        psi.Environment["MINDTRACK_SIGN_PFX_PATH"] = pfxPath;
        psi.Environment["MINDTRACK_SIGN_PFX_PASSWORD"] = pfxPassword;

        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return (proc.ExitCode, stdout + "\n" + stderr);
    }

    private static string FindRepoRoot([CallerFilePath] string callerFile = "")
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(callerFile)!);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "MindTrack.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("MindTrack.sln not found.");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { /* Best-effort test cleanup. */ }
    }

    private sealed class StartupBurstForegroundMonitor : IForegroundMonitor
    {
        public event EventHandler<ForegroundAppInfo?>? ForegroundChanged;
        public event EventHandler<string>? HookFaulted { add { } remove { } }
        public void Start() { }
        public bool TryStart(out string? error)
        {
            error = null;
            ForegroundChanged?.Invoke(this, new ForegroundAppInfo(101, "code.exe", "VS Code", @"C:\Apps\Code\code.exe", DateTimeOffset.UtcNow));
            return true;
        }
        public void Stop() { }
        public ForegroundAppInfo? GetCurrentForegroundApp() => new(101, "code.exe", "VS Code", @"C:\Apps\Code\code.exe", DateTimeOffset.UtcNow);
        public void EmitForeground(ForegroundAppInfo app) => ForegroundChanged?.Invoke(this, app);
        public void Dispose() { }
    }

    private sealed class StubInsightsService : IInsightsService
    {
        public IReadOnlyList<SmartInsightItem> GenerateDashboardInsights(DashboardSnapshot snapshot) => [];
    }

    private sealed class StubIdleDetector : IIdleDetector
    {
        public TimeSpan GetTimeSinceLastInput() => TimeSpan.Zero;
        public bool IsIdle(TimeSpan threshold) => false;
    }

    private sealed class StubSystemEventMonitor : ISystemEventMonitor
    {
        public event EventHandler<bool>? SessionLockChanged { add { } remove { } }
        public event EventHandler<bool>? PowerStateChanged { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class NoOpWindowBlocker : IWindowBlocker
    {
        public bool TryMinimizeForegroundWindow(int expectedProcessId, string executableName) => true;
    }

    private sealed class RecordingWindowBlocker : IWindowBlocker
    {
        public int MinimizeCount { get; private set; }
        public bool TryMinimizeForegroundWindow(int expectedProcessId, string executableName)
        {
            MinimizeCount++;
            return true;
        }
    }

    private sealed class RecordingNotificationService : INotificationService
    {
        public List<(string Title, string Message, bool Warning)> Notifications { get; } = [];
        public void ShowNotification(string title, string message, bool isWarning = false)
            => Notifications.Add((title, message, isWarning));
    }

    private sealed class InMemoryRegistryStore : IRegistryValueStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
        public string? GetStringValue(string subKeyPath, string? valueName) => _values.GetValueOrDefault($"{subKeyPath}|{valueName}");
        public void SetStringValue(string subKeyPath, string? valueName, string value) => _values[$"{subKeyPath}|{valueName}"] = value;
        public void DeleteValue(string subKeyPath, string? valueName) => _values.Remove($"{subKeyPath}|{valueName}");
        public void DeleteKeyTree(string subKeyPath) { }
    }

    private sealed class StubBreaksRepository : IBreaksRepository
    {
        public Task<IReadOnlyList<BreakRule>> GetAllBreakRulesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<BreakRule>>([]);
        public Task<BreakRule> UpsertBreakRuleAsync(BreakRule rule, CancellationToken ct = default) => Task.FromResult(rule);
        public Task DeleteBreakRuleAsync(long ruleId, CancellationToken ct = default) => Task.CompletedTask;
        public Task RecordBreakActionAsync(BreakHistoryRecord record, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<BreakHistoryRecord>> GetRecentBreakHistoryAsync(int count = 30, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<BreakHistoryRecord>>([]);
    }

    private sealed class StubUsageTracker : IUsageTracker
    {
        public TrackingState CurrentState { get; set; } = TrackingState.Active;
        public ForegroundAppInfo? CurrentApp => null;
        public bool IsPaused => false;
        public event EventHandler<TrackingState>? TrackingStateChanged { add { } remove { } }
        public event EventHandler<ForegroundAppInfo?>? CurrentAppChanged { add { } remove { } }
        public event EventHandler? UsageDataFlushed { add { } remove { } }
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task PauseAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ResumeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task FlushPendingAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void ReloadSettings(UserSettings settings) { }
        public void InvalidateAppCache() { }
        public Task<DashboardSnapshot> GetDashboardSnapshotAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult(new DashboardSnapshot());
        public Task<IReadOnlyDictionary<string, long>> GetTodayActiveSecondsByAppAsync(DateOnly date, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
