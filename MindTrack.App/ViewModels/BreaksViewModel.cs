using System.Collections.ObjectModel;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;

namespace MindTrack.App.ViewModels;

public sealed class BreakRuleRowViewModel : ObservableObject
{
    private readonly Func<BreakRule, Task> _onChanged;
    private readonly Func<long, Task> _onTrigger;
    private readonly Func<long, Task> _onDelete;
    private bool _isEnabled;
    private int _intervalMinutes;

    public BreakRuleRowViewModel(
        BreakRule rule,
        int secondsRemaining,
        Func<BreakRule, Task> onChanged,
        Func<long, Task> onTrigger,
        Func<long, Task> onDelete)
    {
        Rule = rule;
        _isEnabled = rule.IsEnabled;
        _intervalMinutes = rule.IntervalMinutes;
        _onChanged = onChanged;
        _onTrigger = onTrigger;
        _onDelete = onDelete;

        NextDueText = rule.IsEnabled
            ? $"Next in {DurationFormatter.FormatCompact(secondsRemaining)}"
            : "Disabled";

        var totalSeconds = Math.Max(1, rule.IntervalMinutes * 60);
        var elapsedSeconds = Math.Clamp(totalSeconds - secondsRemaining, 0, totalSeconds);
        ProgressValue = rule.IsEnabled ? Math.Round(elapsedSeconds * 100.0 / totalSeconds, 1) : 0;

        TriggerNowCommand = new AsyncRelayCommand(() => _onTrigger(Rule.Id));
        DeleteCommand = new AsyncRelayCommand(() => _onDelete(Rule.Id));
    }

    public BreakRule Rule { get; }
    public string Title => Rule.Title;
    public string Message => Rule.Message;
    public string KindLabel => Rule.Kind.ToString();
    public bool IsCustom => Rule.Kind == BreakKind.Custom;
    public string NextDueText { get; }
    public double ProgressValue { get; }
    public AsyncRelayCommand TriggerNowCommand { get; }
    public AsyncRelayCommand DeleteCommand { get; }

    public IReadOnlyList<int> IntervalChoices { get; } = [5, 10, 15, 20, 30, 45, 60, 90, 120];

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (SetProperty(ref _isEnabled, value))
            {
                Rule.IsEnabled = value;
                _ = _onChanged(Rule);
            }
        }
    }

    public int IntervalMinutes
    {
        get => _intervalMinutes;
        set
        {
            var clamped = Math.Clamp(value, 1, 480);
            if (SetProperty(ref _intervalMinutes, clamped))
            {
                Rule.IntervalMinutes = clamped;
                _ = _onChanged(Rule);
            }
        }
    }
}

public sealed class BreakHistoryRowViewModel
{
    public string TimeText { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string ActionText { get; init; } = string.Empty;
}

public sealed class BreaksViewModel : ObservableObject
{
    private readonly IBreaksRepository _breaksRepository;
    private readonly IWellbeingMonitor _wellbeingMonitor;

    private string _customTitle = string.Empty;
    private string _customMessage = "Step away briefly and reset your posture.";
    private int _customIntervalMinutes = 40;
    private bool _hasHistory;
    private bool _isLoading = true;
    private bool _hasLoadedOnce;
    private bool _hasError;
    private string _errorMessage = string.Empty;

    public BreaksViewModel(
        IBreaksRepository breaksRepository,
        IWellbeingMonitor wellbeingMonitor)
    {
        _breaksRepository = breaksRepository;
        _wellbeingMonitor = wellbeingMonitor;

        AddCustomRuleCommand = new AsyncRelayCommand(AddCustomRuleAsync);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
    }

    public ObservableCollection<BreakRuleRowViewModel> Rules { get; } = [];
    public ObservableCollection<BreakHistoryRowViewModel> History { get; } = [];

    public AsyncRelayCommand AddCustomRuleCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }

    public string CustomTitle { get => _customTitle; set => SetProperty(ref _customTitle, value); }
    public string CustomMessage { get => _customMessage; set => SetProperty(ref _customMessage, value); }
    public int CustomIntervalMinutes { get => _customIntervalMinutes; set => SetProperty(ref _customIntervalMinutes, Math.Clamp(value, 5, 480)); }
    public bool HasHistory { get => _hasHistory; private set => SetProperty(ref _hasHistory, value); }
    public bool IsLoading { get => _isLoading; private set => SetProperty(ref _isLoading, value); }
    public bool HasError { get => _hasError; private set => SetProperty(ref _hasError, value); }
    public string ErrorMessage { get => _errorMessage; private set => SetProperty(ref _errorMessage, value); }

    public async Task RefreshAsync()
    {
        if (!_hasLoadedOnce)
            IsLoading = true;

        try
        {
            HasError = false;
            ErrorMessage = string.Empty;

            var rules = await _breaksRepository.GetAllBreakRulesAsync();
            var remaining = _wellbeingMonitor.GetBreakSecondsRemainingSnapshot();

            Rules.Clear();
            foreach (var rule in rules)
            {
                var remSec = remaining.GetValueOrDefault(rule.Id, rule.IntervalMinutes * 60);
                Rules.Add(new BreakRuleRowViewModel(
                    rule,
                    remSec,
                    UpdateRuleAsync,
                    TriggerBreakAsync,
                    DeleteRuleAsync));
            }

            var history = await _breaksRepository.GetRecentBreakHistoryAsync(25);
            History.Clear();
            foreach (var h in history)
            {
                History.Add(new BreakHistoryRowViewModel
                {
                    TimeText = h.TriggeredUtc.ToLocalTime().ToString("MMM d, HH:mm"),
                    Title = h.Title,
                    ActionText = h.ActionTaken.ToString()
                });
            }
            HasHistory = History.Count > 0;
            _hasLoadedOnce = true;
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Breaks", "Refresh", "Failed loading break reminders.", ex);
            HasError = true;
            ErrorMessage = "Unable to load break reminders. Please try again.";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task AddCustomRuleAsync()
    {
        if (string.IsNullOrWhiteSpace(CustomTitle))
            return;

        try
        {
            await _breaksRepository.UpsertBreakRuleAsync(new BreakRule
            {
                Kind = BreakKind.Custom,
                Title = CustomTitle.Trim(),
                Message = string.IsNullOrWhiteSpace(CustomMessage) ? "Take a quick mindful break." : CustomMessage.Trim(),
                IntervalMinutes = CustomIntervalMinutes,
                BreakDurationSeconds = 60,
                IsEnabled = true
            });

            CustomTitle = string.Empty;
            await _wellbeingMonitor.ReloadRulesAsync();
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Breaks", "AddRule", "Failed adding custom break reminder.", ex);
            HasError = true;
            ErrorMessage = "Could not save break reminder. Please try again.";
        }
    }

    private async Task UpdateRuleAsync(BreakRule rule)
    {
        try
        {
            await _breaksRepository.UpsertBreakRuleAsync(rule);
            await _wellbeingMonitor.ReloadRulesAsync();
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Breaks", "UpdateRule", "Failed updating break reminder.", ex);
            HasError = true;
            ErrorMessage = "Could not update break reminder setting.";
        }
    }

    private async Task TriggerBreakAsync(long ruleId)
    {
        try
        {
            await _wellbeingMonitor.TriggerManualBreakAsync(ruleId);
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Breaks", "TriggerBreak", "Failed triggering manual break.", ex);
        }
    }

    private async Task DeleteRuleAsync(long ruleId)
    {
        try
        {
            await _breaksRepository.DeleteBreakRuleAsync(ruleId);
            await _wellbeingMonitor.ReloadRulesAsync();
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Breaks", "DeleteRule", "Failed deleting break reminder.", ex);
            HasError = true;
            ErrorMessage = "Could not delete break reminder.";
        }
    }
}
