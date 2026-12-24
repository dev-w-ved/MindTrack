using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;

namespace MindTrack.Tracking.WindowsIntegration;

public sealed class BrowserBridgeServer : IBrowserBridgeService
{
    public const string NativeHostName = "com.mindtrack.bridge";
    public const string DefaultPinnedExtensionId = "lhhbeldiebmhccdjinllhfbbdeehoche";
    public const int MaxMessageBytes = 64 * 1024;
    private const int MaxConcurrentClients = 16;

    private const string DefaultChromeNativeHostsKey = @"Software\Google\Chrome\NativeMessagingHosts\" + NativeHostName;
    private const string DefaultEdgeNativeHostsKey = @"Software\Microsoft\Edge\NativeMessagingHosts\" + NativeHostName;

    private readonly IWebsiteRepository _websiteRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly ISettingsService _settingsService;
    private readonly bool _ownsSettingsService;
    private readonly ILimitsRepository _limitsRepository;
    private readonly IUsageTracker _usageTracker;
    private readonly IFocusManager _focusManager;

    private readonly string _pipeName;
    private readonly string _extensionDirectory;
    private readonly string _chromeKeyPath;
    private readonly string _edgeKeyPath;
    private readonly string _nativeHostExePath;
    private readonly string _manifestDirectory;
    private readonly IRegistryValueStore _registry;
    private readonly object _statusSync = new();
    private readonly SemaphoreSlim _clientGate = new(MaxConcurrentClients, MaxConcurrentClients);
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly ConcurrentDictionary<long, (NamedPipeServerStream Pipe, Task Completion)> _activeClients = new();
    private long _nextClientId;

    private BrowserBridgeStatus _status;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;
    private bool _started;
    private volatile bool _disposed;

    public BrowserBridgeServer(
        IWebsiteRepository websiteRepository,
        ISettingsRepository settingsRepository,
        ILimitsRepository limitsRepository,
        IUsageTracker usageTracker,
        IFocusManager focusManager,
        string? pipeNameOverride = null,
        ISettingsService? settingsService = null)
        : this(
            websiteRepository,
            settingsRepository,
            limitsRepository,
            usageTracker,
            focusManager,
            pipeNameOverride,
            settingsService,
            chromeKeyPathOverride: null,
            edgeKeyPathOverride: null,
            nativeHostExePathOverride: null,
            manifestDirectoryOverride: null)
    {
    }

    internal BrowserBridgeServer(
        IWebsiteRepository websiteRepository,
        ISettingsRepository settingsRepository,
        ILimitsRepository limitsRepository,
        IUsageTracker usageTracker,
        IFocusManager focusManager,
        string? pipeNameOverride,
        ISettingsService? settingsService,
        string? chromeKeyPathOverride,
        string? edgeKeyPathOverride,
        string? nativeHostExePathOverride,
        string? manifestDirectoryOverride,
        IRegistryValueStore? registryOverride = null)
    {
        _websiteRepository = websiteRepository;
        _settingsRepository = settingsRepository;
        _limitsRepository = limitsRepository;
        _usageTracker = usageTracker;
        _focusManager = focusManager;
        if (settingsService is not null)
        {
            _settingsService = settingsService;
        }
        else
        {
            _settingsService = new SettingsService(settingsRepository);
            _ownsSettingsService = true;
        }

        var sanitizedUser = new string(Environment.UserName.Where(char.IsLetterOrDigit).ToArray());
        _pipeName = string.IsNullOrWhiteSpace(pipeNameOverride)
            ? $"MindTrack_BrowserBridge_{sanitizedUser}"
            : pipeNameOverride;
        _extensionDirectory = ResolveExtensionDirectory();
        _chromeKeyPath = string.IsNullOrWhiteSpace(chromeKeyPathOverride) ? DefaultChromeNativeHostsKey : chromeKeyPathOverride;
        _edgeKeyPath = string.IsNullOrWhiteSpace(edgeKeyPathOverride) ? DefaultEdgeNativeHostsKey : edgeKeyPathOverride;
        _nativeHostExePath = string.IsNullOrWhiteSpace(nativeHostExePathOverride)
            ? Path.Combine(AppContext.BaseDirectory, "MindTrack.NativeHost.exe")
            : nativeHostExePathOverride;
        _manifestDirectory = string.IsNullOrWhiteSpace(manifestDirectoryOverride)
            ? ResolveDefaultManifestDirectory()
            : manifestDirectoryOverride;
        _registry = registryOverride ?? CurrentUserRegistryStore.Instance;

        _status = new BrowserBridgeStatus(
            IsConnected: false,
            IsWebsiteTrackingEnabled: false,
            LastBrowserName: null,
            LastDomain: null,
            LastHeartbeatUtc: null,
            IsNativeHostRegistered: CheckNativeHostRegistered(),
            ExtensionDirectory: _extensionDirectory);
    }

    public BrowserBridgeStatus CurrentStatus
    {
        get { lock (_statusSync) return _status; }
    }

    public event EventHandler<BrowserBridgeStatus>? StatusChanged;

    public async Task StartAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_started || _disposed)
                return;

            RepairNativeMessagingIfRegistered();
            var settings = await _settingsService.GetCurrentAsync(ct).ConfigureAwait(false);
            lock (_statusSync)
            {
                _status = _status with
                {
                    IsWebsiteTrackingEnabled = settings.WebsiteTrackingEnabled,
                    IsNativeHostRegistered = CheckNativeHostRegistered()
                };
            }

            _cts = new CancellationTokenSource();
            _listenTask = Task.Run(() => RunPipeListenerAsync(_cts.Token));
            _started = true;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_started)
                return;

            _started = false;
            if (_cts is not null)
            {
                await _cts.CancelAsync().ConfigureAwait(false);
                if (_listenTask is not null)
                {
                    try { await _listenTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
                    _listenTask = null;
                }

                var active = _activeClients.Values.ToArray();
                if (active.Length > 0)
                {
                    try
                    {
                        await Task.WhenAll(active.Select(x => x.Completion)).WaitAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Force-close lingering pipes so client reads exit promptly before semaphore disposal.
                        foreach (var entry in _activeClients.Values.ToArray())
                        {
                            try { entry.Pipe.Dispose(); } catch { /* ignore closing disposed pipe */ }
                        }

                        var remaining = _activeClients.Values.Select(x => x.Completion).ToArray();
                        if (remaining.Length > 0)
                        {
                            try
                            {
                                await Task.WhenAll(remaining).WaitAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                            }
                            catch
                            {
                                // Bounded shutdown timeout elapsed.
                            }
                        }
                    }
                }

                _cts.Dispose();
                _cts = null;
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public bool RegisterNativeMessagingHosts(string? extensionId = null)
    {
        try
        {
            var manifestPath = WriteNativeMessagingManifest(extensionId);
            if (string.IsNullOrWhiteSpace(manifestPath))
                return false;

            _registry.SetStringValue(_chromeKeyPath, null, manifestPath);
            _registry.SetStringValue(_edgeKeyPath, null, manifestPath);

            lock (_statusSync)
            {
                _status = _status with { IsNativeHostRegistered = true };
            }
            if (!_disposed)
        {
            StatusChanged?.Invoke(this, CurrentStatus);
        }
            return true;
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("BrowserBridge", "Registration", "Failed to register Native Messaging hosts in registry.", ex);
            return false;
        }
    }

    public async Task<string> ProcessIncomingMessageJsonAsync(string json, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(json) || Encoding.UTF8.GetByteCount(json) > MaxMessageBytes)
        {
            return JsonSerializer.Serialize(new { ok = false, reason = "message_too_large_or_empty" });
        }

        string? type = null;
        string? rawDomain = null;
        string? browserName = null;
        string? observedAtUtcRaw = null;
        int activeSeconds = 0;
        int visitDelta = 0;
        bool? setEnabledValue = null;
        long? clientHistoryGeneration = null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return JsonSerializer.Serialize(new { ok = false, reason = "invalid_payload_type" });

            var root = doc.RootElement;
            if (root.TryGetProperty("type", out var tProp) && tProp.ValueKind == JsonValueKind.String)
                type = tProp.GetString();
            if (root.TryGetProperty("domain", out var dProp) && dProp.ValueKind == JsonValueKind.String)
                rawDomain = dProp.GetString();
            if (root.TryGetProperty("browser", out var bProp) && bProp.ValueKind == JsonValueKind.String)
                browserName = bProp.GetString();
            if (root.TryGetProperty("observedAtUtc", out var obsProp) && obsProp.ValueKind == JsonValueKind.String)
                observedAtUtcRaw = obsProp.GetString();
            if (root.TryGetProperty("activeSeconds", out var sProp) && sProp.TryGetInt32(out var sVal))
                activeSeconds = sVal;
            if (root.TryGetProperty("visitDelta", out var vProp) && vProp.TryGetInt32(out var vVal))
                visitDelta = vVal;
            if (root.TryGetProperty("enabled", out var enProp) && enProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                setEnabledValue = enProp.GetBoolean();
            if (root.TryGetProperty("historyGeneration", out var hgProp) && hgProp.TryGetInt64(out var hgVal))
                clientHistoryGeneration = hgVal;
        }
        catch (JsonException ex)
        {
            MindTrackLogger.Warning("BrowserBridge", "JsonParse", "Rejected malformed browser bridge message.", ex);
            return JsonSerializer.Serialize(new { ok = false, reason = "invalid_json" });
        }

        if (string.IsNullOrWhiteSpace(type))
            return JsonSerializer.Serialize(new { ok = false, reason = "missing_type" });

        var nowUtc = DateTimeOffset.UtcNow;
        var attributedUtc = nowUtc;
        if (!string.IsNullOrWhiteSpace(observedAtUtcRaw) &&
            DateTimeOffset.TryParse(observedAtUtcRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedObs) &&
            parsedObs <= nowUtc.AddMinutes(1) &&
            parsedObs >= nowUtc.AddDays(-14))
        {
            attributedUtc = parsedObs <= nowUtc ? parsedObs : nowUtc;
        }

        UserSettings settings;
        if (string.Equals(type, "set_enabled", StringComparison.OrdinalIgnoreCase) && setEnabledValue.HasValue)
        {
            settings = await _settingsService.UpdateAsync(s => s.WebsiteTrackingEnabled = setEnabledValue.Value, ct).ConfigureAwait(false);
        }
        else if (_ownsSettingsService)
        {
            settings = await _settingsService.ReloadAsync(ct).ConfigureAwait(false);
        }
        else
        {
            settings = await _settingsService.GetCurrentAsync(ct).ConfigureAwait(false);
        }

        var normalizedDomain = WebsiteCategorizer.NormalizeDomain(rawDomain ?? string.Empty);
        var trackingAllowed = settings.WebsiteTrackingEnabled && !_usageTracker.IsPaused && !_usageTracker.IsOnBreak;
        var staleHistoryGeneration = clientHistoryGeneration.HasValue && clientHistoryGeneration.Value < settings.WebsiteHistoryGeneration;
        var isHeartbeat = string.Equals(type, "heartbeat", StringComparison.OrdinalIgnoreCase);

        if (isHeartbeat &&
            trackingAllowed &&
            !staleHistoryGeneration &&
            !string.IsNullOrWhiteSpace(normalizedDomain))
        {
            var clampedSec = Math.Clamp(activeSeconds, 0, 120);
            var clampedVisits = Math.Clamp(visitDelta, 0, 10);

            var defaultCat = WebsiteCategorizer.GetDefaultCategory(normalizedDomain);
            var site = await _websiteRepository.UpsertWebsiteAsync(normalizedDomain, defaultCat, attributedUtc, ct).ConfigureAwait(false);
            if (!site.IsExcluded && (clampedSec > 0 || clampedVisits > 0))
            {
                var localAttributed = attributedUtc.ToLocalTime();
                await _websiteRepository.RecordWebsiteActivityAsync(
                    site.Id,
                    localAttributed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    localAttributed.Hour,
                    clampedSec,
                    clampedVisits,
                    attributedUtc,
                    ct).ConfigureAwait(false);
            }
        }

        var safeBrowser = string.IsNullOrWhiteSpace(browserName)
            ? null
            : (browserName.Length > 40 ? browserName[..40] : browserName.Trim());

        lock (_statusSync)
        {
            var nextLastDomain = !settings.WebsiteTrackingEnabled || staleHistoryGeneration
                ? null
                : (isHeartbeat && trackingAllowed && !string.IsNullOrWhiteSpace(normalizedDomain)
                    ? normalizedDomain
                    : _status.LastDomain);

            _status = _status with
            {
                IsConnected = true,
                IsWebsiteTrackingEnabled = settings.WebsiteTrackingEnabled,
                LastBrowserName = safeBrowser ?? _status.LastBrowserName,
                LastDomain = nextLastDomain,
                LastHeartbeatUtc = nowUtc
            };
        }
        if (!_disposed)
        {
            StatusChanged?.Invoke(this, CurrentStatus);
        }

        var focusState = _focusManager.CurrentState;
        var blockedDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (focusState.IsRunning &&
            !focusState.IsPaused &&
            !focusState.IsInPostFocusBreak &&
            focusState.EnforcementMode == FocusEnforcementMode.Strict &&
            focusState.BlockedWebsites is not null)
        {
            foreach (var d in focusState.BlockedWebsites)
            {
                var norm = WebsiteCategorizer.NormalizeDomain(d);
                if (!string.IsNullOrEmpty(norm))
                    blockedDomains.Add(norm);
            }
        }

        var today = DateOnly.FromDateTime(DateTime.Now);
        var todayByDomain = await _websiteRepository.GetTodayActiveSecondsByDomainAsync(today, ct).ConfigureAwait(false);
        var limits = await _limitsRepository.GetAllLimitsAsync(ct).ConfigureAwait(false);
        var limitReached = new List<string>();
        foreach (var limit in limits)
        {
            if (!limit.IsEnabled || limit.TargetType != LimitTargetType.Website)
                continue;

            var normalizedKey = WebsiteCategorizer.NormalizeDomain(limit.TargetKey);
            var lookupKey = string.IsNullOrEmpty(normalizedKey) ? limit.TargetKey : normalizedKey;
            var used = todayByDomain.GetValueOrDefault(lookupKey, 0);
            if (used >= limit.EffectiveLimitMinutes * 60L)
                limitReached.Add(lookupKey);
        }

        var response = new
        {
            ok = true,
            websiteTrackingEnabled = settings.WebsiteTrackingEnabled,
            isPaused = _usageTracker.IsPaused,
            idleThresholdSeconds = Math.Max(15, settings.IdleThresholdSeconds),
            keepActiveDuringMedia = settings.KeepActiveDuringMedia,
            websiteHistoryGeneration = settings.WebsiteHistoryGeneration,
            blockedDomains = blockedDomains.ToArray(),
            limitReachedDomains = limitReached.ToArray()
        };

        return JsonSerializer.Serialize(response);
    }

    private async Task RunPipeListenerAsync(CancellationToken ct)
    {
        PipeSecurity pipeSecurity;
        try
        {
            pipeSecurity = CreateCurrentUserPipeSecurity();
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("BrowserBridge", "PipeSecurity", "Failed creating current-user pipe security descriptor.", ex);
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            var gateAcquired = false;
            try
            {
                await _clientGate.WaitAsync(ct).ConfigureAwait(false);
                gateAcquired = true;

                server = NamedPipeServerStreamAcl.Create(
                    _pipeName,
                    PipeDirection.InOut,
                    MaxConcurrentClients,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 4096,
                    outBufferSize: 4096,
                    pipeSecurity);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                var capturedServer = server;
                server = null; // Ownership transferred to client task.

                var clientId = Interlocked.Increment(ref _nextClientId);
                var doneTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _activeClients[clientId] = (capturedServer, doneTcs.Task);
                gateAcquired = false;

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await HandleClientConnectionAsync(capturedServer, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        _activeClients.TryRemove(clientId, out _);
                        if (!_disposed)
                        {
                            try { _clientGate.Release(); } catch (ObjectDisposedException) { }
                        }
                        doneTcs.TrySetResult();
                    }
                }, CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                if (gateAcquired) _clientGate.Release();
                break;
            }
            catch (Exception ex)
            {
                server?.Dispose();
                if (gateAcquired) _clientGate.Release();
                MindTrackLogger.Warning("BrowserBridge", "PipeListener", "Named pipe listener error; backing off.", ex);
                try { await Task.Delay(500, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task HandleClientConnectionAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await using (pipe)
        {
            try
            {
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                while (!ct.IsCancellationRequested && pipe.IsConnected)
                {
                    var line = await ReadBoundedLineAsync(pipe, MaxMessageBytes, ct).ConfigureAwait(false);
                    if (line is null)
                        break;

                    var response = await ProcessIncomingMessageJsonAsync(line, ct).ConfigureAwait(false);
                    await writer.WriteLineAsync(response).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown.
            }
            catch (IOException)
            {
                // Expected when client closes pipe normally.
            }
            catch (Exception ex)
            {
                MindTrackLogger.Warning("BrowserBridge", "PipeClient", "Error handling browser pipe client.", ex);
            }
        }
    }

    private static async Task<string?> ReadBoundedLineAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var single = new byte[1];
        while (true)
        {
            var read = await stream.ReadAsync(single.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (read == 0)
                return ms.Length == 0 ? null : Encoding.UTF8.GetString(ms.ToArray());

            var b = single[0];
            if (b == '\n')
                break;
            if (b == '\r')
                continue;

            if (ms.Length >= maxBytes)
            {
                MindTrackLogger.Warning("BrowserBridge", "PipeRead", $"Rejected oversized pipe message exceeding {maxBytes} bytes.");
                return null;
            }

            ms.WriteByte(b);
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static PipeSecurity CreateCurrentUserPipeSecurity()
    {
        var ps = new PipeSecurity();
        var userSid = WindowsIdentity.GetCurrent().User;
        if (userSid is not null)
        {
            ps.AddAccessRule(new PipeAccessRule(userSid, PipeAccessRights.FullControl, AccessControlType.Allow));
        }

        // If running inside a Windows AppContainer, the token also requires its own AppContainer SID in the DACL.
        var appContainerSid = TryGetCurrentAppContainerSid();
        if (appContainerSid is not null)
        {
            ps.AddAccessRule(new PipeAccessRule(appContainerSid, PipeAccessRights.FullControl, AccessControlType.Allow));
        }

        return ps;
    }

    private static SecurityIdentifier? TryGetCurrentAppContainerSid()
    {
        const uint tokenQuery = 0x0008;
        const int tokenIsAppContainer = 29;
        const int tokenAppContainerSid = 31;

        if (!NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(), tokenQuery, out var hToken))
            return null;

        try
        {
            var flagPtr = Marshal.AllocHGlobal(sizeof(int));
            try
            {
                if (!NativeMethods.GetTokenInformation(hToken, tokenIsAppContainer, flagPtr, sizeof(int), out _) ||
                    Marshal.ReadInt32(flagPtr) == 0)
                {
                    return null;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(flagPtr);
            }

            NativeMethods.GetTokenInformation(hToken, tokenAppContainerSid, IntPtr.Zero, 0, out var len);
            if (len <= 0)
                return null;

            var sidBuffer = Marshal.AllocHGlobal(len);
            try
            {
                if (!NativeMethods.GetTokenInformation(hToken, tokenAppContainerSid, sidBuffer, len, out _))
                    return null;

                var pSid = Marshal.ReadIntPtr(sidBuffer);
                return pSid == IntPtr.Zero ? null : new SecurityIdentifier(pSid);
            }
            finally
            {
                Marshal.FreeHGlobal(sidBuffer);
            }
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("BrowserBridge", "AppContainerCheck", "Unable to inspect process AppContainer SID.", ex);
            return null;
        }
        finally
        {
            NativeMethods.CloseHandle(hToken);
        }
    }

    private static string ResolveDefaultManifestDirectory()
    {
        var envDataDir = Environment.GetEnvironmentVariable("MINDTRACK_DATA_DIR");
        var baseDir = !string.IsNullOrWhiteSpace(envDataDir)
            ? envDataDir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MindTrack");
        return Path.Combine(baseDir, "native_messaging");
    }

    private string WriteNativeMessagingManifest(string? customExtensionId, IEnumerable<string>? preserveOrigins = null)
    {
        Directory.CreateDirectory(_manifestDirectory);

        var origins = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            $"chrome-extension://{DefaultPinnedExtensionId}/"
        };

        var manifestPath = Path.Combine(_manifestDirectory, $"{NativeHostName}.json");
        if (preserveOrigins is not null)
        {
            foreach (var origin in preserveOrigins)
            {
                if (!string.IsNullOrWhiteSpace(origin))
                    origins.Add(origin);
            }
        }

        if (!string.IsNullOrWhiteSpace(customExtensionId))
        {
            var cleanedId = customExtensionId.Trim()
                .Replace("chrome-extension://", string.Empty, StringComparison.OrdinalIgnoreCase)
                .Trim('/')
                .ToLowerInvariant();

            if (!IsValidChromiumExtensionId(cleanedId))
            {
                MindTrackLogger.Warning("BrowserBridge", "Registration", "Rejected invalid Chromium extension ID format.");
                return string.Empty;
            }

            origins.Add($"chrome-extension://{cleanedId}/");
        }

        var manifest = new
        {
            name = NativeHostName,
            description = "MindTrack Local Privacy-First Browser Bridge",
            path = _nativeHostExePath,
            type = "stdio",
            allowed_origins = origins.ToArray()
        };

        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        return manifestPath;
    }

    internal bool RepairNativeMessagingIfRegistered()
    {
        try
        {
            var chromeVal = _registry.GetStringValue(_chromeKeyPath);
            var edgeVal = _registry.GetStringValue(_edgeKeyPath);

            var hasChrome = !string.IsNullOrWhiteSpace(chromeVal);
            var hasEdge = !string.IsNullOrWhiteSpace(edgeVal);
            if (!hasChrome && !hasEdge)
                return false;

            if (!File.Exists(_nativeHostExePath))
            {
                MindTrackLogger.Warning("BrowserBridge", "ManifestRepair", $"Cannot repair Native Messaging manifest because host binary was not found at '{_nativeHostExePath}'.");
                return false;
            }

            var expectedManifestPath = Path.Combine(_manifestDirectory, $"{NativeHostName}.json");
            var existingInfo = ReadManifestInfo(expectedManifestPath)
                ?? ReadManifestInfo(chromeVal)
                ?? ReadManifestInfo(edgeVal);

            var needsManifestRewrite = existingInfo is null ||
                !File.Exists(expectedManifestPath) ||
                !string.Equals(existingInfo.Value.HostPath, _nativeHostExePath, StringComparison.OrdinalIgnoreCase);

            var needsRegistryUpdate =
                (hasChrome && !string.Equals(chromeVal, expectedManifestPath, StringComparison.OrdinalIgnoreCase)) ||
                (hasEdge && !string.Equals(edgeVal, expectedManifestPath, StringComparison.OrdinalIgnoreCase));

            if (!needsManifestRewrite && !needsRegistryUpdate)
                return false;

            var writtenPath = WriteNativeMessagingManifest(customExtensionId: null, preserveOrigins: existingInfo?.AllowedOrigins);
            if (string.IsNullOrWhiteSpace(writtenPath))
                return false;

            if (hasChrome)
                _registry.SetStringValue(_chromeKeyPath, null, writtenPath);

            if (hasEdge)
                _registry.SetStringValue(_edgeKeyPath, null, writtenPath);

            MindTrackLogger.Info("BrowserBridge", "ManifestRepair", "Repaired stale Native Messaging manifest or registry path to match current installation.");
            return true;
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("BrowserBridge", "ManifestRepair", "Failed repairing Native Messaging registration.", ex);
            return false;
        }
    }

    private bool CheckNativeHostRegistered()
    {
        try
        {
            var chromeVal = _registry.GetStringValue(_chromeKeyPath);
            var edgeVal = _registry.GetStringValue(_edgeKeyPath);
            return IsManifestPointingToCurrentHost(chromeVal) ||
                   IsManifestPointingToCurrentHost(edgeVal);
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("BrowserBridge", "RegistryCheck", "Failed checking Native Messaging registry keys.", ex);
            return false;
        }
    }

    private bool IsManifestPointingToCurrentHost(string? manifestPath)
    {
        if (string.IsNullOrWhiteSpace(manifestPath) || !File.Exists(manifestPath))
            return false;

        var info = ReadManifestInfo(manifestPath);
        if (info is null || !string.Equals(info.Value.HostPath, _nativeHostExePath, StringComparison.OrdinalIgnoreCase))
            return false;

        return File.Exists(_nativeHostExePath);
    }

    private static (string? HostPath, IReadOnlyList<string> AllowedOrigins)? ReadManifestInfo(string? manifestPath)
    {
        if (string.IsNullOrWhiteSpace(manifestPath) || !File.Exists(manifestPath))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            string? hostPath = doc.RootElement.TryGetProperty("path", out var pEl) && pEl.ValueKind == JsonValueKind.String
                ? pEl.GetString()
                : null;

            var origins = new List<string>();
            if (doc.RootElement.TryGetProperty("allowed_origins", out var oEl) && oEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in oEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                        origins.Add(item.GetString()!);
                }
            }

            return (hostPath, origins);
        }
        catch
        {
            return null;
        }
    }

    internal static bool IsValidChromiumExtensionId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length != 32)
            return false;

        foreach (var ch in id)
        {
            if (ch is < 'a' or > 'p')
                return false;
        }
        return true;
    }

    private static string ResolveExtensionDirectory()
    {
        var candidate = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "MindTrack.BrowserExtension"));
        if (Directory.Exists(candidate))
            return candidate;

        var local = Path.Combine(AppContext.BaseDirectory, "MindTrack.BrowserExtension");
        return Directory.Exists(local) ? local : candidate;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        await StopAsync().ConfigureAwait(false);
        _disposed = true;
        if (_ownsSettingsService && _settingsService is IDisposable disposableSettings)
            disposableSettings.Dispose();
        _clientGate.Dispose();
        _lifecycleLock.Dispose();
    }
}
