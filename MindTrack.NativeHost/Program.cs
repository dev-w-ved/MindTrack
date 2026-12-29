using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace MindTrack.NativeHost;

internal static class Program
{
    internal const int MaxMessageBytes = 64 * 1024;
    private static readonly string PipeName = IpcChannelProtocol.BuildDefaultPipeName();

    private static async Task Main(string[] args)
    {
        if (args.Length > 0 && !string.IsNullOrWhiteSpace(args[0]))
        {
            if (!IsValidExtensionOrigin(args[0]))
            {
                Environment.ExitCode = 2;
                return;
            }
        }

        EnsurePrivateLogDirectoryAcl();

        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();
        await using var bridge = new PersistentPipeBridgeClient(PipeName);
        await RunMessageLoopAsync(stdin, stdout, bridge).ConfigureAwait(false);
    }

    internal static bool IsValidExtensionOrigin(string? origin)
    {
        const string prefix = "chrome-extension://";
        if (string.IsNullOrWhiteSpace(origin))
            return false;

        var trimmed = origin.Trim();
        if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !trimmed.EndsWith("/", StringComparison.Ordinal) ||
            trimmed.Length != prefix.Length + 32 + 1)
        {
            return false;
        }

        for (var i = prefix.Length; i < trimmed.Length - 1; i++)
        {
            var ch = char.ToLowerInvariant(trimmed[i]);
            if (ch is < 'a' or > 'p')
                return false;
        }

        return true;
    }

    private static void EnsurePrivateLogDirectoryAcl()
    {
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            var baseDir = Path.GetDirectoryName(IpcChannelProtocol.ResolveDefaultSecretPath())!;
            var logDir = Path.Combine(baseDir, "logs");
            Directory.CreateDirectory(logDir);
            var userSid = WindowsIdentity.GetCurrent().User;
            if (userSid is null)
                return;

            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var di = new DirectoryInfo(logDir);
            var security = di.GetAccessControl();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (FileSystemAccessRule existingRule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                security.RemoveAccessRuleSpecific(existingRule);
            }
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            security.AddAccessRule(new FileSystemAccessRule(userSid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(systemSid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(adminSid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            di.SetAccessControl(security);
        }
        catch
        {
            // Native host logging ACL hardening must never block IPC startup.
        }
    }

    internal static async Task RunMessageLoopAsync(
        Stream stdin,
        Stream stdout,
        PersistentPipeBridgeClient bridge,
        CancellationToken ct = default)
    {
        var lenBuf = new byte[4];

        while (!ct.IsCancellationRequested)
        {
            if (!await ReadExactAsync(stdin, lenBuf, 4, ct).ConfigureAwait(false))
                break;

            var length = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
            if (length <= 0 || length > MaxMessageBytes)
                break;

            var msgBuf = new byte[length];
            if (!await ReadExactAsync(stdin, msgBuf, length, ct).ConfigureAwait(false))
                break;

            var json = Encoding.UTF8.GetString(msgBuf);
            var responseJson = await bridge.ForwardAsync(json, ct).ConfigureAwait(false);
            await WriteNativeMessageAsync(stdout, responseJson, ct).ConfigureAwait(false);
        }
    }

    internal sealed class PersistentPipeBridgeClient : IAsyncDisposable
    {
        private readonly string _pipeName;
        private readonly string _ipcSecretPath;
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private NamedPipeClientStream? _pipe;
        private BufferedStream? _pipeReadStream;
        private StreamWriter? _writer;
        private string? _sessionId;
        private byte[]? _secretKey;
        private long _sequence;

        public PersistentPipeBridgeClient(string pipeName, string? ipcSecretPathOverride = null)
        {
            _pipeName = pipeName;
            _ipcSecretPath = string.IsNullOrWhiteSpace(ipcSecretPathOverride)
                ? IpcChannelProtocol.ResolveDefaultSecretPath()
                : ipcSecretPathOverride;
        }

        public async Task<string> ForwardAsync(string json, CancellationToken ct = default)
        {
            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var cleanJson = (json ?? string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty);

                for (var attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        using var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        callCts.CancelAfter(TimeSpan.FromMilliseconds(2500));

                        await EnsureConnectedAsync(callCts.Token).ConfigureAwait(false);
                        var seq = ++_sequence;
                        var mac = IpcChannelProtocol.ComputeMessageMacBase64(_secretKey!, _sessionId!, seq, cleanJson);
                        var envelopeJson = JsonSerializer.Serialize(new
                        {
                            protocolVersion = IpcChannelProtocol.ProtocolVersion,
                            sessionId = _sessionId,
                            seq,
                            hmac = mac,
                            payload = cleanJson
                        });

                        await _writer!.WriteLineAsync(envelopeJson.AsMemory(), callCts.Token).ConfigureAwait(false);
                        var response = await ReadBoundedResponseLineAsync(_pipeReadStream!, MaxMessageBytes, callCts.Token).ConfigureAwait(false);

                        if (string.IsNullOrWhiteSpace(response))
                        {
                            // Broken pipe EOF on reused handle: reconnect and re-authenticate once before failing.
                            await ResetPipeAsync().ConfigureAwait(false);
                            if (attempt == 0)
                                continue;

                            return """{"ok":false,"reason":"empty_response","websiteTrackingEnabled":false,"blockedDomains":[],"limitReachedDomains":[]}""";
                        }

                        return response;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        await ResetPipeAsync().ConfigureAwait(false);
                        return """{"ok":false,"reason":"ipc_auth_failed","websiteTrackingEnabled":false,"blockedDomains":[],"limitReachedDomains":[]}""";
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        await ResetPipeAsync().ConfigureAwait(false);
                        return """{"ok":false,"reason":"mindtrack_pipe_timeout","websiteTrackingEnabled":false,"blockedDomains":[],"limitReachedDomains":[]}""";
                    }
                    catch (TimeoutException)
                    {
                        await ResetPipeAsync().ConfigureAwait(false);
                        return """{"ok":false,"reason":"mindtrack_pipe_timeout","websiteTrackingEnabled":false,"blockedDomains":[],"limitReachedDomains":[]}""";
                    }
                    catch (IOException) when (attempt == 0)
                    {
                        await ResetPipeAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        await ResetPipeAsync().ConfigureAwait(false);
                        return """{"ok":false,"reason":"mindtrack_not_running","websiteTrackingEnabled":false,"blockedDomains":[],"limitReachedDomains":[]}""";
                    }
                }

                return """{"ok":false,"reason":"mindtrack_not_running","websiteTrackingEnabled":false,"blockedDomains":[],"limitReachedDomains":[]}""";
            }
            finally
            {
                _sendLock.Release();
            }
        }

        private async Task EnsureConnectedAsync(CancellationToken ct)
        {
            if (_pipe is { IsConnected: true } && _writer is not null && _secretKey is not null && !string.IsNullOrWhiteSpace(_sessionId))
                return;

            await ResetPipeAsync().ConfigureAwait(false);

            var secretKey = IpcChannelProtocol.TryReadValidKey(_ipcSecretPath)
                ?? throw new UnauthorizedAccessException("TYME IPC authentication secret unavailable.");

            var pipe = new NamedPipeClientStream(
                ".",
                _pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(750, ct).ConfigureAwait(false);

            try
            {
                var readStream = new BufferedStream(pipe, 4096);
                var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                var challengeLine = await ReadBoundedResponseLineAsync(readStream, MaxMessageBytes, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(challengeLine))
                    throw new UnauthorizedAccessException("Missing IPC challenge.");

                using var challengeDoc = JsonDocument.Parse(challengeLine);
                var cRoot = challengeDoc.RootElement;
                if (!cRoot.TryGetProperty("kind", out var cKind) ||
                    !string.Equals(cKind.GetString(), "auth_challenge", StringComparison.Ordinal) ||
                    !cRoot.TryGetProperty("protocolVersion", out var cVer) ||
                    !cVer.TryGetInt32(out var protoVer) ||
                    protoVer != IpcChannelProtocol.ProtocolVersion ||
                    !cRoot.TryGetProperty("sessionId", out var cSid) ||
                    !cRoot.TryGetProperty("nonce", out var cNonce))
                {
                    throw new UnauthorizedAccessException("Invalid IPC challenge schema.");
                }

                var sessionId = cSid.GetString();
                var serverNonce = cNonce.GetString();
                if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(serverNonce))
                    throw new UnauthorizedAccessException("Empty IPC challenge parameters.");

                var clientNonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
                var mac = IpcChannelProtocol.ComputeHandshakeMacBase64(
                    secretKey,
                    sessionId,
                    serverNonce,
                    clientNonce,
                    (uint)Environment.ProcessId);

                var responseJson = JsonSerializer.Serialize(new
                {
                    kind = "auth_response",
                    protocolVersion = IpcChannelProtocol.ProtocolVersion,
                    sessionId,
                    clientNonce,
                    hmac = mac
                });
                await writer.WriteLineAsync(responseJson.AsMemory(), ct).ConfigureAwait(false);

                var authResultLine = await ReadBoundedResponseLineAsync(readStream, MaxMessageBytes, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(authResultLine))
                    throw new UnauthorizedAccessException("Missing IPC auth acknowledgement.");

                using var authDoc = JsonDocument.Parse(authResultLine);
                var aRoot = authDoc.RootElement;
                if (!aRoot.TryGetProperty("ok", out var okProp) || okProp.ValueKind != JsonValueKind.True ||
                    !aRoot.TryGetProperty("authenticated", out var authProp) || authProp.ValueKind != JsonValueKind.True)
                {
                    throw new UnauthorizedAccessException("IPC handshake rejected by server.");
                }

                if (!aRoot.TryGetProperty("serverHmac", out var srvMacProp) ||
                    srvMacProp.ValueKind != JsonValueKind.String ||
                    !IpcChannelProtocol.VerifyMacBase64(
                        IpcChannelProtocol.ComputeServerHandshakeMacBase64(secretKey, sessionId, serverNonce, clientNonce),
                        srvMacProp.GetString()))
                {
                    throw new UnauthorizedAccessException("Server IPC mutual authentication failed.");
                }

                _pipe = pipe;
                _pipeReadStream = readStream;
                _writer = writer;
                _secretKey = secretKey;
                _sessionId = sessionId;
                _sequence = 0;
            }
            catch
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        private static async Task<string?> ReadBoundedResponseLineAsync(Stream stream, int maxBytes, CancellationToken ct)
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
                    return null;

                ms.WriteByte(b);
            }

            return Encoding.UTF8.GetString(ms.ToArray());
        }

        private async Task ResetPipeAsync()
        {
            try { _writer?.Dispose(); } catch { }
            if (_pipeReadStream is not null)
            {
                try { await _pipeReadStream.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            if (_pipe is not null)
            {
                try { await _pipe.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            _writer = null;
            _pipeReadStream = null;
            _pipe = null;
            _sessionId = null;
            _secretKey = null;
            _sequence = 0;
        }

        public async ValueTask DisposeAsync()
        {
            await ResetPipeAsync().ConfigureAwait(false);
            _sendLock.Dispose();
        }
    }

    internal static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken ct = default)
    {
        var offset = 0;
        while (offset < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), ct).ConfigureAwait(false);
            if (read == 0)
                return false;
            offset += read;
        }
        return true;
    }

    internal static async Task WriteNativeMessageAsync(Stream stdout, string json, CancellationToken ct = default)
    {
        var payload = Encoding.UTF8.GetBytes(json ?? string.Empty);
        if (payload.Length > MaxMessageBytes)
        {
            const string oversizedResp = """{"ok":false,"reason":"response_too_large","websiteTrackingEnabled":false,"blockedDomains":[],"limitReachedDomains":[]}""";
            payload = Encoding.UTF8.GetBytes(oversizedResp);
        }

        var lenPrefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenPrefix, payload.Length);
        await stdout.WriteAsync(lenPrefix, ct).ConfigureAwait(false);
        await stdout.WriteAsync(payload, ct).ConfigureAwait(false);
        await stdout.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string BuildPipeName() => IpcChannelProtocol.BuildDefaultPipeName();
}
