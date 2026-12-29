using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Xunit;

namespace MindTrack.Tests;

public sealed class Phase5ReleaseEngineeringTests : IDisposable
{
    private readonly string _tempDir;

    public Phase5ReleaseEngineeringTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"MindTrackPhase5_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void F08_DirectoryBuildProps_And_InnoSetupScript_SupportSingleVersionSourceOfTruth()
    {
        var repoRoot = FindRepoRoot();
        var propsPath = Path.Combine(repoRoot, "Directory.Build.props");
        var issPath = Path.Combine(repoRoot, "Installer", "MindTrack.iss");
        var scriptPath = Path.Combine(repoRoot, "Installer", "Build-Release.ps1");

        var doc = XDocument.Load(propsPath);
        var versionEl = doc.Descendants("MindTrackVersion").FirstOrDefault();
        Assert.NotNull(versionEl);
        Assert.Matches(@"^\d+\.\d+\.\d+$", versionEl!.Value.Trim());

        var issContent = File.ReadAllText(issPath);
        Assert.Contains("#ifndef MyAppVersion", issContent, StringComparison.Ordinal);

        var scriptContent = File.ReadAllText(scriptPath);
        Assert.Contains("-AllowUnsignedDevelopmentBuild", scriptContent, StringComparison.Ordinal);
        Assert.Contains("-RequireSigning", scriptContent, StringComparison.Ordinal);
        Assert.Contains("ExpectedSignerThumbprint", scriptContent, StringComparison.Ordinal);
        Assert.Contains("signtool", scriptContent, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Get-AuthenticodeSignature", scriptContent, StringComparison.Ordinal);
        Assert.Contains("FileVersion", scriptContent, StringComparison.Ordinal);
        Assert.Contains("Get-FileHash", scriptContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task F07_F08_PublishApp_PropagatesCustomVersionAndCompletesNativeHostBundle()
    {
        var repoRoot = FindRepoRoot();
        var appProj = Path.Combine(repoRoot, "MindTrack.App", "MindTrack.App.csproj");
        var publishDir = Path.Combine(_tempDir, "pub_app");
        const string testVersion = "1.4.2";

        var psi = new ProcessStartInfo("dotnet")
        {
            Arguments = $"publish \"{appProj}\" -c Release -r win-x64 --self-contained false --no-restore -p:Version={testVersion} -o \"{publishDir}\" --disable-build-servers -m:1",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment["APPDATA"] = _tempDir;

        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        Assert.True(proc.ExitCode == 0, $"dotnet publish failed ({proc.ExitCode}):\n{stdout}\n{stderr}");

        // Verify all required app + native host files exist in single-command dotnet publish output
        var appExe = Path.Combine(publishDir, "MindTrack.exe");
        var appDll = Path.Combine(publishDir, "MindTrack.dll");
        var hostExe = Path.Combine(publishDir, "MindTrack.NativeHost.exe");
        var hostDll = Path.Combine(publishDir, "MindTrack.NativeHost.dll");
        var hostDeps = Path.Combine(publishDir, "MindTrack.NativeHost.deps.json");
        var hostRuntime = Path.Combine(publishDir, "MindTrack.NativeHost.runtimeconfig.json");

        Assert.True(File.Exists(appExe));
        Assert.True(File.Exists(appDll));
        Assert.True(File.Exists(hostExe));
        Assert.True(File.Exists(hostDll));
        Assert.True(File.Exists(hostDeps));
        Assert.True(File.Exists(hostRuntime));

        // Verify centralized version propagation on both desktop and native host binaries
        Assert.Equal("1.4.2.0", FileVersionInfo.GetVersionInfo(appExe).FileVersion);
        Assert.Equal("1.4.2.0", FileVersionInfo.GetVersionInfo(appDll).FileVersion);
        Assert.Equal("1.4.2.0", FileVersionInfo.GetVersionInfo(hostExe).FileVersion);
        Assert.Equal("1.4.2.0", FileVersionInfo.GetVersionInfo(hostDll).FileVersion);
        Assert.StartsWith(testVersion, FileVersionInfo.GetVersionInfo(hostExe).ProductVersion);

        // Verify published MindTrack.NativeHost.exe boots cleanly and answers a valid stdio Native Messaging request
        var hostPsi = new ProcessStartInfo(hostExe)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var hostProc = Process.Start(hostPsi)!;
        var reqBytes = Encoding.UTF8.GetBytes("""{"type":"ping"}""");
        var lenPrefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenPrefix, reqBytes.Length);
        await hostProc.StandardInput.BaseStream.WriteAsync(lenPrefix);
        await hostProc.StandardInput.BaseStream.WriteAsync(reqBytes);
        await hostProc.StandardInput.BaseStream.FlushAsync();
        hostProc.StandardInput.Close();

        var respLenBuf = new byte[4];
        var readLen = await hostProc.StandardOutput.BaseStream.ReadAsync(respLenBuf);
        Assert.Equal(4, readLen);
        var respLen = BinaryPrimitives.ReadInt32LittleEndian(respLenBuf);
        Assert.InRange(respLen, 2, 65536);

        var respBuf = new byte[respLen];
        var totalRead = 0;
        while (totalRead < respLen)
        {
            var n = await hostProc.StandardOutput.BaseStream.ReadAsync(respBuf.AsMemory(totalRead, respLen - totalRead));
            if (n == 0) break;
            totalRead += n;
        }
        Assert.Equal(respLen, totalRead);
        using var respDoc = JsonDocument.Parse(Encoding.UTF8.GetString(respBuf));
        Assert.True(respDoc.RootElement.TryGetProperty("ok", out _));
        await hostProc.WaitForExitAsync();
        Assert.Equal(0, hostProc.ExitCode);
    }

    [Fact]
    public async Task F09_ReleaseScript_RequiresSigningByDefaultAndRejectsInvalidCertificates()
    {
        var repoRoot = FindRepoRoot();
        var scriptPath = Path.Combine(repoRoot, "Installer", "Build-Release.ps1");

        // 1. Default production invocation without certificate must fail explicitly.
        var defaultNoCert = await RunReleaseScriptAsync(scriptPath, "-SkipTests -NoRestore");
        Assert.NotEqual(0, defaultNoCert.ExitCode);
        Assert.Contains("Production code signing is required", defaultNoCert.Output, StringComparison.OrdinalIgnoreCase);

        // 2. Explicit -RequireSigning even paired with -AllowUnsignedDevelopmentBuild must fail without cert.
        var forcedSigningNoCert = await RunReleaseScriptAsync(scriptPath, "-RequireSigning -AllowUnsignedDevelopmentBuild -SkipTests -NoRestore");
        Assert.NotEqual(0, forcedSigningNoCert.ExitCode);
        Assert.Contains("signing", forcedSigningNoCert.Output, StringComparison.OrdinalIgnoreCase);

        // 3. Missing/inaccessible PFX path must fail even when -AllowUnsignedDevelopmentBuild is passed.
        var missingPfxPath = Path.Combine(_tempDir, "missing-cert.pfx");
        var missingPfx = await RunReleaseScriptAsync(
            scriptPath,
            "-AllowUnsignedDevelopmentBuild -SkipTests -NoRestore",
            pfxPath: missingPfxPath,
            pfxPassword: "wrong");
        Assert.NotEqual(0, missingPfx.ExitCode);
        Assert.Contains("not found", missingPfx.Output, StringComparison.OrdinalIgnoreCase);

        // 4. Corrupt/invalid PFX file must fail pre-flight certificate validation.
        var corruptPfxPath = Path.Combine(_tempDir, "corrupt.pfx");
        await File.WriteAllTextAsync(corruptPfxPath, "not-a-valid-pkcs12-bundle");
        var corruptPfx = await RunReleaseScriptAsync(
            scriptPath,
            "-SkipTests -NoRestore",
            pfxPath: corruptPfxPath,
            pfxPassword: "wrong");
        Assert.NotEqual(0, corruptPfx.ExitCode);
        Assert.Contains("Unable to load signing PFX", corruptPfx.Output, StringComparison.OrdinalIgnoreCase);

        // 5. Unknown/missing thumbprint in store must fail.
        var unknownThumb = await RunReleaseScriptAsync(
            scriptPath,
            "-SkipTests -NoRestore",
            thumbprint: "0123456789ABCDEF0123456789ABCDEF01234567");
        Assert.NotEqual(0, unknownThumb.ExitCode);
        Assert.Contains("was not found", unknownThumb.Output, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(int ExitCode, string Output)> RunReleaseScriptAsync(
        string scriptPath,
        string scriptArgs,
        string thumbprint = "",
        string pfxPath = "",
        string pfxPassword = "")
    {
        var psi = new ProcessStartInfo("powershell")
        {
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" {scriptArgs}",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment["MINDTRACK_SIGN_CERT_THUMBPRINT"] = thumbprint;
        psi.Environment["MINDTRACK_SIGN_PFX_PATH"] = pfxPath;
        psi.Environment["MINDTRACK_SIGN_PFX_PASSWORD"] = pfxPassword;

        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return (proc.ExitCode, stdout + "\n" + stderr);
    }

    private static string FindRepoRoot([CallerFilePath] string callerFile = "")
    {
        var callerDir = Path.GetDirectoryName(callerFile);
        foreach (var startPath in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory(), callerDir ?? string.Empty })
        {
            if (string.IsNullOrWhiteSpace(startPath))
                continue;
            var dir = new DirectoryInfo(startPath);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "MindTrack.sln")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        throw new DirectoryNotFoundException("Could not locate MindTrack.sln from test base, working directory, or caller path.");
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
}
