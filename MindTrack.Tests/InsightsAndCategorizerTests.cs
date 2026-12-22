using MindTrack.Core.Models;
using MindTrack.Core.Services;
using MindTrack.Intelligence;
using Xunit;

namespace MindTrack.Tests;

public sealed class InsightsAndCategorizerTests
{
    [Fact]
    public void InsightsService_ReturnsHonestMessage_WhenDataIsInsufficient()
    {
        var service = new Milestone1InsightsService();
        var snapshot = new DashboardSnapshot
        {
            Date = new DateOnly(2026, 12, 21),
            TotalActiveSeconds = 20
        };

        var insights = service.GenerateDashboardInsights(snapshot);
        Assert.Single(insights);
        Assert.Contains("Collecting", insights[0].Title);
    }

    [Fact]
    public void InsightsService_GeneratesTopAppAndComparison_FromRealData()
    {
        var service = new Milestone1InsightsService();
        var hourly = Enumerable.Range(0, 24)
            .Select(h => new HourlyActivityPoint(h, h == 10 ? 2400 : 0, 0))
            .ToArray();

        var snapshot = new DashboardSnapshot
        {
            Date = new DateOnly(2026, 12, 21),
            TotalActiveSeconds = 3600,
            YesterdayActiveSeconds = 4800,
            HasYesterdayData = true,
            ProductiveSeconds = 2400,
            TopApplications =
            [
                new TopAppUsageItem(1, "code.exe", "Visual Studio Code", null, AppCategory.Productive, 2400, 66.7, 1800, true)
            ],
            HourlyActivity = hourly
        };

        var insights = service.GenerateDashboardInsights(snapshot);
        Assert.Equal(2, insights.Count);
        Assert.Contains("Visual Studio Code", insights[0].Description);
        Assert.Contains("less active screen time", insights[1].Description);
    }

    [Fact]
    public void AppCategorizer_ResolvesKnownAndUnknownApps()
    {
        Assert.Equal(AppCategory.Productive, AppCategorizer.GetDefaultCategory("code.exe"));
        Assert.Equal(AppCategory.Entertainment, AppCategorizer.GetDefaultCategory("spotify.exe"));
        Assert.Equal(AppCategory.Social, AppCategorizer.GetDefaultCategory("discord.exe"));
        Assert.Equal("Visual Studio Code", AppCategorizer.ResolveFriendlyName("code.exe"));
        Assert.Equal("MyCustomTool", AppCategorizer.ResolveFriendlyName("myCustomTool.exe"));
    }
}
