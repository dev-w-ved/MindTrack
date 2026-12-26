using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;

namespace MindTrack.NativeHost;

internal static class Program
{
    private const int MaxMessageBytes = 64 * 1024;
    private static readonly string PipeName = BuildPipeName();

    private static async Task Main()
    {
        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();
        await using var bridge = new PersistentPipeBridgeClient(PipeName);
        await RunMessageLoopAsync(stdin, stdout, bridge).ConfigureAwait(false);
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
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private NamedPipeClientStream? _pipe;
        private StreamWriter? _writer;

        public PersistentPipeBridgeClient(string pipeName)
        {
            _pipeName = pipeName;
        }

        public async Task<string> ForwardAsync(string json, CancellationToken ct = default)
        {
            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var cleanJson = json.Replace("\r", string.Empty).Replace("\n", string.Empty);

                for (var attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        using var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        callCts.CancelAfter(TimeSpan.FromSeconds(3));

                        await EnsureConnectedAsync(callCts.Token).ConfigureAwait(false);
                        await _writer!.WriteLineAsync(cleanJson.AsMemory(), callCts.Token).ConfigureAwait(false);
                        var response = await ReadBoundedResponseLineAsync(_pipe!, MaxMessageBytes, callCts.Token).ConfigureAwait(false);

                        if (string.IsNullOrWhiteSpace(response))
                        {
                            // Broken pipe EOF on reused handle: reconnect once before failing.
                            await ResetPipeAsync().ConfigureAwait(false);
                            if (attempt == 0)
                                continue;

                            return """{"ok":false,"reason":"empty_response","websiteTrackingEnabled":false,"blockedDomains":[],"limitReachedDomains":[]}""";
                        }

                        return response;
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
            if (_pipe is { IsConnected: true } && _writer is not null)
                return;

            await ResetPipeAsync().ConfigureAwait(false);

            var pipe = new NamedPipeClientStream(
                ".",
                _pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(750, ct).ConfigureAwait(false);

            _pipe = pipe;
            _writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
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
            if (_pipe is not null)
            {
                try { await _pipe.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            _writer = null;
            _pipe = null;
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
        var payload = Encoding.UTF8.GetBytes(json);
        var lenPrefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenPrefix, payload.Length);
        await stdout.WriteAsync(lenPrefix, ct).ConfigureAwait(false);
        await stdout.WriteAsync(payload, ct).ConfigureAwait(false);
        await stdout.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string BuildPipeName()
    {
        var sanitized = new string(Environment.UserName.Where(char.IsLetterOrDigit).ToArray());
        return $"MindTrack_BrowserBridge_{sanitized}";
    }
}
