using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using MindTrack.Core.Models;
using MindTrack.Core.Services;
using MindTrack.Data.Database;
using MindTrack.Data.Repositories;
using MindTrack.Intelligence.Analytics;
using Xunit;

namespace MindTrack.Tests;

public sealed class TymeBrandingTests : IDisposable
{
    private readonly string _tempDir;

    public TymeBrandingTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"TymeBrandingTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void BrandInfo_AndProjectMetadata_UseTymeIdentity()
    {
        Assert.Equal("TYME", BrandInfo.ProductName);
        Assert.Equal("MindTrack", BrandInfo.LegacyProductName);
        Assert.Equal("Understand your time. Take control of your day.", BrandInfo.Tagline);

        var root = FindRepoRoot();
        var props = XDocument.Load(Path.Combine(root, "Directory.Build.props"));
        Assert.Equal("TYME", props.Descendants("Product").First().Value);
        Assert.Equal("TYME Contributors", props.Descendants("Company").First().Value);
        Assert.Contains("TYME Contributors", props.Descendants("Copyright").First().Value);

        var appProj = File.ReadAllText(Path.Combine(root, "MindTrack.App", "MindTrack.App.csproj"));
        Assert.Contains("<AssemblyTitle>TYME</AssemblyTitle>", appProj, StringComparison.Ordinal);
        Assert.Contains(@"Assets\tyme-app.ico", appProj, StringComparison.Ordinal);
        Assert.DoesNotContain("mindtrack.ico", appProj, StringComparison.OrdinalIgnoreCase);

        var mainXaml = File.ReadAllText(Path.Combine(root, "MindTrack.App", "MainWindow.xaml"));
        Assert.Contains("Title=\"TYME\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Icon=\"Assets/tyme-app.ico\"", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("mindtrack.ico", mainXaml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LogoAssets_AndMultiResolutionIcos_ContainAllRequiredResolutions()
    {
        var root = FindRepoRoot();
        var brandingDir = Path.Combine(root, "MindTrack.App", "Assets", "Branding");
        var assetsDir = Path.Combine(root, "MindTrack.App", "Assets");
        var extIconsDir = Path.Combine(root, "MindTrack.BrowserExtension", "icons");

        foreach (var name in new[]
        {
            "tyme-logo-source.jpg",
            "tyme-logo-original.webp",
            "tyme-logo.png",
            "tyme-logo-transparent.png",
            "tyme-logo-dark.png",
            "tyme-logo-light.png",
            "tyme-mark.png"
        })
        {
            var p = Path.Combine(brandingDir, name);
            Assert.True(File.Exists(p), $"Missing branding asset: {name}");
            Assert.True(new FileInfo(p).Length > 1000, $"Branding asset unexpectedly empty: {name}");
        }

        int[] expectedSizes = [16, 24, 32, 48, 64, 128, 256];
        foreach (var icoName in new[] { "tyme-app.ico", "tyme-tray.ico", "tyme-installer.ico" })
        {
            var icoPath = Path.Combine(assetsDir, icoName);
            Assert.True(File.Exists(icoPath), $"Missing ICO: {icoName}");
            var sizes = ReadIcoSizes(icoPath);
            Assert.Equal(expectedSizes, sizes);
        }

        Assert.False(File.Exists(Path.Combine(assetsDir, "mindtrack.ico")), "Obsolete mindtrack.ico should be removed.");

        foreach (var extIcon in new[] { "tyme-16.png", "tyme-32.png", "tyme-48.png", "tyme-128.png" })
        {
            var p = Path.Combine(extIconsDir, extIcon);
            Assert.True(File.Exists(p), $"Missing extension icon: {extIcon}");
            Assert.True(new FileInfo(p).Length > 100, $"Extension icon unexpectedly empty: {extIcon}");
        }
    }

    [Fact]
    public void BrowserExtension_AndInstaller_PreserveUpgradeCompatibilityWhileRebranding()
    {
        var root = FindRepoRoot();
        var manifestPath = Path.Combine(root, "MindTrack.BrowserExtension", "manifest.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var m = doc.RootElement;
        Assert.Equal(3, m.GetProperty("manifest_version").GetInt32());
        Assert.Equal("TYME Digital Wellbeing Companion", m.GetProperty("name").GetString());
        Assert.Equal("TYME Companion", m.GetProperty("action").GetProperty("default_title").GetString());
        Assert.False(string.IsNullOrWhiteSpace(m.GetProperty("key").GetString()));
        Assert.Equal("icons/tyme-128.png", m.GetProperty("icons").GetProperty("128").GetString());

        var iss = File.ReadAllText(Path.Combine(root, "Installer", "MindTrack.iss"));
        Assert.Contains("#define MyAppName \"TYME\"", iss, StringComparison.Ordinal);
        Assert.Contains("#define MyAppURL \"https://github.com/dev-w-ved/MindTrack\"", iss, StringComparison.Ordinal);
        Assert.Contains("AppSupportURL={#MyAppURL}", iss, StringComparison.Ordinal);
        Assert.Contains("AppUpdatesURL={#MyAppURL}", iss, StringComparison.Ordinal);
        Assert.Contains("OutputBaseFilename=TYME-Setup-{#MyAppVersion}-x64", iss, StringComparison.Ordinal);
        Assert.Contains("SetupIconFile=..\\MindTrack.App\\Assets\\tyme-installer.ico", iss, StringComparison.Ordinal);
        Assert.Contains("AppId={{8D62A4C7-5F31-49B6-9C18-7F9A3D610E22}", iss, StringComparison.Ordinal);
        Assert.Contains("ValueName: \"MindTrack\"", iss, StringComparison.Ordinal);
        Assert.Contains("com.mindtrack.bridge", iss, StringComparison.Ordinal);
        Assert.Contains("[InstallDelete]", iss, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LegacyMindTrackDatabase_IsDetectedAndPreservedWithoutCreatingDuplicate()
    {
        var dbDir = Path.Combine(_tempDir, "MindTrack");
        var backupDir = Path.Combine(dbDir, "backups");
        var legacyDbPath = Path.Combine(dbDir, "mindtrack.db");
        var options = new DatabaseOptions(legacyDbPath, backupDir);
        var factory = new SqliteConnectionFactory(options);
        var usageRepo = new SqliteUsageRepository(factory);
        var settingsRepo = new SqliteSettingsRepository(factory);

        await usageRepo.InitializeAsync();
        await settingsRepo.SaveSettingsAsync(new UserSettings
        {
            HasCompletedOnboarding = true,
            DailyGoalMinutes = 240,
            IdleThresholdSeconds = 180
        });
        var t0 = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
        var app = await usageRepo.UpsertApplicationAsync("notepad.exe", "Notepad", @"C:\Windows\notepad.exe", AppCategory.Productive, t0);
        var date = new DateOnly(2026, 12, 20);
        await usageRepo.PersistSessionsBatchAsync([
            new UsageSession
            {
                SessionGroupId = Guid.NewGuid().ToString("N"),
                AppId = app.Id,
                LocalDate = date.ToString("yyyy-MM-dd"),
                LocalHour = 10,
                StartUtc = t0,
                EndUtc = t0.AddMinutes(15),
                ActiveSeconds = 900,
                IdleSeconds = 0,
                EndReason = SessionEndReason.Checkpoint
            }
        ]);

        // Simulate reopening under TYME build using the exact same DatabaseOptions default filename contract
        var reopenedFactory = new SqliteConnectionFactory(new DatabaseOptions(legacyDbPath, backupDir));
        var reopenedUsage = new SqliteUsageRepository(reopenedFactory);
        var reopenedSettings = new SqliteSettingsRepository(reopenedFactory);
        await reopenedUsage.InitializeAsync();

        var loadedSettings = await reopenedSettings.GetSettingsAsync();
        Assert.True(loadedSettings.HasCompletedOnboarding);
        Assert.Equal(240, loadedSettings.DailyGoalMinutes);
        var rows = await reopenedUsage.GetDailyUsageAsync(date);
        Assert.Contains(rows, r => r.ExecutableName == "notepad.exe" && r.TotalActiveSeconds == 900);
        Assert.Single(Directory.GetFiles(dbDir, "*.db"));
    }

    [Fact]
    public async Task ReportExporter_CsvAndPdf_UseTymeHeader()
    {
        var report = new AnalyticsReport
        {
            FromDate = new DateOnly(2026, 12, 20),
            ToDate = new DateOnly(2026, 12, 20),
            DayCount = 1,
            TotalActiveSeconds = 600,
            TotalIdleSeconds = 60,
            ProductiveSeconds = 600,
            UnproductiveSeconds = 0,
            TotalSessions = 1
        };

        var csvPath = Path.Combine(_tempDir, "tyme.csv");
        await ReportExporter.ExportCsvAsync(report, csvPath);
        Assert.StartsWith("TYME Usage Report", await File.ReadAllTextAsync(csvPath));

        var pdfPath = Path.Combine(_tempDir, "tyme.pdf");
        ReportExporter.ExportPdf(report, pdfPath);
        var pdfText = Encoding.Latin1.GetString(await File.ReadAllBytesAsync(pdfPath));
        Assert.Contains("TYME Digital Wellbeing Report", pdfText);
    }

    [Fact]
    public void BuiltAssemblyMetadata_UsesTymeProductAndCompany()
    {
        var root = FindRepoRoot();
        var appDll = Path.Combine(root, "MindTrack.App", "bin", "Release", "net10.0-windows", "MindTrack.dll");
        if (!File.Exists(appDll))
            appDll = typeof(global::MindTrack.App.App).Assembly.Location;

        var vi = FileVersionInfo.GetVersionInfo(appDll);
        Assert.Equal("TYME", vi.ProductName);
        Assert.Equal("TYME Contributors", vi.CompanyName);
        Assert.Equal("TYME", vi.FileDescription);
    }

    private static int[] ReadIcoSizes(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var count = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(4, 2));
        var sizes = new int[count];
        for (int i = 0; i < count; i++)
        {
            var entry = 6 + i * 16;
            sizes[i] = bytes[entry] == 0 ? 256 : bytes[entry];
        }
        Array.Sort(sizes);
        return sizes;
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
        throw new DirectoryNotFoundException("Could not locate MindTrack.sln.");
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
