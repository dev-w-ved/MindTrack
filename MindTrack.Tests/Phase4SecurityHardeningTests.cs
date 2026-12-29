using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;
using MindTrack.Data.Database;
using MindTrack.Data.Repositories;
using MindTrack.Tracking.WindowsIntegration;
using Xunit;

namespace MindTrack.Tests;

public sealed class Phase4SecurityHardeningTests : IDisposable
{
    private readonly string _tempDir;

    public Phase4SecurityHardeningTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"MindTrackPhase4_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Theory]
    [InlineData("""{"type":"exec_shell"}""", "unsupported_type")]
    [InlineData("""{"type":"ping","extraMaliciousField":123}""", "unexpected_property")]
    [InlineData("""{"type":"set_enabled"}""", "missing_enabled")]
    [InlineData("""{"type":"heartbeat","domain":"not a valid domain!!","activeSeconds":10}""", "invalid_domain")]
    [InlineData("""{"type":"heartbeat","domain":"github.com","activeSeconds":-5}""", "invalid_active_seconds")]
    [InlineData("""{"type":"heartbeat","domain":"github.com","activeSeconds":999999}""", "invalid_active_seconds")]
    [InlineData("""{"type":"heartbeat","domain":"github.com","activeSeconds":10,"visitDelta":-1}""", "invalid_visit_delta")]
    [InlineData("""{"type":"heartbeat","domain":"github.com","activeSeconds":10,"historyGeneration":-2}""", "invalid_history_generation")]
    public async Task F06_StrictSchemaValidation_RejectsMaliciousOrMalformedMessages(string payload, string expectedReason)
    {
        var (bridge, _) = await CreateBridgeAsync("schema", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1));
        await using (bridge)
        {
            var respJson = await bridge.ProcessIncomingMessageJsonAsync(payload);
            using var doc = JsonDocument.Parse(respJson);
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(expectedReason, doc.RootElement.GetProperty("reason").GetString());
        }
    }

    [Fact]
    public async Task F06_StalledIncompleteClient_TimesOutAndReleasesSlotForHealthyClients()
    {
        var pipeName = $"MindTrack_TestPipe_{Guid.NewGuid():N}";
        var (bridge, _) = await CreateBridgeAsync(
            pipeName,
            idleTimeout: TimeSpan.FromMilliseconds(250),
            lineTimeout: TimeSpan.FromMilliseconds(150),
            pipeNameOverride: pipeName);

        await using (bridge)
        {
            await bridge.StartAsync();

            // Open 16 stalled incomplete-JSON clients (filling MaxConcurrentClients = 16)
            var stalledClients = new List<NamedPipeClientStream>();
            for (var i = 0; i < 16; i++)
            {
                var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await client.ConnectAsync(2000);
                var partialBytes = Encoding.UTF8.GetBytes("{\"type\":\"heartbeat\",\"domain\":");
                await client.WriteAsync(partialBytes);
                await client.FlushAsync();
                stalledClients.Add(client);
            }

            // Wait past lineTimeout (150ms) so stalled clients are forcefully disconnected and slots freed
            await Task.Delay(450);

            // A healthy authenticated client must now connect cleanly and receive a valid response without slot starvation
            await using var healthyClient = new global::MindTrack.NativeHost.Program.PersistentPipeBridgeClient(
                pipeName,
                bridge.IpcSecretPathForTest);

            var response = await healthyClient.ForwardAsync("""{"type":"ping"}""");
            Assert.NotNull(response);
            using var doc = JsonDocument.Parse(response);
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());

            foreach (var c in stalledClients)
            {
                await c.DisposeAsync();
            }

            await bridge.StopAsync();
        }
    }

    [Fact]
    public void Security_LoggerSanitizer_RedactsUrlsFilesUsersUncSecretsAndBearer()
    {
        var raw = "Failed opening https://private.example.com/secret?token=abc file://C:/docs/a.txt " +
                  @"C:\Users\alice\Documents\secret.txt \\fileserver\share\private " +
                  "password=hunter2 objective=ConfidentialProject Bearer eyJhbGciOiJIUzI1NiJ9.payload";

        var sanitized = MindTrackLogger.SanitizeMessage(raw);

        Assert.DoesNotContain("private.example.com", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("alice", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fileserver", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hunter2", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ConfidentialProject", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("eyJhbGci", sanitized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task NativeHost_WriteNativeMessageAsync_BoundsOversizedOutboundFrame()
    {
        var oversizedJson = "{\"data\":\"" + new string('x', global::MindTrack.NativeHost.Program.MaxMessageBytes + 1024) + "\"}";
        using var stdout = new MemoryStream();

        await global::MindTrack.NativeHost.Program.WriteNativeMessageAsync(stdout, oversizedJson);

        var bytes = stdout.ToArray();
        Assert.True(bytes.Length > 4);
        var frameLen = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(0, 4));
        Assert.InRange(frameLen, 1, global::MindTrack.NativeHost.Program.MaxMessageBytes);

        var frameJson = Encoding.UTF8.GetString(bytes, 4, frameLen);
        using var doc = JsonDocument.Parse(frameJson);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("response_too_large", doc.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task BrowserBridgeServer_UnregisterNativeMessaging_RemovesManifestAndKeysWhilePreservingDb()
    {
        var dbDir = Path.Combine(_tempDir, "unregister_nm");
        var options = new DatabaseOptions(Path.Combine(dbDir, "bridge_keep.db"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var websiteRepo = new SqliteWebsiteRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);
        await usageRepo.InitializeAsync();

        var fakeRegistry = new TestRegistryStore();
        var hostExe = Path.Combine(dbDir, "MindTrack.NativeHost.exe");
        var nmDir = Path.Combine(dbDir, "nm");
        await File.WriteAllBytesAsync(hostExe, [0x4D, 0x5A]);

        await using var bridge = new BrowserBridgeServer(
            websiteRepo,
            settingsRepo,
            wellbeingRepo,
            new StubTracker(),
            new StubFocusManager(),
            pipeNameOverride: null,
            settingsService: null,
            chromeKeyPathOverride: @"Software\MindTrackTests\Chrome",
            edgeKeyPathOverride: @"Software\MindTrackTests\Edge",
            nativeHostExePathOverride: hostExe,
            manifestDirectoryOverride: nmDir,
            registryOverride: fakeRegistry);

        Assert.True(bridge.RegisterNativeMessagingHosts());
        var manifestFile = Path.Combine(nmDir, $"{BrowserBridgeServer.NativeHostName}.json");
        Assert.True(File.Exists(manifestFile));
        Assert.Equal(manifestFile, fakeRegistry.GetStringValue(@"Software\MindTrackTests\Chrome"));

        Assert.True(bridge.UnregisterNativeMessaging());
        Assert.False(File.Exists(manifestFile));
        Assert.Null(fakeRegistry.GetStringValue(@"Software\MindTrackTests\Chrome"));
        Assert.Null(fakeRegistry.GetStringValue(@"Software\MindTrackTests\Edge"));
        Assert.True(File.Exists(options.DatabasePath));
    }

    private async Task<(BrowserBridgeServer Bridge, IWebsiteRepository WebsiteRepo)> CreateBridgeAsync(
        string folder,
        TimeSpan idleTimeout,
        TimeSpan lineTimeout,
        string? pipeNameOverride = null)
    {
        var dbDir = Path.Combine(_tempDir, folder);
        var options = new DatabaseOptions(Path.Combine(dbDir, "bridge.db"), Path.Combine(dbDir, "bak"));
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);
        var websiteRepo = new SqliteWebsiteRepository(factory);
        var wellbeingRepo = new SqliteWellbeingRepository(factory);
        await usageRepo.InitializeAsync();

        var bridge = new BrowserBridgeServer(
            websiteRepo,
            settingsRepo,
            wellbeingRepo,
            new StubTracker(),
            new StubFocusManager(),
            pipeNameOverride,
            settingsService: null,
            chromeKeyPathOverride: @"Software\MindTrackTests\Chrome",
            edgeKeyPathOverride: @"Software\MindTrackTests\Edge",
            nativeHostExePathOverride: Path.Combine(dbDir, "MindTrack.NativeHost.exe"),
            manifestDirectoryOverride: Path.Combine(dbDir, "nm"),
            registryOverride: null,
            idleClientTimeoutOverride: idleTimeout,
            lineReadTimeoutOverride: lineTimeout,
            ipcSecretPathOverride: Path.Combine(dbDir, "ipc-secret.key"));

        return (bridge, websiteRepo);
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

    private sealed class StubTracker : IUsageTracker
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

    private sealed class StubFocusManager : IFocusManager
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

    private sealed class TestRegistryStore : IRegistryValueStore
    {
        private readonly Dictionary<string, Dictionary<string, string>> _store = new(StringComparer.OrdinalIgnoreCase);

        public string? GetStringValue(string subKeyPath, string? valueName = null)
        {
            if (_store.TryGetValue(subKeyPath, out var map) && map.TryGetValue(valueName ?? string.Empty, out var val))
                return val;
            return null;
        }

        public void SetStringValue(string subKeyPath, string? valueName, string value)
        {
            if (!_store.TryGetValue(subKeyPath, out var map))
            {
                map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                _store[subKeyPath] = map;
            }
            map[valueName ?? string.Empty] = value;
        }

        public void DeleteValue(string subKeyPath, string valueName)
        {
            if (_store.TryGetValue(subKeyPath, out var map))
                map.Remove(valueName ?? string.Empty);
        }

        public void DeleteSubKeyTree(string subKeyPath)
        {
            _store.Remove(subKeyPath);
        }
    }
}
