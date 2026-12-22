using System.Globalization;
using System.IO.Pipes;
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

    private const string ChromeNativeHostsKey = @"Software\Google\Chrome\NativeMessagingHosts\" + NativeHostName;
    private const string EdgeNativeHostsKey = @"Software\Microsoft\Edge\NativeMessagingHosts\" + NativeHostName;

    private readonly IWebsiteRepository _websiteRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly ILimitsRepository _limitsRepository;
    private readonly IUsageTracker _usageTracker;
    private readonly IFocusManager _focusManager;

    private readonly string _pipeName;
    private readonly string _extensionDirectory;
    private readonly object _statusSync = new();

    private BrowserBridgeStatus _status;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;
    private bool _started;
    private bool _disposed;

    public BrowserBridgeServer(
        IWebsiteRepository websiteRepository,
        ISettingsRepository settingsRepository,
        ILimitsRepository limitsRepository,
        IUsageTracker usageTracker,
        IFocusManager focusManager)
    {
        _websiteRepository = websiteRepository;
        _settingsRepository = settingsRepository;
        _limitsRepository = limitsRepository;
        _usageTracker = usageTracker;
        _focusManager = focusManager;

        var sanitizedUser = new string(Environment.UserName.Where(char.IsLetterOrDigit).ToArray());
        _pipeName = $"MindTrack_BrowserBridge_{sanitizedUser}";
        _extensionDirectory = ResolveExtensionDirectory();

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
        if (_started || _disposed)
            return;

        var settings = await _settingsRepository.GetSettingsAsync(ct).ConfigureAwait(false);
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

    public async Task StopAsync(CancellationToken ct = default)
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
            }
            _cts.Dispose();
            _cts = null;
        }
    }

    public bool RegisterNativeMessagingHosts(string? extensionId = null)
    {
        try
        {
            var manifestPath = WriteNativeMessagingManifest(extensionId);
            if (string.IsNullOrWhiteSpace(manifestPath))
                return false;

            using (var chromeKey = Registry.CurrentUser.CreateSubKey(ChromeNativeHostsKey))
                chromeKey?.SetValue(null, manifestPath, RegistryValueKind.String);

            using (var edgeKey = Registry.CurrentUser.CreateSubKey(EdgeNativeHostsKey))
                edgeKey?.SetValue(null, manifestPath, RegistryValueKind.String);

            lock (_statusSync)
            {
                _status = _status with { IsNativeHostRegistered = true };
            }
            StatusChanged?.Invoke(this, CurrentStatus);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<string> ProcessIncomingMessageJsonAsync(string json, CancellationToken ct = default)
    {
        var settings = await _settingsRepository.GetSettingsAsync(ct).ConfigureAwait(false);
        var nowUtc = DateTimeOffset.UtcNow;

        string? type = null;
        string? rawDomain = null;
        string? browserName = null;
        int activeSeconds = 0;
        int visitDelta = 0;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("type", out var tProp)) type = tProp.GetString();
            if (root.TryGetProperty("domain", out var dProp)) rawDomain = dProp.GetString();
            if (root.TryGetProperty("browser", out var bProp)) browserName = bProp.GetString();
            if (root.TryGetProperty("activeSeconds", out var sProp) && sProp.TryGetInt32(out var sVal)) activeSeconds = sVal;
            if (root.TryGetProperty("visitDelta", out var vProp) && vProp.TryGetInt32(out var vVal)) visitDelta = vVal;
        }
        catch
        {
            return JsonSerializer.Serialize(new { ok = false, reason = "invalid_json" });
        }

        if (string.Equals(type, "set_enabled", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("enabled", out var enProp))
                {
                    settings.WebsiteTrackingEnabled = enProp.GetBoolean();
                    await _settingsRepository.SaveSettingsAsync(settings, ct).ConfigureAwait(false);
                }
            }
            catch { }
        }

        var normalizedDomain = WebsiteCategorizer.NormalizeDomain(rawDomain ?? string.Empty);
        var trackingAllowed = settings.WebsiteTrackingEnabled && !_usageTracker.IsPaused;

        if (string.Equals(type, "heartbeat", StringComparison.OrdinalIgnoreCase) &&
            trackingAllowed &&
            !string.IsNullOrWhiteSpace(normalizedDomain))
        {
            var clampedSec = Math.Clamp(activeSeconds, 0, 30);
            var clampedVisits = Math.Clamp(visitDelta, 0, 10);

            var defaultCat = WebsiteCategorizer.GetDefaultCategory(normalizedDomain);
            var site = await _websiteRepository.UpsertWebsiteAsync(normalizedDomain, defaultCat, nowUtc, ct).ConfigureAwait(false);
            if (!site.IsExcluded && (clampedSec > 0 || clampedVisits > 0))
            {
                var localNow = nowUtc.ToLocalTime();
                await _websiteRepository.RecordWebsiteActivityAsync(
                    site.Id,
                    localNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    localNow.Hour,
                    clampedSec,
                    clampedVisits,
                    nowUtc,
                    ct).ConfigureAwait(false);
            }
        }

        lock (_statusSync)
        {
            _status = _status with
            {
                IsConnected = true,
                IsWebsiteTrackingEnabled = settings.WebsiteTrackingEnabled,
                LastBrowserName = string.IsNullOrWhiteSpace(browserName) ? _status.LastBrowserName : browserName,
                LastDomain = string.IsNullOrWhiteSpace(normalizedDomain) ? _status.LastDomain : normalizedDomain,
                LastHeartbeatUtc = nowUtc
            };
        }
        StatusChanged?.Invoke(this, CurrentStatus);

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

            var used = todayByDomain.GetValueOrDefault(limit.TargetKey, 0);
            if (used >= limit.EffectiveLimitMinutes * 60L)
                limitReached.Add(limit.TargetKey);
        }

        var response = new
        {
            ok = true,
            websiteTrackingEnabled = settings.WebsiteTrackingEnabled,
            isPaused = _usageTracker.IsPaused,
            blockedDomains = blockedDomains.ToArray(),
            limitReachedDomains = limitReached.ToArray()
        };

        return JsonSerializer.Serialize(response);
    }

    private async Task RunPipeListenerAsync(CancellationToken ct)
    {
        var pipeSecurity = CreateCurrentUserPipeSecurity();

        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = NamedPipeServerStreamAcl.Create(
                    _pipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 4096,
                    outBufferSize: 4096,
                    pipeSecurity);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                _ = HandleClientConnectionAsync(server, ct);
                server = null; // Ownership transferred to client task.
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch
            {
                server?.Dispose();
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleClientConnectionAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await using (pipe)
        {
            try
            {
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                while (!ct.IsCancellationRequested && pipe.IsConnected)
                {
                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line is null)
                        break;

                    var response = await ProcessIncomingMessageJsonAsync(line, ct).ConfigureAwait(false);
                    await writer.WriteLineAsync(response).ConfigureAwait(false);
                }
            }
            catch
            {
                // Client disconnected or canceled.
            }
        }
    }

    private static PipeSecurity CreateCurrentUserPipeSecurity()
    {
        var ps = new PipeSecurity();
        var userSid = WindowsIdentity.GetCurrent().User;
        if (userSid is not null)
        {
            ps.AddAccessRule(new PipeAccessRule(userSid, PipeAccessRights.FullControl, AccessControlType.Allow));
        }
        return ps;
    }

    private static string WriteNativeMessagingManifest(string? customExtensionId)
    {
        var envDataDir = Environment.GetEnvironmentVariable("MINDTRACK_DATA_DIR");
        var baseDir = !string.IsNullOrWhiteSpace(envDataDir)
            ? envDataDir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MindTrack");

        var nmDir = Path.Combine(baseDir, "native_messaging");
        Directory.CreateDirectory(nmDir);

        var nativeExePath = Path.Combine(AppContext.BaseDirectory, "MindTrack.NativeHost.exe");
        var origins = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            $"chrome-extension://{DefaultPinnedExtensionId}/"
        };

        if (!string.IsNullOrWhiteSpace(customExtensionId))
        {
            var cleanedId = customExtensionId.Trim().Replace("chrome-extension://", string.Empty).Trim('/');
            if (cleanedId.Length >= 16)
                origins.Add($"chrome-extension://{cleanedId}/");
        }

        var manifest = new
        {
            name = NativeHostName,
            description = "MindTrack Local Privacy-First Browser Bridge",
            path = nativeExePath,
            type = "stdio",
            allowed_origins = origins.ToArray()
        };

        var manifestPath = Path.Combine(nmDir, $"{NativeHostName}.json");
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        return manifestPath;
    }

    private static bool CheckNativeHostRegistered()
    {
        try
        {
            using var chromeKey = Registry.CurrentUser.OpenSubKey(ChromeNativeHostsKey);
            using var edgeKey = Registry.CurrentUser.OpenSubKey(EdgeNativeHostsKey);
            var chromeVal = chromeKey?.GetValue(null) as string;
            var edgeVal = edgeKey?.GetValue(null) as string;
            return (!string.IsNullOrWhiteSpace(chromeVal) && File.Exists(chromeVal)) ||
                   (!string.IsNullOrWhiteSpace(edgeVal) && File.Exists(edgeVal));
        }
        catch
        {
            return false;
        }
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

        _disposed = true;
        await StopAsync().ConfigureAwait(false);
    }
}
