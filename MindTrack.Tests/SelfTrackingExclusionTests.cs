using System.Diagnostics;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;
using MindTrack.Data.Database;
using MindTrack.Data.Repositories;
using MindTrack.Intelligence;
using MindTrack.Intelligence.Analytics;
using MindTrack.Tracking.ForegroundMonitor;
using MindTrack.Tracking.ProcessMonitor;
using MindTrack.Tracking.SessionManager;
using Xunit;

namespace MindTrack.Tests;

public sealed class SelfTrackingExclusionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SqliteUsageRepository _usageRepo;
    private readonly SqliteSettingsRepository _settingsRepo;

    public SelfTrackingExclusionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"MindTrackSelfExclusion_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        var options = new DatabaseOptions(Path.Combine(_tempDir, "self_exclusion.db"), Path.Combine(_tempDir, "backups"));
        var factory = new SqliteConnectionFactory(options);
        _usageRepo = new SqliteUsageRepository(factory);
        _settingsRepo = new SqliteSettingsRepository(factory);
    }

    [Fact]
    public void WindowProcessResolver_ExcludesOwnProcessPid_AcrossRepeatedSwitchesAndUwp()
    {
        var ownPid = (uint)Environment.ProcessId;
        var selfHwnd = new IntPtr(9001);
        var chromeHwnd = new IntPtr(9002);
        var braveHwnd = new IntPtr(9003);
        var codeHwnd = new IntPtr(9004);
        var uwpHostHwnd = new IntPtr(9005);

        var probe = new FakeWindowProcessProbe()
            .WithWindow(selfHwnd, ownPid, @"D:\Screentime\MindTrack.App\bin\Release\net10.0-windows\MindTrack.exe", "TYME")
            .WithWindow(chromeHwnd, 41001, @"C:\Program Files\Google\Chrome\Application\chrome.exe", "Google Chrome")
            .WithWindow(braveHwnd, 41002, @"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe", "Brave Browser")
            .WithWindow(codeHwnd, 41003, @"C:\Users\dev\AppData\Local\Programs\Microsoft VS Code\Code.exe", "Visual Studio Code")
            .WithWindow(uwpHostHwnd, 41004, @"C:\Windows\System32\ApplicationFrameHost.exe", "Application Frame Host", uwpChildPid: ownPid);

        var resolver = new WindowProcessResolver(probe);

        Assert.Null(resolver.ResolveFromWindow(selfHwnd));

        var sequence = new[]
        {
            (chromeHwnd, "chrome.exe"),
            (selfHwnd, (string?)null),
            (braveHwnd, "brave.exe"),
            (selfHwnd, (string?)null),
            (codeHwnd, "code.exe"),
            (selfHwnd, (string?)null),
            (chromeHwnd, "chrome.exe")
        };

        foreach (var (hwnd, expectedExe) in sequence)
        {
            var resolved = resolver.ResolveFromWindow(hwnd);
            if (expectedExe is null)
            {
                Assert.Null(resolved);
            }
            else
            {
                Assert.NotNull(resolved);
                Assert.Equal(expectedExe, resolved!.ExecutableName);
            }
        }

        // If UWP child PID matches our own process ID, UWP resolution never adopts our own executable identity.
        var uwpResolved = resolver.ResolveFromWindow(uwpHostHwnd);
        Assert.NotNull(uwpResolved);
        Assert.Equal("applicationframehost.exe", uwpResolved!.ExecutableName);
    }

    [Fact]
    public async Task Engine_RepeatedSwitchingBetweenSelfChromeBraveAndCategories_ExcludesSelfAndPreservesExactTotals()
    {
        var fg = new TestForegroundMonitor();
        var idle = new ControlledIdleDetector();
        var sys = new TestSystemEventMonitor();

        await _usageRepo.InitializeAsync();
        await _settingsRepo.SaveSettingsAsync(new UserSettings
        {
            TrackingEnabled = true,
            IdleThresholdSeconds = 180
        });

        await using var engine = new UsageTrackingEngine(
            fg,
            idle,
            sys,
            _usageRepo,
            _settingsRepo,
            new Milestone1InsightsService(),
            recoveryDirectory: Path.Combine(_tempDir, "journal"));

        await engine.StartAsync();

        var chrome = new ForegroundAppInfo(2001, "chrome.exe", "Google Chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", DateTimeOffset.UtcNow);
        var brave = new ForegroundAppInfo(2002, "brave.exe", "Brave", @"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe", DateTimeOffset.UtcNow);
        var code = new ForegroundAppInfo(2003, "code.exe", "Visual Studio Code", @"C:\Program Files\Microsoft VS Code\Code.exe", DateTimeOffset.UtcNow);
        var valorant = new ForegroundAppInfo(2004, "valorant.exe", "VALORANT", @"C:\Riot Games\VALORANT\live\valorant.exe", DateTimeOffset.UtcNow);

        var wall = DateTimeOffset.UtcNow;
        if (wall.ToLocalTime().Minute >= 54)
            wall = wall.AddMinutes(60 - wall.ToLocalTime().Minute + 2);
        var mono = Stopwatch.GetTimestamp();

        async Task StepAsync(int advanceSeconds, ForegroundAppInfo? nextApp)
        {
            wall = wall.AddSeconds(advanceSeconds);
            mono += advanceSeconds * Stopwatch.Frequency;
            await engine.EvaluateStepForTestAsync(wall, mono, hasAppOverride: true, appOverride: nextApp);
        }

        var startDate = DateOnly.FromDateTime(wall.ToLocalTime().DateTime);

        // Begin in Chrome (0s), stay 10s, switch to TYME/MindTrack (null) for 25s
        await StepAsync(0, chrome);
        await StepAsync(10, null);
        Assert.Null(engine.CurrentApp);

        // Stay 25s in self -> switch to Brave (15s) -> back to self (30s)
        await StepAsync(25, brave);
        await StepAsync(15, null);

        // Stay 30s in self -> VS Code (20s) -> self (12s) -> VALORANT (8s) -> self (18s) -> Chrome (14s) -> self (5s)
        await StepAsync(30, code);
        await StepAsync(20, null);
        await StepAsync(12, valorant);
        await StepAsync(8, null);
        await StepAsync(18, chrome);
        await StepAsync(14, null);
        await StepAsync(5, null);

        var endDate = DateOnly.FromDateTime(wall.ToLocalTime().DateTime);
        var stopResult = await engine.StopWithResultAsync();
        Assert.True(stopResult.IsSuccess);

        var analytics = new UsageAnalyticsService(_usageRepo);
        var report = await analytics.BuildReportAsync(startDate, endDate);

        // Chrome (10 + 14 = 24) + Brave (15) + VS Code (20) + VALORANT (8) = 67s exact. Self-time (25+30+12+18+5 = 90s) excluded.
        Assert.Equal(67, report.TotalActiveSeconds);
        Assert.Equal(0, report.TotalIdleSeconds);
        Assert.Equal(20, report.ProductiveSeconds);
        Assert.Equal(8, report.UnproductiveSeconds);
        Assert.Equal(39, report.NeutralSeconds);

        Assert.Equal(4, report.Applications.Count);
        Assert.Equal(24, report.Applications.Single(a => a.ExecutableName == "chrome.exe").ActiveSeconds);
        Assert.Equal(15, report.Applications.Single(a => a.ExecutableName == "brave.exe").ActiveSeconds);
        Assert.Equal(20, report.Applications.Single(a => a.ExecutableName == "code.exe").ActiveSeconds);
        Assert.Equal(8, report.Applications.Single(a => a.ExecutableName == "valorant.exe").ActiveSeconds);
        Assert.DoesNotContain(report.Applications, a =>
            a.ExecutableName.Contains("mindtrack", StringComparison.OrdinalIgnoreCase) ||
            a.ExecutableName.Contains("tyme", StringComparison.OrdinalIgnoreCase));

        // Verify CSV & PDF export reflect exact non-self totals cleanly.
        var csvPath = Path.Combine(_tempDir, "self_exclusion_report.csv");
        await ReportExporter.ExportCsvAsync(report, csvPath);
        var csvLines = await File.ReadAllLinesAsync(csvPath);
        Assert.DoesNotContain(csvLines.Skip(1), l => l.Contains("mindtrack", StringComparison.OrdinalIgnoreCase));

        if (startDate == endDate)
        {
            var snap = await engine.GetDashboardSnapshotAsync(endDate);
            Assert.Equal(67, snap.TotalActiveSeconds);
            Assert.Equal(0, snap.TotalIdleSeconds);
            Assert.Equal(20, snap.ProductiveSeconds);
            Assert.Equal(8, snap.GamingSeconds);
            Assert.Equal(39, snap.NeutralSeconds);
            Assert.Equal(0, snap.EntertainmentSeconds);
            Assert.Equal(0, snap.SocialSeconds);
            Assert.Equal(4, snap.TopApplications.Count);

            // Chrome's 10s + 14s sessions must remain separated across the TYME focus gap (never bridged).
            var sessions = await _usageRepo.GetSessionsForDateAsync(endDate);
            var chromeSessions = sessions.Where(s => s.ExecutableName == "chrome.exe").ToList();
            Assert.Equal(2, chromeSessions.Count);
            Assert.Equal([10, 14], chromeSessions.Select(s => s.ActiveSeconds).OrderBy(x => x).ToArray());
        }
    }

    [Fact]
    public async Task Engine_IdleAfterSwitchingToSelfWindow_DoesNotStealPriorAppActiveTime()
    {
        var fg = new TestForegroundMonitor();
        var idle = new ControlledIdleDetector();
        var sys = new TestSystemEventMonitor();

        await _usageRepo.InitializeAsync();
        await _settingsRepo.SaveSettingsAsync(new UserSettings
        {
            TrackingEnabled = true,
            IdleThresholdSeconds = 30
        });

        await using var engine = new UsageTrackingEngine(
            fg,
            idle,
            sys,
            _usageRepo,
            _settingsRepo,
            new Milestone1InsightsService(),
            recoveryDirectory: Path.Combine(_tempDir, "journal_idle"));

        await engine.StartAsync();

        var chrome = new ForegroundAppInfo(3001, "chrome.exe", "Google Chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", DateTimeOffset.UtcNow);
        var wall = DateTimeOffset.UtcNow;
        if (wall.ToLocalTime().Minute >= 54)
            wall = wall.AddMinutes(60 - wall.ToLocalTime().Minute + 2);
        var mono = Stopwatch.GetTimestamp();

        // Active in Chrome for 60s
        await engine.EvaluateStepForTestAsync(wall, mono, hasAppOverride: true, appOverride: chrome);
        wall = wall.AddSeconds(60);
        mono += 60 * Stopwatch.Frequency;
        await engine.EvaluateStepForTestAsync(wall, mono, hasAppOverride: true, appOverride: null);

        // User switched to TYME/MindTrack with mouse click, then went idle for 35s while TYME remained focused.
        wall = wall.AddSeconds(15);
        mono += 15 * Stopwatch.Frequency;
        idle.TimeSinceLastInput = TimeSpan.FromSeconds(15);
        await engine.EvaluateStepForTestAsync(wall, mono, hasAppOverride: false, appOverride: null);

        wall = wall.AddSeconds(20);
        mono += 20 * Stopwatch.Frequency;
        idle.TimeSinceLastInput = TimeSpan.FromSeconds(35);
        idle.IsIdleResult = true;
        await engine.EvaluateStepForTestAsync(wall, mono, hasAppOverride: false, appOverride: null);

        Assert.Equal(TrackingState.Idle, engine.CurrentState);

        var endDate = DateOnly.FromDateTime(wall.ToLocalTime().DateTime);
        var startDate = DateOnly.FromDateTime(wall.AddSeconds(-95).ToLocalTime().DateTime);
        var stopResult = await engine.StopWithResultAsync();
        Assert.True(stopResult.IsSuccess);

        var range = await _usageRepo.GetUsageRangeAsync(startDate, endDate);
        var chromeSummary = Assert.Single(range, r => r.ExecutableName == "chrome.exe");
        Assert.Equal(60, chromeSummary.TotalActiveSeconds);
        Assert.Equal(0, chromeSummary.TotalIdleSeconds);
    }

    [Fact]
    public async Task Engine_PauseLockAndSelfSwitching_PreservesBoundariesWithoutDoubleCounting()
    {
        var fg = new TestForegroundMonitor();
        var idle = new ControlledIdleDetector();
        var sys = new TestSystemEventMonitor();

        await _usageRepo.InitializeAsync();
        await _settingsRepo.SaveSettingsAsync(new UserSettings
        {
            TrackingEnabled = true,
            IdleThresholdSeconds = 180
        });

        await using var engine = new UsageTrackingEngine(
            fg,
            idle,
            sys,
            _usageRepo,
            _settingsRepo,
            new Milestone1InsightsService(),
            recoveryDirectory: Path.Combine(_tempDir, "journal_boundaries"));

        await engine.StartAsync();

        var chrome = new ForegroundAppInfo(4001, "chrome.exe", "Google Chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", DateTimeOffset.UtcNow);
        var brave = new ForegroundAppInfo(4002, "brave.exe", "Brave", @"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe", DateTimeOffset.UtcNow);

        var wall = DateTimeOffset.UtcNow;
        if (wall.ToLocalTime().Minute >= 54)
            wall = wall.AddMinutes(60 - wall.ToLocalTime().Minute + 2);
        var mono = Stopwatch.GetTimestamp();
        var startDate = DateOnly.FromDateTime(wall.ToLocalTime().DateTime);

        // 12s Chrome -> switch to TYME (null) -> Pause while in TYME -> Resume into TYME -> switch to Brave (18s) -> switch to TYME
        await engine.EvaluateStepForTestAsync(wall, mono, hasAppOverride: true, appOverride: chrome);
        wall = wall.AddSeconds(12);
        mono += 12 * Stopwatch.Frequency;
        await engine.EvaluateStepForTestAsync(wall, mono, hasAppOverride: true, appOverride: null);

        await engine.PauseAsync();
        Assert.Equal(TrackingState.Paused, engine.CurrentState);
        wall = wall.AddSeconds(20);
        mono += 20 * Stopwatch.Frequency;
        await engine.EvaluateStepForTestAsync(wall, mono, hasAppOverride: false, appOverride: null);

        await engine.ResumeAsync();
        wall = wall.AddSeconds(15);
        mono += 15 * Stopwatch.Frequency;
        await engine.EvaluateStepForTestAsync(wall, mono, hasAppOverride: true, appOverride: brave);

        wall = wall.AddSeconds(18);
        mono += 18 * Stopwatch.Frequency;
        await engine.EvaluateStepForTestAsync(wall, mono, hasAppOverride: true, appOverride: chrome);

        wall = wall.AddSeconds(10);
        mono += 10 * Stopwatch.Frequency;
        await engine.EvaluateStepForTestAsync(wall, mono, hasAppOverride: true, appOverride: null);

        var endDate = DateOnly.FromDateTime(wall.ToLocalTime().DateTime);
        var stopResult = await engine.StopWithResultAsync();
        Assert.True(stopResult.IsSuccess);

        var range = await _usageRepo.GetUsageRangeAsync(startDate, endDate);
        Assert.Equal(22, range.Single(r => r.ExecutableName == "chrome.exe").TotalActiveSeconds);
        Assert.Equal(18, range.Single(r => r.ExecutableName == "brave.exe").TotalActiveSeconds);
        Assert.Equal(40, range.Sum(r => r.TotalActiveSeconds));
    }

    [Fact]
    public async Task Engine_ChromeToTymeToChrome_RapidSubSecondAndMultiSecondSwitching_DoesNotDoubleCountOrDrop()
    {
        var fg = new TestForegroundMonitor();
        var idle = new ControlledIdleDetector();
        var sys = new TestSystemEventMonitor();

        await _usageRepo.InitializeAsync();
        await _settingsRepo.SaveSettingsAsync(new UserSettings
        {
            TrackingEnabled = true,
            IdleThresholdSeconds = 180
        });

        await using var engine = new UsageTrackingEngine(
            fg,
            idle,
            sys,
            _usageRepo,
            _settingsRepo,
            new Milestone1InsightsService(),
            recoveryDirectory: Path.Combine(_tempDir, "journal_rapid"));

        await engine.StartAsync();

        var chrome = new ForegroundAppInfo(5001, "chrome.exe", "Google Chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", DateTimeOffset.UtcNow);
        var brave = new ForegroundAppInfo(5002, "brave.exe", "Brave", @"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe", DateTimeOffset.UtcNow);
        var code = new ForegroundAppInfo(5003, "code.exe", "Visual Studio Code", @"C:\Program Files\Microsoft VS Code\Code.exe", DateTimeOffset.UtcNow);

        var wall = DateTimeOffset.UtcNow;
        if (wall.ToLocalTime().Minute >= 54)
            wall = wall.AddMinutes(60 - wall.ToLocalTime().Minute + 2);
        var mono = Stopwatch.GetTimestamp();
        var startDate = DateOnly.FromDateTime(wall.ToLocalTime().DateTime);

        async Task AdvanceMsAsync(int ms, ForegroundAppInfo? nextApp)
        {
            wall = wall.AddMilliseconds(ms);
            mono += (long)(ms * (Stopwatch.Frequency / 1000.0));
            await engine.EvaluateStepForTestAsync(wall, mono, hasAppOverride: true, appOverride: nextApp);
        }

        // Exact Chrome->TYME->Chrome->TYME->Brave->Code->TYME->Chrome sequence with sub-second bursts:
        // Chrome: 2000ms + 2500ms + 2500ms = 7000ms (7s)
        // TYME: 1500ms + 1800ms + 1200ms = 4500ms (0s counted)
        // Brave: 3000ms (3s), Code: 2000ms (2s)
        await AdvanceMsAsync(0, chrome);
        await AdvanceMsAsync(2000, null);
        await AdvanceMsAsync(1500, chrome);
        await AdvanceMsAsync(2500, null);
        await AdvanceMsAsync(1800, brave);
        await AdvanceMsAsync(3000, code);
        await AdvanceMsAsync(2000, null);
        await AdvanceMsAsync(1200, chrome);
        await AdvanceMsAsync(2500, null);

        var endDate = DateOnly.FromDateTime(wall.ToLocalTime().DateTime);
        var stopResult = await engine.StopWithResultAsync();
        Assert.True(stopResult.IsSuccess);

        var range = await _usageRepo.GetUsageRangeAsync(startDate, endDate);
        Assert.Equal(7, range.Single(r => r.ExecutableName == "chrome.exe").TotalActiveSeconds);
        Assert.Equal(3, range.Single(r => r.ExecutableName == "brave.exe").TotalActiveSeconds);
        Assert.Equal(2, range.Single(r => r.ExecutableName == "code.exe").TotalActiveSeconds);
        Assert.Equal(12, range.Sum(r => r.TotalActiveSeconds));
    }

    [Fact]
    public async Task Engine_ForegroundHookFaultAndRecoveryDuringSelfAndChromeSwitching_ResumesCleanly()
    {
        var fg = new TestForegroundMonitor();
        var idle = new ControlledIdleDetector();
        var sys = new TestSystemEventMonitor();

        await _usageRepo.InitializeAsync();
        await _settingsRepo.SaveSettingsAsync(new UserSettings
        {
            TrackingEnabled = true,
            IdleThresholdSeconds = 180
        });

        await using var engine = new UsageTrackingEngine(
            fg,
            idle,
            sys,
            _usageRepo,
            _settingsRepo,
            new Milestone1InsightsService(),
            recoveryDirectory: Path.Combine(_tempDir, "journal_recovery"));

        await engine.StartAsync();

        var chrome = new ForegroundAppInfo(6001, "chrome.exe", "Google Chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", DateTimeOffset.UtcNow);
        var wall = DateTimeOffset.UtcNow;
        if (wall.ToLocalTime().Minute >= 54)
            wall = wall.AddMinutes(60 - wall.ToLocalTime().Minute + 2);
        var mono = Stopwatch.GetTimestamp();
        var startDate = DateOnly.FromDateTime(wall.ToLocalTime().DateTime);

        await engine.EvaluateStepForTestAsync(wall, mono, hasAppOverride: true, appOverride: chrome);
        wall = wall.AddSeconds(8);
        mono += 8 * Stopwatch.Frequency;
        await engine.EvaluateStepForTestAsync(wall, mono, hasAppOverride: true, appOverride: null);

        // Simulate Win32 foreground hook fault while user is on TYME, followed by hook recovery back to Active + Chrome.
        fg.HookActive = false;
        fg.RaiseFault("Simulated WinEvent hook disconnect");
        wall = wall.AddSeconds(2);
        mono += 2 * Stopwatch.Frequency;
        await engine.EvaluateStepForTestAsync(wall, mono, hasAppOverride: false, appOverride: null);
        Assert.Equal(TrackingState.Recovering, engine.CurrentState);

        fg.HookActive = true;
        fg.Current = chrome;
        wall = wall.AddSeconds(35);
        mono += 35 * Stopwatch.Frequency;
        await engine.RunBackgroundStepAsync(wall, mono);
        Assert.Equal(TrackingState.Active, engine.CurrentState);

        wall = wall.AddSeconds(9);
        mono += 9 * Stopwatch.Frequency;
        await engine.EvaluateStepForTestAsync(wall, mono, hasAppOverride: true, appOverride: null);

        var endDate = DateOnly.FromDateTime(wall.ToLocalTime().DateTime);
        var stopResult = await engine.StopWithResultAsync();
        Assert.True(stopResult.IsSuccess);

        var range = await _usageRepo.GetUsageRangeAsync(startDate, endDate);
        Assert.Equal(17, range.Single(r => r.ExecutableName == "chrome.exe").TotalActiveSeconds);
        Assert.Equal(17, range.Sum(r => r.TotalActiveSeconds));
    }

    [Fact]
    public void Win32EventHost_ResolvesChromeAndSelfPidCorrectlyWithoutSelfTracking()
    {
        var ownPid = (uint)Environment.ProcessId;
        var selfHwnd = new IntPtr(7701);
        var chromeHwnd = new IntPtr(7702);
        var probe = new FakeWindowProcessProbe()
            .WithWindow(selfHwnd, ownPid, @"D:\Screentime\MindTrack.App\bin\Release\net10.0-windows\MindTrack.exe", "TYME")
            .WithWindow(chromeHwnd, 51001, @"C:\Program Files\Google\Chrome\Application\chrome.exe", "Google Chrome");

        var resolver = new WindowProcessResolver(probe);
        using var host = new Win32EventHost(resolver);
        _ = host.TryStart(out _);
        try
        {
            Assert.Null(resolver.ResolveFromWindow(selfHwnd));
            var resolved = resolver.ResolveFromWindow(chromeHwnd);
            Assert.NotNull(resolved);
            Assert.Equal("chrome.exe", resolved!.ExecutableName);
        }
        finally
        {
            host.Stop();
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { /* best effort */ }
    }

    private sealed class FakeWindowProcessProbe : IWindowProcessSystemProbe
    {
        private readonly Dictionary<IntPtr, (uint Pid, string? Path, string? FileDesc, uint UwpChildPid)> _windows = [];

        public FakeWindowProcessProbe WithWindow(
            IntPtr hwnd,
            uint pid,
            string? path,
            string? fileDesc,
            uint uwpChildPid = 0)
        {
            _windows[hwnd] = (pid, path, fileDesc, uwpChildPid);
            return this;
        }

        public bool IsValidWindow(IntPtr hwnd) => _windows.ContainsKey(hwnd);
        public uint GetWindowProcessId(IntPtr hwnd) => _windows.TryGetValue(hwnd, out var v) ? v.Pid : 0;
        public string? TryGetExecutablePath(uint pid) => _windows.Values.FirstOrDefault(v => v.Pid == pid).Path;
        public string? TryGetPackageFamilyName(uint pid) => null;
        public string? TryGetFallbackProcessName(uint pid) => null;
        public uint ResolveUwpChildProcessId(IntPtr parentHwnd, uint hostPid, int ownProcessId) =>
            _windows.TryGetValue(parentHwnd, out var v) ? v.UwpChildPid : 0;
        public string? GetFileDescription(string? exePath) =>
            _windows.Values.FirstOrDefault(v => string.Equals(v.Path, exePath, StringComparison.OrdinalIgnoreCase)).FileDesc;
    }

    private sealed class TestForegroundMonitor : IForegroundMonitor
    {
        public ForegroundAppInfo? Current { get; set; }
        public event EventHandler<ForegroundAppInfo?>? ForegroundChanged;
        public event EventHandler<string>? HookFaulted;
        public bool HookActive { get; set; } = true;
        public bool IsHookActive => HookActive;
        public bool TryStart(out string? error) { error = HookActive ? null : "Hook inactive"; return HookActive; }
        public void Start() { }
        public void Stop() { }
        public ForegroundAppInfo? GetCurrentForegroundApp() => Current;
        public void Dispose() { }

        public void Raise(ForegroundAppInfo? app)
        {
            Current = app;
            ForegroundChanged?.Invoke(this, app);
        }

        public void RaiseFault(string reason)
        {
            HookActive = false;
            HookFaulted?.Invoke(this, reason);
        }
    }

    private sealed class ControlledIdleDetector : IIdleDetector
    {
        public TimeSpan TimeSinceLastInput { get; set; } = TimeSpan.Zero;
        public bool IsIdleResult { get; set; }

        public TimeSpan GetTimeSinceLastInput() => TimeSinceLastInput;
        public bool IsIdle(TimeSpan threshold) => IsIdleResult;
        public IdleEvaluation EvaluateIdle(TimeSpan threshold, bool keepActiveDuringMedia, int foregroundPid, string? foregroundExe) =>
            new(IsIdleResult, TimeSinceLastInput, false, MeasurementUnavailable: false);
    }

    private sealed class TestSystemEventMonitor : ISystemEventMonitor
    {
        public event EventHandler<bool>? SessionLockChanged { add { } remove { } }
        public event EventHandler<bool>? PowerStateChanged { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }
}
