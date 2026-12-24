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
        var lenBuf = new byte[4];

        while (true)
        {
            if (!await ReadExactAsync(stdin, lenBuf, 4).ConfigureAwait(false))
                break;

            var length = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
            if (length <= 0 || length > MaxMessageBytes)
                break;

            var msgBuf = new byte[length];
            if (!await ReadExactAsync(stdin, msgBuf, length).ConfigureAwait(false))
                break;

            var json = Encoding.UTF8.GetString(msgBuf);
            var responseJson = await ForwardToMindTrackAsync(json).ConfigureAwait(false);
            await WriteNativeMessageAsync(stdout, responseJson).ConfigureAwait(false);
        }
    }

    private static async Task<string> ForwardToMindTrackAsync(string json)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var pipe = new NamedPipeClientStream(
                ".",
                PipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(750, cts.Token).ConfigureAwait(false);

            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);

            var cleanJson = json.Replace("\r", string.Empty).Replace("\n", string.Empty);
            await writer.WriteLineAsync(cleanJson.AsMemory(), cts.Token).ConfigureAwait(false);
            var response = await reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(response)
                ? """{"ok":false,"reason":"empty_response","websiteTrackingEnabled":false,"blockedDomains":[],"limitReachedDomains":[]}"""
                : response;
        }
        catch (TimeoutException)
        {
            return """{"ok":false,"reason":"mindtrack_pipe_timeout","websiteTrackingEnabled":false,"blockedDomains":[],"limitReachedDomains":[]}""";
        }
        catch
        {
            return """{"ok":false,"reason":"mindtrack_not_running","websiteTrackingEnabled":false,"blockedDomains":[],"limitReachedDomains":[]}""";
        }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int count)
    {
        var offset = 0;
        while (offset < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset)).ConfigureAwait(false);
            if (read == 0)
                return false;
            offset += read;
        }
        return true;
    }

    private static async Task WriteNativeMessageAsync(Stream stdout, string json)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        var lenPrefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenPrefix, payload.Length);
        await stdout.WriteAsync(lenPrefix).ConfigureAwait(false);
        await stdout.WriteAsync(payload).ConfigureAwait(false);
        await stdout.FlushAsync().ConfigureAwait(false);
    }

    private static string BuildPipeName()
    {
        var sanitized = new string(Environment.UserName.Where(char.IsLetterOrDigit).ToArray());
        return $"MindTrack_BrowserBridge_{sanitized}";
    }
}
