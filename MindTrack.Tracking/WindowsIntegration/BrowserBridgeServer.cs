using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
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
    private const int MaxEnvelopeBytes = 128 * 1024;
    private const int MaxConcurrentClients = 16;
    private const int MaxRecentRequestIds = 512;
    private static readonly TimeSpan RequestIdDedupeTtl = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan DefaultIdleClientTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan DefaultLineReadTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultMaxConnectionLifetime = TimeSpan.FromHours(1);
    private static readonly HashSet<string> AllowedMessageTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "heartbeat",
        "ping",
        "status",
        "set_enabled"
    };
    private static readonly HashSet<string> AllowedPropertyNames = new(StringComparer.Ordinal)
    {
        "type",
        "domain",
        "browser",
        "observedAtUtc",
        "activeSeconds",
        "visitDelta",
        "enabled",
        "historyGeneration",
        "requestId"
    };

    private static readonly HashSet<string> AllowedEnvelopePropertyNames = new(StringComparer.Ordinal)
    {
        "protocolVersion",
        "sessionId",
        "seq",
        "hmac",
        "payload"
    };

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientProcessId);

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
    private readonly string _ipcSecretPath;
    private readonly object _ipcKeySync = new();
    private byte[]? _ipcSecretKey;
    private readonly IRegistryValueStore _registry;
    private readonly TimeSpan _idleClientTimeout;
    private readonly TimeSpan _lineReadTimeout;
    private readonly TimeSpan _maxConnectionLifetime;
    private readonly object _statusSync = new();
    private readonly SemaphoreSlim _clientGate = new(MaxConcurrentClients, MaxConcurrentClients);
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly ConcurrentDictionary<long, (NamedPipeServerStream Pipe, Task Completion)> _activeClients = new();
    private readonly object _dedupeSync = new();
    private readonly Dictionary<string, DateTimeOffset> _recentRequestIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _inFlightRequestIds = new(StringComparer.Ordinal);
    private readonly Queue<(string Id, DateTimeOffset SeenUtc)> _recentRequestOrder = new();
    private long _nextClientId;

    private BrowserBridgeStatus _status;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;
    private bool _started;
    private volatile bool _disposed;
    private DateTimeOffset? _blockedStateEnteredUtc;
    private readonly EventHandler<TrackingState> _trackerStateHandler;

    internal string IpcSecretPathForTest => _ipcSecretPath;
    internal bool EnforceStrictClientExecutableEvenForSameProcessForTest { get; set; }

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
        IRegistryValueStore? registryOverride = null,
        TimeSpan? idleClientTimeoutOverride = null,
        TimeSpan? lineReadTimeoutOverride = null,
        TimeSpan? maxConnectionLifetimeOverride = null,
        string? ipcSecretPathOverride = null)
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

        _pipeName = string.IsNullOrWhiteSpace(pipeNameOverride)
            ? IpcChannelProtocol.BuildDefaultPipeName()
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
        _idleClientTimeout = idleClientTimeoutOverride ?? DefaultIdleClientTimeout;
        _lineReadTimeout = lineReadTimeoutOverride ?? DefaultLineReadTimeout;
        _maxConnectionLifetime = maxConnectionLifetimeOverride ?? DefaultMaxConnectionLifetime;
        _ipcSecretPath = string.IsNullOrWhiteSpace(ipcSecretPathOverride)
            ? IpcChannelProtocol.ResolveDefaultSecretPath()
            : ipcSecretPathOverride;

        if (_usageTracker.CurrentState is TrackingState.Locked or TrackingState.Suspended)
            _blockedStateEnteredUtc = DateTimeOffset.UtcNow;

        _trackerStateHandler = (_, state) =>
        {
            if (state is TrackingState.Locked or TrackingState.Suspended)
                _blockedStateEnteredUtc ??= DateTimeOffset.UtcNow;
            else
                _blockedStateEnteredUtc = null;
        };
        _usageTracker.TrackingStateChanged += _trackerStateHandler;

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

            EnsureIpcSecretInitialized();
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
            if (_activeClients.IsEmpty)
            {
                lock (_statusSync)
                {
                    _status = _status with { IsConnected = false };
                }
                if (!_disposed)
                    StatusChanged?.Invoke(this, CurrentStatus);
            }
        }
    }

    public void ClearCachedStatus()
    {
        lock (_statusSync)
        {
            _status = _status with
            {
                IsConnected = !_activeClients.IsEmpty,
                LastDomain = null,
                LastHeartbeatUtc = null
            };
        }
        lock (_dedupeSync)
        {
            _recentRequestIds.Clear();
            _inFlightRequestIds.Clear();
            _recentRequestOrder.Clear();
        }
        if (!_disposed)
            StatusChanged?.Invoke(this, CurrentStatus);
    }

    public Task PauseForMaintenanceAsync(CancellationToken ct = default) => StopAsync(ct);

    public Task ResumeFromMaintenanceAsync(CancellationToken ct = default) => StartAsync(ct);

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
        string? requestId = null;
        int activeSeconds = 0;
        int visitDelta = 0;
        bool? setEnabledValue = null;
        long? clientHistoryGeneration = null;

        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return JsonSerializer.Serialize(new { ok = false, reason = "invalid_payload_type" });

            var root = doc.RootElement;
            foreach (var prop in root.EnumerateObject())
            {
                if (!AllowedPropertyNames.Contains(prop.Name))
                    return JsonSerializer.Serialize(new { ok = false, reason = "unexpected_property" });
            }

            if (root.TryGetProperty("type", out var tProp))
            {
                if (tProp.ValueKind != JsonValueKind.String)
                    return JsonSerializer.Serialize(new { ok = false, reason = "invalid_type" });
                type = tProp.GetString();
            }

            if (root.TryGetProperty("domain", out var dProp))
            {
                if (dProp.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                    return JsonSerializer.Serialize(new { ok = false, reason = "invalid_domain" });
                rawDomain = dProp.GetString();
            }

            if (root.TryGetProperty("browser", out var bProp))
            {
                if (bProp.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                    return JsonSerializer.Serialize(new { ok = false, reason = "invalid_browser" });
                browserName = bProp.GetString();
            }

            if (root.TryGetProperty("observedAtUtc", out var obsProp))
            {
                if (obsProp.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                    return JsonSerializer.Serialize(new { ok = false, reason = "invalid_timestamp" });
                observedAtUtcRaw = obsProp.GetString();
            }

            if (root.TryGetProperty("activeSeconds", out var sProp))
            {
                if (sProp.ValueKind != JsonValueKind.Number || !sProp.TryGetInt32(out var sVal) || sVal < 0 || sVal > 86400)
                    return JsonSerializer.Serialize(new { ok = false, reason = "invalid_active_seconds" });
                activeSeconds = sVal;
            }

            if (root.TryGetProperty("visitDelta", out var vProp))
            {
                if (vProp.ValueKind != JsonValueKind.Number || !vProp.TryGetInt32(out var vVal) || vVal < 0 || vVal > 100)
                    return JsonSerializer.Serialize(new { ok = false, reason = "invalid_visit_delta" });
                visitDelta = vVal;
            }

            if (root.TryGetProperty("enabled", out var enProp))
            {
                if (enProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return JsonSerializer.Serialize(new { ok = false, reason = "invalid_enabled" });
                setEnabledValue = enProp.GetBoolean();
            }

            if (root.TryGetProperty("historyGeneration", out var hgProp))
            {
                if (hgProp.ValueKind != JsonValueKind.Number || !hgProp.TryGetInt64(out var hgVal) || hgVal < 0)
                    return JsonSerializer.Serialize(new { ok = false, reason = "invalid_history_generation" });
                clientHistoryGeneration = hgVal;
            }

            if (root.TryGetProperty("requestId", out var reqProp))
            {
                if (reqProp.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                    return JsonSerializer.Serialize(new { ok = false, reason = "invalid_request_id" });
                requestId = reqProp.GetString();
                if (!string.IsNullOrWhiteSpace(requestId) && requestId.Length > 64)
                    return JsonSerializer.Serialize(new { ok = false, reason = "invalid_request_id" });
            }
        }
        catch (JsonException ex)
        {
            MindTrackLogger.Warning("BrowserBridge", "JsonParse", "Rejected malformed browser bridge message.", ex);
            return JsonSerializer.Serialize(new { ok = false, reason = "invalid_json" });
        }

        if (string.IsNullOrWhiteSpace(type))
            return JsonSerializer.Serialize(new { ok = false, reason = "missing_type" });

        if (!AllowedMessageTypes.Contains(type))
            return JsonSerializer.Serialize(new { ok = false, reason = "unsupported_type" });

        if (string.Equals(type, "set_enabled", StringComparison.OrdinalIgnoreCase) && !setEnabledValue.HasValue)
            return JsonSerializer.Serialize(new { ok = false, reason = "missing_enabled" });

        if (!string.IsNullOrWhiteSpace(rawDomain) && rawDomain.Length > 2048)
            return JsonSerializer.Serialize(new { ok = false, reason = "invalid_domain" });

        var normalizedDomain = WebsiteCategorizer.NormalizeDomain(rawDomain ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(rawDomain) && string.IsNullOrWhiteSpace(normalizedDomain))
            return JsonSerializer.Serialize(new { ok = false, reason = "invalid_domain" });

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

        var desktopLockedOrSuspendedOrError = _usageTracker.CurrentState is TrackingState.Locked or TrackingState.Suspended or TrackingState.Error;
        var blockedBoundary = _blockedStateEnteredUtc;
        var isStaleOrLiveWhileLocked = desktopLockedOrSuspendedOrError &&
            (blockedBoundary is null || attributedUtc >= blockedBoundary.Value.AddSeconds(-2) || (nowUtc - attributedUtc).TotalSeconds < 5);
        var trackingAllowed = settings.WebsiteTrackingEnabled &&
                              !_usageTracker.IsPaused &&
                              !_usageTracker.IsOnBreak &&
                              !isStaleOrLiveWhileLocked;
        var staleHistoryGeneration = clientHistoryGeneration.HasValue && clientHistoryGeneration.Value < settings.WebsiteHistoryGeneration;
        var isHeartbeat = string.Equals(type, "heartbeat", StringComparison.OrdinalIgnoreCase);

        if (isHeartbeat &&
            trackingAllowed &&
            !staleHistoryGeneration &&
            !string.IsNullOrWhiteSpace(normalizedDomain))
        {
            var clampedSec = Math.Clamp(activeSeconds, 0, 120);
            var clampedVisits = Math.Clamp(visitDelta, 0, 10);
            var hasRequestId = !string.IsNullOrWhiteSpace(requestId);
            if (!hasRequestId || TryBeginRequest(requestId!, nowUtc))
            {
                var committedOrIgnored = false;
                try
                {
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
                    committedOrIgnored = true;
                }
                finally
                {
                    if (hasRequestId)
                    {
                        if (committedOrIgnored)
                            CompleteRequest(requestId!, nowUtc);
                        else
                            AbandonRequest(requestId!);
                    }
                }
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
        var todayStr = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var todayByDomain = await _websiteRepository.GetTodayActiveSecondsByDomainAsync(today, ct).ConfigureAwait(false);
        var limits = await _limitsRepository.GetAllLimitsAsync(ct).ConfigureAwait(false);
        var limitReached = new List<string>();
        foreach (var limit in limits)
        {
            if (!limit.IsEnabled || limit.TargetType != LimitTargetType.Website)
                continue;

            var normalizedKey = WebsiteCategorizer.NormalizeDomain(limit.TargetKey);
            var lookupKey = string.IsNullOrEmpty(normalizedKey) ? limit.TargetKey : normalizedKey;
            var used = SumMatchingDomainSeconds(todayByDomain, lookupKey);
            var effectiveMinutes = string.Equals(limit.LastResetLocalDate, todayStr, StringComparison.Ordinal)
                ? limit.EffectiveLimitMinutes
                : limit.DailyLimitMinutes;
            if (used >= effectiveMinutes * 60L)
                limitReached.Add(lookupKey);
        }

        var response = new
        {
            ok = true,
            websiteTrackingEnabled = settings.WebsiteTrackingEnabled,
            isPaused = _usageTracker.IsPaused || _usageTracker.IsOnBreak,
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
                        if (_activeClients.IsEmpty)
                        {
                            lock (_statusSync)
                            {
                                _status = _status with { IsConnected = false };
                            }
                            if (!_disposed)
                                StatusChanged?.Invoke(this, CurrentStatus);
                        }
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
        // Defense-in-depth IPC security boundary:
        // 1. Named pipe DACL restricts access to current interactive Windows user SID (+ AppContainer SID if applicable).
        // 2. Client PID & executable identity validation rejects unexpected same-user binaries.
        // 3. Per-connection Protocol v2 HMAC-SHA256 challenge-response handshake authenticates possession of the
        //    ACL-restricted per-user IPC secret key without transferring secrets in plaintext over the pipe.
        // 4. Every authenticated frame carries an HMAC-protected sessionId and strictly increasing sequence number
        //    to prevent cross-session credential reuse and replay attacks.
        uint clientPid = 0;
        try
        {
            if (pipe.SafePipeHandle is { IsInvalid: false, IsClosed: false })
                GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out clientPid);
        }
        catch
        {
            clientPid = 0;
        }

        using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connCts.CancelAfter(_maxConnectionLifetime);
        var connToken = connCts.Token;

        await using (pipe)
        {
            try
            {
                using var bufferedReader = new BufferedStream(pipe, 4096);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                if (!VerifyClientProcessIdentity(clientPid, out var processRejectReason))
                {
                    MindTrackLogger.Warning("BrowserBridge", "PipeAuth", $"Rejected unauthorized pipe client process (pid={clientPid}, reason={processRejectReason}).");
                    await writer.WriteLineAsync(JsonSerializer.Serialize(new { ok = false, reason = processRejectReason }).AsMemory(), connToken).ConfigureAwait(false);
                    return;
                }

                var sessionId = Guid.NewGuid().ToString("N");
                var serverNonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

                var challenge = JsonSerializer.Serialize(new
                {
                    kind = "auth_challenge",
                    protocolVersion = IpcChannelProtocol.ProtocolVersion,
                    sessionId,
                    nonce = serverNonce
                });
                await writer.WriteLineAsync(challenge.AsMemory(), connToken).ConfigureAwait(false);

                var (handshakeLine, handshakeTimedOut) = await ReadBoundedLineAsync(
                    bufferedReader,
                    MaxEnvelopeBytes,
                    _lineReadTimeout,
                    _lineReadTimeout,
                    connToken).ConfigureAwait(false);
                if (handshakeTimedOut)
                {
                    MindTrackLogger.Warning("BrowserBridge", "PipeTimeout", $"Disconnected unauthenticated/stalled pipe client during handshake (pid={clientPid}).");
                    return;
                }
                if (string.IsNullOrWhiteSpace(handshakeLine))
                    return;

                var (authOk, authRejectReason, clientNonce) = ValidateHandshakeResponse(handshakeLine, sessionId, serverNonce, clientPid);
                if (!authOk)
                {
                    MindTrackLogger.Warning("BrowserBridge", "PipeAuth", $"Rejected pipe client handshake (pid={clientPid}, reason={authRejectReason}).");
                    await writer.WriteLineAsync(JsonSerializer.Serialize(new { ok = false, reason = authRejectReason }).AsMemory(), connToken).ConfigureAwait(false);
                    return;
                }

                var serverHmac = IpcChannelProtocol.ComputeServerHandshakeMacBase64(
                    EnsureIpcSecretInitialized(),
                    sessionId,
                    serverNonce,
                    clientNonce!);

                await writer.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    ok = true,
                    authenticated = true,
                    protocolVersion = IpcChannelProtocol.ProtocolVersion,
                    sessionId,
                    serverHmac
                }).AsMemory(), connToken).ConfigureAwait(false);

                long lastAcceptedSeq = 0;

                while (!connToken.IsCancellationRequested && pipe.IsConnected)
                {
                    var (line, timedOut) = await ReadBoundedLineAsync(
                        bufferedReader,
                        MaxEnvelopeBytes,
                        _idleClientTimeout,
                        _lineReadTimeout,
                        connToken).ConfigureAwait(false);
                    if (timedOut)
                    {
                        MindTrackLogger.Warning("BrowserBridge", "PipeTimeout", $"Disconnected stalled/idle pipe client (pid={clientPid}).");
                        break;
                    }
                    if (line is null)
                        break;

                    var (verified, rejectReason, innerPayload, nextSeq) = ValidateAndUnwrapEnvelope(line, sessionId, lastAcceptedSeq);
                    if (!verified || innerPayload is null)
                    {
                        var failJson = JsonSerializer.Serialize(new { ok = false, reason = rejectReason });
                        await writer.WriteLineAsync(failJson.AsMemory(), connToken).ConfigureAwait(false);
                        if (rejectReason is "session_mismatch" or "invalid_mac" or "invalid_envelope")
                            break;
                        continue;
                    }

                    lastAcceptedSeq = nextSeq;
                    var response = await ProcessIncomingMessageJsonAsync(innerPayload, connToken).ConfigureAwait(false);
                    await writer.WriteLineAsync(response.AsMemory(), connToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown or connection lifetime expiry.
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

    private bool VerifyClientProcessIdentity(uint clientPid, out string reason)
    {
        reason = string.Empty;
        if (clientPid == 0)
        {
            reason = "missing_client_pid";
            return false;
        }

        if (!EnforceStrictClientExecutableEvenForSameProcessForTest && clientPid == (uint)Environment.ProcessId)
            return true;

        var clientExePath = TryGetClientProcessExecutablePath(clientPid);
        var normalizedClient = AppIdentityHelper.NormalizeExecutablePath(clientExePath);
        if (string.IsNullOrWhiteSpace(normalizedClient))
        {
            reason = "unverified_client_process";
            return false;
        }

        var normalizedExpected = AppIdentityHelper.NormalizeExecutablePath(_nativeHostExePath);
        if (!string.IsNullOrWhiteSpace(normalizedExpected) &&
            string.Equals(normalizedClient, normalizedExpected, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        reason = "unauthorized_client_process";
        return false;
    }

    private static string? TryGetClientProcessExecutablePath(uint pid)
    {
        var handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero)
            return null;

        try
        {
            var buf = new char[2048];
            var size = (uint)buf.Length;
            if (NativeMethods.QueryFullProcessImageName(handle, 0, buf, ref size) && size > 0)
                return new string(buf, 0, (int)size);
            return null;
        }
        finally
        {
            NativeMethods.CloseHandle(handle);
        }
    }

    private (bool Ok, string RejectReason, string? ClientNonce) ValidateHandshakeResponse(
        string line,
        string expectedSessionId,
        string expectedServerNonce,
        uint clientPid)
    {
        try
        {
            using var doc = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 8 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return (false, "invalid_handshake", null);

            var root = doc.RootElement;
            if (!root.TryGetProperty("kind", out var kindProp) ||
                kindProp.ValueKind != JsonValueKind.String)
            {
                return root.TryGetProperty("type", out _)
                    ? (false, "unauthenticated", null)
                    : (false, "invalid_handshake", null);
            }

            if (!string.Equals(kindProp.GetString(), "auth_response", StringComparison.Ordinal))
                return (false, "invalid_handshake", null);

            if (!root.TryGetProperty("protocolVersion", out var verProp) ||
                verProp.ValueKind != JsonValueKind.Number ||
                !verProp.TryGetInt32(out var protoVer) ||
                protoVer != IpcChannelProtocol.ProtocolVersion)
            {
                return (false, "unsupported_protocol", null);
            }

            if (!root.TryGetProperty("sessionId", out var sidProp) ||
                sidProp.ValueKind != JsonValueKind.String ||
                !string.Equals(sidProp.GetString(), expectedSessionId, StringComparison.Ordinal))
            {
                return (false, "invalid_handshake", null);
            }

            if (!root.TryGetProperty("clientNonce", out var nonceProp) ||
                nonceProp.ValueKind != JsonValueKind.String)
            {
                return (false, "invalid_handshake", null);
            }

            var clientNonce = nonceProp.GetString();
            if (string.IsNullOrWhiteSpace(clientNonce) || clientNonce.Length < 16 || clientNonce.Length > 128)
                return (false, "invalid_handshake", null);

            if (!root.TryGetProperty("hmac", out var macProp) ||
                macProp.ValueKind != JsonValueKind.String)
            {
                return (false, "invalid_handshake", null);
            }

            var secretKey = EnsureIpcSecretInitialized();
            var expectedMac = IpcChannelProtocol.ComputeHandshakeMacBase64(
                secretKey,
                expectedSessionId,
                expectedServerNonce,
                clientNonce,
                clientPid);

            return IpcChannelProtocol.VerifyMacBase64(expectedMac, macProp.GetString())
                ? (true, string.Empty, clientNonce)
                : (false, "invalid_credentials", null);
        }
        catch (JsonException)
        {
            return (false, "invalid_handshake", null);
        }
    }

    private (bool Ok, string RejectReason, string? Payload, long Sequence) ValidateAndUnwrapEnvelope(
        string line,
        string expectedSessionId,
        long lastAcceptedSeq)
    {
        try
        {
            using var doc = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 10 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return (false, "invalid_envelope", null, lastAcceptedSeq);

            var root = doc.RootElement;
            foreach (var prop in root.EnumerateObject())
            {
                if (!AllowedEnvelopePropertyNames.Contains(prop.Name))
                    return (false, "invalid_envelope", null, lastAcceptedSeq);
            }

            if (!root.TryGetProperty("protocolVersion", out var verProp) ||
                verProp.ValueKind != JsonValueKind.Number ||
                !verProp.TryGetInt32(out var protoVer) ||
                protoVer != IpcChannelProtocol.ProtocolVersion)
            {
                return (false, "unsupported_protocol", null, lastAcceptedSeq);
            }

            if (!root.TryGetProperty("sessionId", out var sidProp) ||
                sidProp.ValueKind != JsonValueKind.String ||
                !string.Equals(sidProp.GetString(), expectedSessionId, StringComparison.Ordinal))
            {
                return (false, "session_mismatch", null, lastAcceptedSeq);
            }

            if (!root.TryGetProperty("seq", out var seqProp) ||
                seqProp.ValueKind != JsonValueKind.Number ||
                !seqProp.TryGetInt64(out var seq))
            {
                return (false, "invalid_envelope", null, lastAcceptedSeq);
            }

            if (seq <= lastAcceptedSeq)
                return (false, "replay_detected", null, lastAcceptedSeq);

            if (!root.TryGetProperty("payload", out var payloadProp) ||
                payloadProp.ValueKind != JsonValueKind.String)
            {
                return (false, "invalid_envelope", null, lastAcceptedSeq);
            }

            var innerPayload = payloadProp.GetString();
            if (string.IsNullOrWhiteSpace(innerPayload) || Encoding.UTF8.GetByteCount(innerPayload) > MaxMessageBytes)
                return (false, "invalid_envelope", null, lastAcceptedSeq);

            if (!root.TryGetProperty("hmac", out var macProp) ||
                macProp.ValueKind != JsonValueKind.String)
            {
                return (false, "invalid_mac", null, lastAcceptedSeq);
            }

            var secretKey = EnsureIpcSecretInitialized();
            var expectedMac = IpcChannelProtocol.ComputeMessageMacBase64(secretKey, expectedSessionId, seq, innerPayload);
            if (!IpcChannelProtocol.VerifyMacBase64(expectedMac, macProp.GetString()))
                return (false, "invalid_mac", null, lastAcceptedSeq);

            return (true, string.Empty, innerPayload, seq);
        }
        catch (JsonException)
        {
            return (false, "invalid_envelope", null, lastAcceptedSeq);
        }
    }

    private static async Task<(string? Line, bool TimedOut)> ReadBoundedLineAsync(
        Stream stream,
        int maxBytes,
        TimeSpan idleTimeout,
        TimeSpan lineTimeout,
        CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var single = new byte[1];
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var hasStartedLine = false;

        try
        {
            timeoutCts.CancelAfter(idleTimeout);

            while (true)
            {
                var read = await stream.ReadAsync(single.AsMemory(0, 1), timeoutCts.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    // EOF cleanly closed before newline. Discard incomplete lines rather than executing truncated JSON.
                    if (ms.Length > 0)
                        return (null, false);
                    return (null, false);
                }

                if (!hasStartedLine)
                {
                    hasStartedLine = true;
                    timeoutCts.CancelAfter(lineTimeout);
                }

                var b = single[0];
                if (b == '\n')
                    break;
                if (b == '\r')
                    continue;

                if (ms.Length >= maxBytes)
                {
                    MindTrackLogger.Warning("BrowserBridge", "PipeRead", $"Rejected oversized pipe message exceeding {maxBytes} bytes.");
                    return (null, false);
                }

                ms.WriteByte(b);
            }

            return (Encoding.UTF8.GetString(ms.ToArray()), false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, true);
        }
    }

    private static PipeSecurity CreateCurrentUserPipeSecurity()
    {
        var ps = new PipeSecurity();
        var userSid = WindowsIdentity.GetCurrent().User;
        if (userSid is not null)
        {
            ps.AddAccessRule(new PipeAccessRule(
                userSid,
                PipeAccessRights.FullControl,
                AccessControlType.Allow));
        }

        // If running inside a Windows AppContainer, the token also requires its own AppContainer SID in the DACL.
        var appContainerSid = TryGetCurrentAppContainerSid();
        if (appContainerSid is not null)
        {
            ps.AddAccessRule(new PipeAccessRule(
                appContainerSid,
                PipeAccessRights.FullControl,
                AccessControlType.Allow));
        }

        return ps;
    }

    private byte[] EnsureIpcSecretInitialized()
    {
        var current = Volatile.Read(ref _ipcSecretKey);
        if (current is not null)
        {
            if (File.Exists(_ipcSecretPath))
                return current;
        }

        lock (_ipcKeySync)
        {
            current = _ipcSecretKey;
            if (current is not null && File.Exists(_ipcSecretPath))
                return current;

            current = IpcChannelProtocol.LoadOrCreateSecretKey(_ipcSecretPath, TryRestrictFileToCurrentUser);
            Volatile.Write(ref _ipcSecretKey, current);
            return current;
        }
    }

    private static void TryRestrictFileToCurrentUser(string path)
    {
        try
        {
            var userSid = WindowsIdentity.GetCurrent().User;
            if (userSid is null)
                return;

            var fi = new FileInfo(path);
            var fs = fi.GetAccessControl();
            fs.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (FileSystemAccessRule existingRule in fs.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                fs.RemoveAccessRuleSpecific(existingRule);
            }
            fs.AddAccessRule(new FileSystemAccessRule(userSid, FileSystemRights.FullControl, AccessControlType.Allow));
            var appContainerSid = TryGetCurrentAppContainerSid();
            if (appContainerSid is not null)
            {
                fs.AddAccessRule(new FileSystemAccessRule(appContainerSid, FileSystemRights.FullControl, AccessControlType.Allow));
            }
            fi.SetAccessControl(fs);
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("BrowserBridge", "FileAcl", $"Could not restrict file ACL for '{Path.GetFileName(path)}'.", ex);
        }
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
                if (!string.IsNullOrWhiteSpace(origin) && IsValidChromiumExtensionOrigin(origin))
                    origins.Add(origin.Trim().ToLowerInvariant());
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
            description = "TYME Local Privacy-First Browser Bridge",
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

    public bool UnregisterNativeMessaging()
    {
        var success = true;
        try { _registry.DeleteSubKeyTree(_chromeKeyPath); }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("BrowserBridge", "Unregister", "Failed deleting Chrome Native Messaging registry key.", ex);
            success = false;
        }

        try { _registry.DeleteSubKeyTree(_edgeKeyPath); }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("BrowserBridge", "Unregister", "Failed deleting Edge Native Messaging registry key.", ex);
            success = false;
        }

        try
        {
            var manifestPath = Path.Combine(_manifestDirectory, $"{NativeHostName}.json");
            if (File.Exists(manifestPath))
                File.Delete(manifestPath);
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("BrowserBridge", "Unregister", "Failed deleting Native Messaging manifest JSON.", ex);
            success = false;
        }

        lock (_statusSync)
        {
            _status = _status with { IsNativeHostRegistered = CheckNativeHostRegistered() };
        }
        if (!_disposed)
        {
            StatusChanged?.Invoke(this, CurrentStatus);
        }
        return success;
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

    internal static bool IsValidChromiumExtensionOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin))
            return false;

        var trimmed = origin.Trim();
        if (!trimmed.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ||
            !trimmed.EndsWith("/", StringComparison.Ordinal))
            return false;

        var id = trimmed.Substring("chrome-extension://".Length, trimmed.Length - "chrome-extension://".Length - 1);
        return IsValidChromiumExtensionId(id);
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

    private static long SumMatchingDomainSeconds(IReadOnlyDictionary<string, long> todayByDomain, string ruleDomain)
    {
        if (string.IsNullOrWhiteSpace(ruleDomain))
            return 0;

        long total = 0;
        var suffix = "." + ruleDomain;
        foreach (var kv in todayByDomain)
        {
            if (string.Equals(kv.Key, ruleDomain, StringComparison.OrdinalIgnoreCase) ||
                kv.Key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                total += kv.Value;
            }
        }
        return total;
    }

    private bool TryBeginRequest(string requestId, DateTimeOffset nowUtc)
    {
        lock (_dedupeSync)
        {
            PruneExpiredRequestIdsLocked(nowUtc);
            if (_recentRequestIds.ContainsKey(requestId) || !_inFlightRequestIds.Add(requestId))
                return false;
            return true;
        }
    }

    private void CompleteRequest(string requestId, DateTimeOffset nowUtc)
    {
        lock (_dedupeSync)
        {
            _inFlightRequestIds.Remove(requestId);
            PruneExpiredRequestIdsLocked(nowUtc);
            if (_recentRequestIds.TryAdd(requestId, nowUtc))
            {
                _recentRequestOrder.Enqueue((requestId, nowUtc));
            }
            while (_recentRequestOrder.Count > MaxRecentRequestIds)
            {
                var (oldId, _) = _recentRequestOrder.Dequeue();
                _recentRequestIds.Remove(oldId);
            }
        }
    }

    private void AbandonRequest(string requestId)
    {
        lock (_dedupeSync)
        {
            _inFlightRequestIds.Remove(requestId);
        }
    }

    private void PruneExpiredRequestIdsLocked(DateTimeOffset nowUtc)
    {
        while (_recentRequestOrder.TryPeek(out var head) && nowUtc - head.SeenUtc > RequestIdDedupeTtl)
        {
            _recentRequestOrder.Dequeue();
            _recentRequestIds.Remove(head.Id);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _usageTracker.TrackingStateChanged -= _trackerStateHandler;
        await StopAsync().ConfigureAwait(false);
        _disposed = true;
        if (_ownsSettingsService && _settingsService is IDisposable disposableSettings)
            disposableSettings.Dispose();
        _clientGate.Dispose();
        _lifecycleLock.Dispose();
    }
}
