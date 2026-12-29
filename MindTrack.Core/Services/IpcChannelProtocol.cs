using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

#if NATIVE_HOST_STANDALONE
namespace MindTrack.NativeHost;
#else
namespace MindTrack.Core.Services;
#endif

internal static class IpcChannelProtocol
{
    public const int ProtocolVersion = 2;
    public const string SecretFileName = "ipc-secret.key";
    public const int SecretKeyByteLength = 32;
    private const string DpapiPrefix = "DPAPI1:";
    private const int CryptProtectUiForbidden = 0x01;

    public static string BuildDefaultPipeName()
    {
        var dataDirScope = Environment.GetEnvironmentVariable("MINDTRACK_DATA_DIR") ?? string.Empty;
        var userScope = $"{Environment.UserDomainName}\\{Environment.UserName}|{dataDirScope}".ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userScope));
        return $"MindTrack.BrowserBridge.{Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant()}";
    }

    public static string ResolveDefaultSecretPath()
    {
        var envDataDir = Environment.GetEnvironmentVariable("MINDTRACK_DATA_DIR");
        var baseDir = !string.IsNullOrWhiteSpace(envDataDir)
            ? envDataDir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MindTrack");
        return Path.Combine(baseDir, SecretFileName);
    }

    public static byte[] LoadOrCreateSecretKey(string secretFilePath, Action<string>? applyFileAcl = null)
    {
        var existing = TryReadValidKey(secretFilePath, out var wasDpapiProtected);
        if (existing is not null)
        {
            if (OperatingSystem.IsWindows() && !wasDpapiProtected)
            {
                TryUpgradeSecretToDpapi(secretFilePath, existing, applyFileAcl);
            }
            applyFileAcl?.Invoke(secretFilePath);
            return existing;
        }

        var dir = Path.GetDirectoryName(secretFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }
        else
        {
            dir = Directory.GetCurrentDirectory();
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            existing = TryReadValidKey(secretFilePath, out wasDpapiProtected);
            if (existing is not null)
            {
                if (OperatingSystem.IsWindows() && !wasDpapiProtected)
                    TryUpgradeSecretToDpapi(secretFilePath, existing, applyFileAcl);
                applyFileAcl?.Invoke(secretFilePath);
                return existing;
            }

            var candidate = RandomNumberGenerator.GetBytes(SecretKeyByteLength);
            if (TryWriteSecretAtomically(secretFilePath, dir, candidate, applyFileAcl, overwrite: attempt == 2))
                return candidate;
        }

        return TryReadValidKey(secretFilePath)
            ?? throw new IOException($"Unable to initialize TYME local IPC secret at '{Path.GetFileName(secretFilePath)}'.");
    }

    private static void TryUpgradeSecretToDpapi(string secretFilePath, byte[] rawKey, Action<string>? applyFileAcl)
    {
        try
        {
            var dir = Path.GetDirectoryName(secretFilePath);
            if (string.IsNullOrWhiteSpace(dir))
                dir = Directory.GetCurrentDirectory();
            TryWriteSecretAtomically(secretFilePath, dir, rawKey, applyFileAcl, overwrite: true);
        }
        catch
        {
            // Best-effort upgrade of legacy plaintext secret; caller still receives validated key.
        }
    }

    private static bool TryWriteSecretAtomically(
        string secretFilePath,
        string dir,
        byte[] secretBytes,
        Action<string>? applyFileAcl,
        bool overwrite)
    {
        var encodedText = EncodeSecretText(secretBytes);
        var encoded = Encoding.ASCII.GetBytes(encodedText);
        var tempPath = Path.Combine(dir, $".{SecretFileName}.{Guid.NewGuid():N}.tmp");

        try
        {
            // Stage an empty temp file and apply owner-only ACLs before any secret bytes touch disk.
            using (new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
            }

            applyFileAcl?.Invoke(tempPath);

            using (var fs = new FileStream(tempPath, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                fs.Write(encoded, 0, encoded.Length);
                fs.Flush(true);
            }

            File.Move(tempPath, secretFilePath, overwrite: overwrite);
            applyFileAcl?.Invoke(secretFilePath);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encoded);
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // Best-effort cleanup of temp secret stage file.
            }
        }
    }

    public static byte[]? TryReadValidKey(string secretFilePath)
        => TryReadValidKey(secretFilePath, out _);

    public static byte[]? TryReadValidKey(string secretFilePath, out bool wasDpapiProtected)
    {
        wasDpapiProtected = false;
        try
        {
            if (!File.Exists(secretFilePath))
                return null;

            var rawText = File.ReadAllText(secretFilePath, Encoding.ASCII).Trim();
            if (rawText.StartsWith(DpapiPrefix, StringComparison.Ordinal))
            {
                if (!OperatingSystem.IsWindows())
                    return null;

                var protectedBytes = Convert.FromBase64String(rawText[DpapiPrefix.Length..]);
                var unprotected = TryUnprotectWithDpapi(protectedBytes);
                if (unprotected is { Length: SecretKeyByteLength })
                {
                    wasDpapiProtected = true;
                    return unprotected;
                }
                return null;
            }

            var bytes = Convert.FromBase64String(rawText);
            return bytes.Length == SecretKeyByteLength ? bytes : null;
        }
        catch
        {
            return null;
        }
    }

    public static string ComputeHandshakeMacBase64(
        byte[] secretKey,
        string sessionId,
        string serverNonce,
        string clientNonce,
        uint clientProcessId)
    {
        var message = $"MINDTRACK-IPC-V2-AUTH|{sessionId}|{serverNonce}|{clientNonce}|{clientProcessId}";
        var mac = HMACSHA256.HashData(secretKey, Encoding.UTF8.GetBytes(message));
        return Convert.ToBase64String(mac);
    }

    public static string ComputeServerHandshakeMacBase64(
        byte[] secretKey,
        string sessionId,
        string serverNonce,
        string clientNonce)
    {
        var message = $"MINDTRACK-IPC-V2-SRV|{sessionId}|{serverNonce}|{clientNonce}";
        var mac = HMACSHA256.HashData(secretKey, Encoding.UTF8.GetBytes(message));
        return Convert.ToBase64String(mac);
    }

    public static string ComputeMessageMacBase64(
        byte[] secretKey,
        string sessionId,
        long sequence,
        string payloadJson)
    {
        var message = $"MINDTRACK-IPC-V2-MSG|{sessionId}|{sequence}|{payloadJson}";
        var mac = HMACSHA256.HashData(secretKey, Encoding.UTF8.GetBytes(message));
        return Convert.ToBase64String(mac);
    }

    public static bool VerifyMacBase64(string expectedBase64, string? actualBase64)
    {
        if (string.IsNullOrWhiteSpace(actualBase64))
            return false;

        try
        {
            var expected = Convert.FromBase64String(expectedBase64);
            var actual = Convert.FromBase64String(actualBase64.Trim());
            return expected.Length == actual.Length && CryptographicOperations.FixedTimeEquals(expected, actual);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string EncodeSecretText(byte[] rawKey)
    {
        if (OperatingSystem.IsWindows())
        {
            var protectedBytes = TryProtectWithDpapi(rawKey);
            if (protectedBytes is { Length: > 0 })
                return DpapiPrefix + Convert.ToBase64String(protectedBytes);
        }

        return Convert.ToBase64String(rawKey);
    }

    private static byte[]? TryProtectWithDpapi(byte[] rawKey)
    {
        var inPtr = Marshal.AllocHGlobal(rawKey.Length);
        var outBlob = default(DataBlob);
        try
        {
            Marshal.Copy(rawKey, 0, inPtr, rawKey.Length);
            var inBlob = new DataBlob { cbData = rawKey.Length, pbData = inPtr };
            if (!CryptProtectData(ref inBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob) ||
                outBlob.pbData == IntPtr.Zero ||
                outBlob.cbData <= 0)
            {
                return null;
            }

            var protectedBytes = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, protectedBytes, 0, outBlob.cbData);
            return protectedBytes;
        }
        finally
        {
            for (var i = 0; i < rawKey.Length; i++)
                Marshal.WriteByte(inPtr, i, 0);
            Marshal.FreeHGlobal(inPtr);

            if (outBlob.pbData != IntPtr.Zero)
                LocalFree(outBlob.pbData);
        }
    }

    private static byte[]? TryUnprotectWithDpapi(byte[] protectedBytes)
    {
        var inPtr = Marshal.AllocHGlobal(protectedBytes.Length);
        var outBlob = default(DataBlob);
        try
        {
            Marshal.Copy(protectedBytes, 0, inPtr, protectedBytes.Length);
            var inBlob = new DataBlob { cbData = protectedBytes.Length, pbData = inPtr };
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob) ||
                outBlob.pbData == IntPtr.Zero ||
                outBlob.cbData <= 0)
            {
                return null;
            }

            var rawBytes = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, rawBytes, 0, outBlob.cbData);
            return rawBytes;
        }
        finally
        {
            Marshal.FreeHGlobal(inPtr);

            if (outBlob.pbData != IntPtr.Zero)
            {
                for (var i = 0; i < outBlob.cbData; i++)
                    Marshal.WriteByte(outBlob.pbData, i, 0);
                LocalFree(outBlob.pbData);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
