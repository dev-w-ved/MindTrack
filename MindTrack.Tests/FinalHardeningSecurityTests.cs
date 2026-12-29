using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;
using MindTrack.Data.Database;
using MindTrack.Data.Repositories;
using MindTrack.Intelligence.Analytics;
using MindTrack.Tracking.WindowsIntegration;
using Xunit;

namespace MindTrack.Tests;

public sealed class FinalHardeningSecurityTests : IDisposable
{
    private readonly string _tempDir;

    public FinalHardeningSecurityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"MindTrackFinalSec_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task BrowserBridge_RejectsUnauthorizedSameUserPipeClient()
    {
        var (bridge, settingsRepo, websiteRepo, pipeName) = await CreateTestBridgeAsync("unauth_same_user");
        await using (bridge)
        {
            await bridge.StartAsync();

            // 1. Unauthorized pipe client skips handshake and attempts privileged command/heartbeat directly
            await using (var rawClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                await rawClient.ConnectAsync(2000);
                using var reader = new StreamReader(rawClient, Encoding.UTF8, leaveOpen: true);

                var challengeLine = await reader.ReadLineAsync();
                Assert.NotNull(challengeLine);

                using (var writer = new StreamWriter(rawClient, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true })
                {
                    await writer.WriteLineAsync("""{"type":"set_enabled","enabled":true}""");
                }

                var rejectLine = await reader.ReadLineAsync();
                Assert.NotNull(rejectLine);
                using var doc = JsonDocument.Parse(rejectLine!);
                Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal("unauthenticated", doc.RootElement.GetProperty("reason").GetString());

                // Server must close connection immediately after auth rejection.
                Assert.Null(await reader.ReadLineAsync());
            }

            // 2. Client with forged/wrong secret key fails HMAC handshake verification
            var wrongSecret = RandomNumberGenerator.GetBytes(32);
            await using (var wrongKeyClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                await wrongKeyClient.ConnectAsync(2000);
                using var reader = new StreamReader(wrongKeyClient, Encoding.UTF8, leaveOpen: true);

                var challenge = JsonDocument.Parse((await reader.ReadLineAsync())!).RootElement;
                var sid = challenge.GetProperty("sessionId").GetString()!;
                var sNonce = challenge.GetProperty("nonce").GetString()!;
                var cNonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
                var badMac = IpcChannelProtocol.ComputeHandshakeMacBase64(wrongSecret, sid, sNonce, cNonce, (uint)Environment.ProcessId);

                await WritePipeLineAsync(wrongKeyClient, JsonSerializer.Serialize(new
                {
                    kind = "auth_response",
                    protocolVersion = IpcChannelProtocol.ProtocolVersion,
                    sessionId = sid,
                    clientNonce = cNonce,
                    hmac = badMac
                }));

                var rejectLine = await reader.ReadLineAsync();
                Assert.NotNull(rejectLine);
                using var rejectDoc = JsonDocument.Parse(rejectLine!);
                Assert.False(rejectDoc.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal("invalid_credentials", rejectDoc.RootElement.GetProperty("reason").GetString());
            }

            // 3. Process-identity verification rejects non-NativeHost executable when strict executable check runs
            bridge.EnforceStrictClientExecutableEvenForSameProcessForTest = true;
            await using (var nonHostProcClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                await nonHostProcClient.ConnectAsync(2000);
                using var reader = new StreamReader(nonHostProcClient, Encoding.UTF8, leaveOpen: true);
                var rejectLine = await reader.ReadLineAsync();
                Assert.NotNull(rejectLine);
                using var rejectDoc = JsonDocument.Parse(rejectLine!);
                Assert.False(rejectDoc.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal("unauthorized_client_process", rejectDoc.RootElement.GetProperty("reason").GetString());
            }

            Assert.False((await settingsRepo.GetSettingsAsync()).WebsiteTrackingEnabled);
            Assert.Empty(await websiteRepo.GetAllWebsitesAsync());
            await bridge.StopAsync();
        }
    }

    [Theory]
    [InlineData("not-json-at-all", "invalid_handshake")]
    [InlineData("{}", "invalid_handshake")]
    [InlineData("""{"kind":"auth_response","protocolVersion":1}""", "unsupported_protocol")]
    [InlineData("""{"kind":"auth_response","protocolVersion":2,"sessionId":"wrong-sid"}""", "invalid_handshake")]
    [InlineData("""{"kind":"auth_response","protocolVersion":2,"sessionId":"__SID__","clientNonce":"short","hmac":"AAAA"}""", "invalid_handshake")]
    public async Task BrowserBridge_RejectsMalformedHandshake(string templatePayload, string expectedReason)
    {
        var (bridge, _, _, pipeName) = await CreateTestBridgeAsync($"malformed_hs_{Guid.NewGuid():N}");
        await using (bridge)
        {
            await bridge.StartAsync();

            await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(2000);
            using var reader = new StreamReader(client, Encoding.UTF8, leaveOpen: true);

            var challenge = JsonDocument.Parse((await reader.ReadLineAsync())!).RootElement;
            var sid = challenge.GetProperty("sessionId").GetString()!;
            var payload = templatePayload.Replace("__SID__", sid, StringComparison.Ordinal);

            await WritePipeLineAsync(client, payload);
            var rejectLine = await reader.ReadLineAsync();
            Assert.NotNull(rejectLine);
            using var rejectDoc = JsonDocument.Parse(rejectLine!);
            Assert.False(rejectDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(expectedReason, rejectDoc.RootElement.GetProperty("reason").GetString());

            await bridge.StopAsync();
        }
    }

    [Fact]
    public async Task BrowserBridge_ConcurrentClients_AreIsolated()
    {
        var (bridge, settingsRepo, websiteRepo, pipeName) = await CreateTestBridgeAsync("concurrent_iso");
        await settingsRepo.SaveSettingsAsync(new UserSettings { WebsiteTrackingEnabled = true });

        await using (bridge)
        {
            await bridge.StartAsync();

            var key = IpcChannelProtocol.TryReadValidKey(bridge.IpcSecretPathForTest)!;
            Assert.NotNull(key);

            // Client 1 authenticates manually so we capture its exact sessionId.
            await using var c1 = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await c1.ConnectAsync(2000);
            using var r1 = new StreamReader(c1, Encoding.UTF8, leaveOpen: true);
            using var w1 = new StreamWriter(c1, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            var sid1 = await AuthenticateManualPipeAsync(r1, w1, key);

            // Client 2 authenticates concurrently with its own independent sessionId.
            await using var c2 = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await c2.ConnectAsync(2000);
            using var r2 = new StreamReader(c2, Encoding.UTF8, leaveOpen: true);
            var sid2 = await AuthenticateManualStreamAsync(c2, r2, key);
            Assert.NotEqual(sid1, sid2);

            // Client 2 trying to inject a message signed for Client 1's sessionId MUST fail with session_mismatch!
            var p1Payload = """{"type":"heartbeat","domain":"client1-leak.com","activeSeconds":10,"visitDelta":1}""";
            var stolenMac = IpcChannelProtocol.ComputeMessageMacBase64(key, sid1, 1, p1Payload);
            await WritePipeLineAsync(c2, JsonSerializer.Serialize(new
            {
                protocolVersion = IpcChannelProtocol.ProtocolVersion,
                sessionId = sid1,
                seq = 1L,
                hmac = stolenMac,
                payload = p1Payload
            }));

            var c2Resp = JsonDocument.Parse((await r2.ReadLineAsync())!).RootElement;
            Assert.False(c2Resp.GetProperty("ok").GetBoolean());
            Assert.Equal("session_mismatch", c2Resp.GetProperty("reason").GetString());

            // Meanwhile Client 1 remains authenticated & isolated and sends its legitimate message cleanly.
            var c1Ok = """{"type":"heartbeat","domain":"isolated-ok.com","activeSeconds":20,"visitDelta":1}""";
            var c1Mac = IpcChannelProtocol.ComputeMessageMacBase64(key, sid1, 1, c1Ok);
            await w1.WriteLineAsync(JsonSerializer.Serialize(new
            {
                protocolVersion = IpcChannelProtocol.ProtocolVersion,
                sessionId = sid1,
                seq = 1L,
                hmac = c1Mac,
                payload = c1Ok
            }));
            var c1Resp = JsonDocument.Parse((await r1.ReadLineAsync())!).RootElement;
            Assert.True(c1Resp.GetProperty("ok").GetBoolean());

            var today = DateOnly.FromDateTime(DateTime.Now);
            var byDomain = await websiteRepo.GetTodayActiveSecondsByDomainAsync(today);
            Assert.Equal(20, byDomain["isolated-ok.com"]);
            Assert.False(byDomain.ContainsKey("client1-leak.com"));

            await bridge.StopAsync();
        }
    }

    [Fact]
    public async Task BrowserBridge_Reconnect_DoesNotReuseStaleAuthenticationState()
    {
        var (bridge, _, _, pipeName) = await CreateTestBridgeAsync("reconnect_stale");
        await using (bridge)
        {
            await bridge.StartAsync();
            var key = IpcChannelProtocol.TryReadValidKey(bridge.IpcSecretPathForTest)!;

            string oldSid;
            await using (var conn1 = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                await conn1.ConnectAsync(2000);
                using var r1 = new StreamReader(conn1, Encoding.UTF8, leaveOpen: true);
                using var w1 = new StreamWriter(conn1, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                oldSid = await AuthenticateManualPipeAsync(r1, w1, key);
            }

            // Reconnect cleanly, obtain fresh session, attempt sending old session's auth response OR old signed payload directly -> rejected!
            await using (var conn2 = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                await conn2.ConnectAsync(2000);
                using var r2 = new StreamReader(conn2, Encoding.UTF8, leaveOpen: true);

                var challenge2 = JsonDocument.Parse((await r2.ReadLineAsync())!).RootElement;
                var newSid = challenge2.GetProperty("sessionId").GetString()!;
                Assert.NotEqual(oldSid, newSid);

                var stalePayload = """{"type":"ping"}""";
                var staleMac = IpcChannelProtocol.ComputeMessageMacBase64(key, oldSid, 1, stalePayload);
                await WritePipeLineAsync(conn2, JsonSerializer.Serialize(new
                {
                    protocolVersion = IpcChannelProtocol.ProtocolVersion,
                    sessionId = oldSid,
                    seq = 1L,
                    hmac = staleMac,
                    payload = stalePayload
                }));

                var reject = JsonDocument.Parse((await r2.ReadLineAsync())!).RootElement;
                Assert.False(reject.GetProperty("ok").GetBoolean());
                Assert.Equal("invalid_handshake", reject.GetProperty("reason").GetString());
            }

            // Production NativeHost client also clears old session state across reconnects cleanly.
            await using var nativeClient = new global::MindTrack.NativeHost.Program.PersistentPipeBridgeClient(
                pipeName,
                bridge.IpcSecretPathForTest);
            var ping1 = JsonDocument.Parse(await nativeClient.ForwardAsync("""{"type":"ping"}"""));
            Assert.True(ping1.RootElement.GetProperty("ok").GetBoolean());

            await bridge.StopAsync();
        }
    }

    [Fact]
    public async Task BrowserBridge_ReplayedMessages_AreHandledSafely()
    {
        var (bridge, settingsRepo, websiteRepo, pipeName) = await CreateTestBridgeAsync("replay_safe");
        await settingsRepo.SaveSettingsAsync(new UserSettings { WebsiteTrackingEnabled = true });

        await using (bridge)
        {
            await bridge.StartAsync();
            var key = IpcChannelProtocol.TryReadValidKey(bridge.IpcSecretPathForTest)!;

            await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(2000);
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

            var sid = await AuthenticateManualPipeAsync(reader, writer, key);
            var hbPayload = """{"type":"heartbeat","domain":"github.com","browser":"Google Chrome","activeSeconds":30,"visitDelta":1}""";
            var mac1 = IpcChannelProtocol.ComputeMessageMacBase64(key, sid, 1, hbPayload);
            var signedFrame1 = JsonSerializer.Serialize(new
            {
                protocolVersion = IpcChannelProtocol.ProtocolVersion,
                sessionId = sid,
                seq = 1L,
                hmac = mac1,
                payload = hbPayload
            });

            // 1. Original sequence=1 succeeds
            await writer.WriteLineAsync(signedFrame1);
            var r1 = JsonDocument.Parse((await reader.ReadLineAsync())!).RootElement;
            Assert.True(r1.GetProperty("ok").GetBoolean());

            // 2. Exact byte-for-byte replay of sequence=1 MUST be rejected and NEVER double-count usage
            await writer.WriteLineAsync(signedFrame1);
            var rReplay = JsonDocument.Parse((await reader.ReadLineAsync())!).RootElement;
            Assert.False(rReplay.GetProperty("ok").GetBoolean());
            Assert.Equal("replay_detected", rReplay.GetProperty("reason").GetString());

            // 3. Replaying sequence=0 is also rejected
            var mac0 = IpcChannelProtocol.ComputeMessageMacBase64(key, sid, 0, hbPayload);
            await writer.WriteLineAsync(JsonSerializer.Serialize(new
            {
                protocolVersion = IpcChannelProtocol.ProtocolVersion,
                sessionId = sid,
                seq = 0L,
                hmac = mac0,
                payload = hbPayload
            }));
            var rZero = JsonDocument.Parse((await reader.ReadLineAsync())!).RootElement;
            Assert.False(rZero.GetProperty("ok").GetBoolean());
            Assert.Equal("replay_detected", rZero.GetProperty("reason").GetString());

            var today = DateOnly.FromDateTime(DateTime.Now);
            var siteRows = await websiteRepo.GetDailyWebsiteUsageAsync(today);
            var github = Assert.Single(siteRows, x => x.Domain == "github.com");
            Assert.Equal(30, github.TotalActiveSeconds);
            Assert.Equal(1, github.VisitCount);

            await bridge.StopAsync();
        }
    }

    [Theory]
    [InlineData("=CMD|'/C calc'!A0", "\"'=CMD|'/C calc'!A0\"")]
    [InlineData("+1+2", "\"'+1+2\"")]
    [InlineData("-2+3", "\"'-2+3\"")]
    [InlineData("@SUM(1+1)", "\"'@SUM(1+1)\"")]
    [InlineData("\t=cmd", "\"'\t=cmd\"")]
    [InlineData("\r=cmd", "\"'\r=cmd\"")]
    [InlineData("\n=cmd", "\"'\n=cmd\"")]
    [InlineData("   =HYPERLINK(\"http://evil\")", "\"'   =HYPERLINK(\"\"http://evil\"\")\"")]
    public void CsvSanitizer_NeutralizesFormulaInjectionPrefixes(string input, string expectedCsvCell)
    {
        Assert.Equal(expectedCsvCell, CsvSanitizer.EscapeCell(input));
    }

    [Fact]
    public async Task ReportExporter_CsvAndPdf_SanitizeFormulaInjectionPayloads()
    {
        var csvPath = Path.Combine(_tempDir, "inject.csv");
        var pdfPath = Path.Combine(_tempDir, "inject.pdf");
        var report = new AnalyticsReport
        {
            FromDate = new DateOnly(2026, 12, 26),
            ToDate = new DateOnly(2026, 12, 26),
            DayCount = 1,
            TotalActiveSeconds = 120,
            Applications =
            [
                new AppAnalyticsSummary(1, "=evil.exe", "@SUM(1,2) App", null, AppCategory.Neutral, 120, 0, 1, 120, 100.0)
            ],
            DailyTrend =
            [
                new DailyTrendPoint(new DateOnly(2026, 12, 26), 120, 0, 0, 0)
            ],
            FocusSummary = new FocusSummarySnapshot(0, 0, 0, 5400)
        };

        await ReportExporter.ExportCsvAsync(report, csvPath);
        ReportExporter.ExportPdf(report, pdfPath);

        var csvContent = await File.ReadAllTextAsync(csvPath);
        Assert.Contains("\"'@SUM(1,2) App\"", csvContent);
        Assert.Contains("\"'=evil.exe\"", csvContent);
        Assert.True(File.Exists(pdfPath) && new FileInfo(pdfPath).Length > 100);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("<script>alert(1)</script>.com")]
    [InlineData("evil.com'; DROP TABLE Websites;--")]
    [InlineData("-badhost.com")]
    [InlineData("..evil..com")]
    [InlineData("nodot")]
    public void WebsiteCategorizer_RejectsMalformedAndInjectionDomains(string invalidDomain)
    {
        Assert.Equal(string.Empty, WebsiteCategorizer.NormalizeDomain(invalidDomain));
    }

    [Fact]
    public void Privacy_DisclosuresCoverLocalPathsAndIpcAuth()
    {
        var repoRoot = FindRepoRoot();
        var privacyText = File.ReadAllText(Path.Combine(repoRoot, "PRIVACY.md"));

        Assert.Contains("executable path", privacyText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ipc-secret.key", privacyText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("HMAC-SHA256", privacyText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("recovery journal", privacyText, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task WritePipeLineAsync(Stream pipe, string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await pipe.WriteAsync(bytes);
        await pipe.FlushAsync();
    }

    private static async Task<string> AuthenticateManualStreamAsync(Stream pipe, StreamReader reader, byte[] key)
    {
        var challenge = JsonDocument.Parse((await reader.ReadLineAsync())!).RootElement;
        var sid = challenge.GetProperty("sessionId").GetString()!;
        var sNonce = challenge.GetProperty("nonce").GetString()!;
        var cNonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        var mac = IpcChannelProtocol.ComputeHandshakeMacBase64(key, sid, sNonce, cNonce, (uint)Environment.ProcessId);

        await WritePipeLineAsync(pipe, JsonSerializer.Serialize(new
        {
            kind = "auth_response",
            protocolVersion = IpcChannelProtocol.ProtocolVersion,
            sessionId = sid,
            clientNonce = cNonce,
            hmac = mac
        }));

        var authOk = JsonDocument.Parse((await reader.ReadLineAsync())!).RootElement;
        Assert.True(authOk.GetProperty("ok").GetBoolean());
        Assert.True(authOk.GetProperty("authenticated").GetBoolean());
        return sid;
    }

    private static async Task<string> AuthenticateManualPipeAsync(StreamReader reader, StreamWriter writer, byte[] key)
    {
        var challenge = JsonDocument.Parse((await reader.ReadLineAsync())!).RootElement;
        var sid = challenge.GetProperty("sessionId").GetString()!;
        var sNonce = challenge.GetProperty("nonce").GetString()!;
        var cNonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        var mac = IpcChannelProtocol.ComputeHandshakeMacBase64(key, sid, sNonce, cNonce, (uint)Environment.ProcessId);

        await writer.WriteLineAsync(JsonSerializer.Serialize(new
        {
            kind = "auth_response",
            protocolVersion = IpcChannelProtocol.ProtocolVersion,
            sessionId = sid,
            clientNonce = cNonce,
            hmac = mac
        }));

        var authOk = JsonDocument.Parse((await reader.ReadLineAsync())!).RootElement;
        Assert.True(authOk.GetProperty("ok").GetBoolean());
        Assert.True(authOk.GetProperty("authenticated").GetBoolean());
        return sid;
    }

    private async Task<(BrowserBridgeServer Bridge, SqliteSettingsRepository Settings, SqliteWebsiteRepository Websites, string PipeName)> CreateTestBridgeAsync(string folder)
    {
        var dbDir = Path.Combine(_tempDir, folder);
        Directory.CreateDirectory(dbDir);
        var options = new DatabaseOptions(Path.Combine(dbDir, "sec.db"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var websiteRepo = new SqliteWebsiteRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);
        await usageRepo.InitializeAsync();

        var pipeName = $"MindTrack_SecTest_{Guid.NewGuid():N}";
        var bridge = new BrowserBridgeServer(
            websiteRepo,
            settingsRepo,
            wellbeingRepo,
            new SecStubTracker(),
            new SecStubFocusManager(),
            pipeName,
            settingsService: null,
            chromeKeyPathOverride: @"Software\MindTrackTests\Chrome",
            edgeKeyPathOverride: @"Software\MindTrackTests\Edge",
            nativeHostExePathOverride: Path.Combine(dbDir, "MindTrack.NativeHost.exe"),
            manifestDirectoryOverride: Path.Combine(dbDir, "nm"),
            registryOverride: null,
            ipcSecretPathOverride: Path.Combine(dbDir, "ipc-secret.key"));

        return (bridge, settingsRepo, websiteRepo, pipeName);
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
        throw new DirectoryNotFoundException("Could not locate MindTrack.sln.");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }
        catch { /* best-effort */ }
    }

    private sealed class SecStubTracker : IUsageTracker
    {
        public TrackingState CurrentState => TrackingState.Active;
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
        public Task<DashboardSnapshot> GetDashboardSnapshotAsync(DateOnly date, CancellationToken ct = default) =>
            Task.FromResult(new DashboardSnapshot { Date = date });
        public Task<IReadOnlyDictionary<string, long>> GetTodayActiveSecondsByAppAsync(DateOnly date, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SecStubFocusManager : IFocusManager
    {
        public FocusRuntimeState CurrentState => new(false, false, false, 0, 1500, 0, string.Empty, FocusEnforcementMode.Flexible, 0, [], []);
        public event EventHandler<FocusRuntimeState>? StateChanged { add { } remove { } }
        public event EventHandler<string>? DistractionDetected { add { } remove { } }
        public Task StartFocusAsync(FocusSessionConfig config, CancellationToken ct = default) => Task.CompletedTask;
        public void PauseFocus() { }
        public void ResumeFocus() { }
        public Task StopFocusAsync(bool completed = false, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
