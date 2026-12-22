using System.Collections.ObjectModel;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;

namespace MindTrack.App.ViewModels;

public sealed class MilestoneSectionViewModel : ObservableObject
{
    public MilestoneSectionViewModel(
        string title,
        string milestoneLabel,
        string summary,
        IReadOnlyList<string> plannedCapabilities,
        string primaryActionLabel,
        Action primaryAction,
        IUsageTracker? tracker = null)
    {
        Title = title;
        MilestoneLabel = milestoneLabel;
        Summary = summary;
        PlannedCapabilities = plannedCapabilities;
        PrimaryActionLabel = primaryActionLabel;
        PrimaryActionCommand = new RelayCommand(primaryAction);
        _tracker = tracker;
    }

    private readonly IUsageTracker? _tracker;

    public string Title { get; }
    public string MilestoneLabel { get; }
    public string Summary { get; }
    public IReadOnlyList<string> PlannedCapabilities { get; }
    public string PrimaryActionLabel { get; }
    public RelayCommand PrimaryActionCommand { get; }
    public ObservableCollection<SmartInsightItem> LiveInsights { get; } = [];
    public bool HasLiveInsights => LiveInsights.Count > 0;

    public async Task RefreshInsightsIfApplicableAsync()
    {
        if (_tracker is null)
            return;

        var snapshot = await _tracker.GetDashboardSnapshotAsync(DateOnly.FromDateTime(DateTime.Now));
        LiveInsights.Clear();
        foreach (var item in snapshot.SmartInsights)
        {
            LiveInsights.Add(item);
        }
        OnPropertyChanged(nameof(HasLiveInsights));
    }
}
