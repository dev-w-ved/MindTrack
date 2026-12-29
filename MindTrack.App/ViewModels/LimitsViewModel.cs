using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using MindTrack.App.Services;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;

namespace MindTrack.App.ViewModels;

public sealed class LimitRowViewModel : ObservableObject
{
    private readonly Func<UsageLimitRule, Task> _onToggled;
    private readonly Func<UsageLimitRule, int, Task> _onEdited;
    private readonly Func<long, Task> _onExtraTime;
    private readonly Func<long, Task> _onDelete;
    private bool _isEnabled;
    private bool _isEditing;
    private int _editMinutes;

    public LimitRowViewModel(
        UsageLimitStatus status,
        ImageSource? icon,
        Func<UsageLimitRule, Task> onToggled,
        Func<UsageLimitRule, int, Task> onEdited,
        Func<long, Task> onExtraTime,
        Func<long, Task> onDelete)
    {
        Rule = status.Rule;
        _isEnabled = status.Rule.IsEnabled;
        _editMinutes = status.Rule.DailyLimitMinutes;
        _onToggled = onToggled;
        _onEdited = onEdited;
        _onExtraTime = onExtraTime;
        _onDelete = onDelete;
        Icon = icon;

        UsedText = DurationFormatter.FormatCompact(status.UsedSecondsToday);
        LimitText = DurationFormatter.FormatCompact(status.Rule.EffectiveLimitMinutes * 60L);
        PercentValue = Math.Clamp(status.UsageRatio * 100.0, 0, 100);
        PercentText = $"{Math.Round(status.UsageRatio * 100.0):0}%";
        WarningState = status.WarningState;

        var brushKey = status.WarningState switch
        {
            LimitWarningState.Reached100 => "DangerBrush",
            LimitWarningState.Warn90 => "WarningBrush",
            LimitWarningState.Warn75 => "WarningBrush",
            _ => "SecondaryAccentBrush"
        };
        ProgressBrush = Application.Current?.TryFindResource(brushKey) as Brush ?? Brushes.MediumAquamarine;

        BeginEditCommand = new RelayCommand(() =>
        {
            EditMinutes = Rule.DailyLimitMinutes;
            IsEditing = true;
        });
        CancelEditCommand = new RelayCommand(() => IsEditing = false);
        SaveEditCommand = new AsyncRelayCommand(async () =>
        {
            IsEditing = false;
            await _onEdited(Rule, EditMinutes);
        });
        GrantExtraTimeCommand = new AsyncRelayCommand(() => _onExtraTime(Rule.Id));
        DeleteCommand = new AsyncRelayCommand(() => _onDelete(Rule.Id));
    }

    public UsageLimitRule Rule { get; }
    public ImageSource? Icon { get; }
    public string Initial => string.IsNullOrWhiteSpace(Rule.DisplayName) ? "?" : Rule.DisplayName[..1].ToUpperInvariant();
    public string DisplayName => Rule.DisplayName;
    public string TargetBadge => Rule.TargetType == LimitTargetType.Application
        ? Rule.TargetKey
        : $"{Rule.TargetKey} • Website";
    public bool IsApplicationLimit => Rule.TargetType == LimitTargetType.Application;
    public string UsedText { get; }
    public string LimitText { get; }
    public string ExtraText => Rule.ExtraMinutesToday > 0 ? $"+{Rule.ExtraMinutesToday}m added today" : string.Empty;
    public double PercentValue { get; }
    public string PercentText { get; }
    public LimitWarningState WarningState { get; }
    public string StatusLabel => WarningState switch
    {
        LimitWarningState.Reached100 => "Exceeded",
        LimitWarningState.Warn90 => "Critical (90%+)",
        LimitWarningState.Warn75 => "Approaching",
        _ => "Healthy"
    };
    public Brush ProgressBrush { get; }

    public RelayCommand BeginEditCommand { get; }
    public RelayCommand CancelEditCommand { get; }
    public AsyncRelayCommand SaveEditCommand { get; }
    public AsyncRelayCommand GrantExtraTimeCommand { get; }
    public AsyncRelayCommand DeleteCommand { get; }

    public bool IsEditing { get => _isEditing; private set => SetProperty(ref _isEditing, value); }
    public int EditMinutes { get => _editMinutes; set => SetProperty(ref _editMinutes, Math.Clamp(value, 5, 1440)); }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (SetProperty(ref _isEnabled, value))
            {
                Rule.IsEnabled = value;
                _ = _onToggled(Rule);
            }
        }
    }
}

public sealed class LimitsViewModel : ObservableObject, IDisposable
{
    private readonly ILimitsRepository _limitsRepository;
    private readonly IUsageRepository _usageRepository;
    private readonly IWellbeingMonitor _wellbeingMonitor;
    private readonly AppIconService _iconService;
    private readonly EventHandler<UsageLimitStatus> _limitAlertHandler;

    private AppRecord? _selectedAppOption;
    private string _websiteDomainInput = string.Empty;
    private int _limitMinutesInput = 60;
    private bool _isWebsiteMode;
    private bool _hasLimits;
    private bool _isLoading = true;
    private bool _hasLoadedOnce;
    private bool _hasError;
    private string _errorMessage = string.Empty;
    private string _statusMessage = string.Empty;
    private bool _disposed;

    public LimitsViewModel(
        ILimitsRepository limitsRepository,
        IUsageRepository usageRepository,
        IWellbeingMonitor wellbeingMonitor,
        AppIconService iconService)
    {
        _limitsRepository = limitsRepository;
        _usageRepository = usageRepository;
        _wellbeingMonitor = wellbeingMonitor;
        _iconService = iconService;

        AddLimitCommand = new AsyncRelayCommand(AddLimitAsync);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);

        _limitAlertHandler = (_, _) =>
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (_disposed)
                    return;
                _ = RefreshAsync();
            });
        _wellbeingMonitor.LimitAlertTriggered += _limitAlertHandler;
    }

    public ObservableCollection<AppRecord> AvailableApps { get; } = [];
    public ObservableCollection<LimitRowViewModel> Limits { get; } = [];

    public AsyncRelayCommand AddLimitCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }

    public AppRecord? SelectedAppOption { get => _selectedAppOption; set => SetProperty(ref _selectedAppOption, value); }
    public string WebsiteDomainInput { get => _websiteDomainInput; set => SetProperty(ref _websiteDomainInput, value); }
    public int LimitMinutesInput { get => _limitMinutesInput; set => SetProperty(ref _limitMinutesInput, Math.Clamp(value, 5, 1440)); }
    public bool IsWebsiteMode
    {
        get => _isWebsiteMode;
        set
        {
            if (SetProperty(ref _isWebsiteMode, value))
                OnPropertyChanged(nameof(IsAppMode));
        }
    }
    public bool IsAppMode => !IsWebsiteMode;
    public bool HasLimits { get => _hasLimits; private set => SetProperty(ref _hasLimits, value); }
    public bool IsLoading { get => _isLoading; private set => SetProperty(ref _isLoading, value); }
    public bool HasError { get => _hasError; private set => SetProperty(ref _hasError, value); }
    public string ErrorMessage { get => _errorMessage; private set => SetProperty(ref _errorMessage, value); }
    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }

    public async Task RefreshAsync()
    {
        if (!_hasLoadedOnce)
            IsLoading = true;

        try
        {
            HasError = false;
            ErrorMessage = string.Empty;

            var apps = await _usageRepository.GetAllApplicationsAsync();
            var prevAppId = SelectedAppOption?.Id;
            AvailableApps.Clear();
            foreach (var app in apps.OrderBy(a => a.DisplayName))
            {
                AvailableApps.Add(app);
            }
            SelectedAppOption = AvailableApps.FirstOrDefault(a => a.Id == prevAppId) ?? AvailableApps.FirstOrDefault();

            var appPathMap = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var app in apps)
            {
                var idKey = app.EffectiveIdentityKey;
                if (!appPathMap.ContainsKey(idKey) || (!string.IsNullOrWhiteSpace(app.ExecutablePath) && string.IsNullOrWhiteSpace(appPathMap[idKey])))
                {
                    appPathMap[idKey] = app.ExecutablePath;
                }

                if (!appPathMap.ContainsKey(app.ExecutableName) || (!string.IsNullOrWhiteSpace(app.ExecutablePath) && string.IsNullOrWhiteSpace(appPathMap[app.ExecutableName])))
                {
                    appPathMap[app.ExecutableName] = app.ExecutablePath;
                }
            }
            var statuses = await _wellbeingMonitor.GetCurrentLimitStatusesAsync();

            Limits.Clear();
            foreach (var status in statuses)
            {
                string? path = null;
                if (status.Rule.TargetType == LimitTargetType.Application)
                    appPathMap.TryGetValue(status.Rule.TargetKey, out path);

                Limits.Add(new LimitRowViewModel(
                    status,
                    _iconService.GetIcon(path),
                    ToggleLimitAsync,
                    EditLimitAsync,
                    GrantExtraTimeAsync,
                    DeleteLimitAsync));
            }

            HasLimits = Limits.Count > 0;
            _hasLoadedOnce = true;
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Limits", "Refresh", "Failed loading usage limits.", ex);
            HasError = true;
            ErrorMessage = "Unable to load usage limits. Please try again.";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task AddLimitAsync()
    {
        UsageLimitRule rule;
        if (IsWebsiteMode)
        {
            var domain = WebsiteCategorizer.NormalizeDomain(WebsiteDomainInput);

            if (string.IsNullOrWhiteSpace(domain))
            {
                StatusMessage = "Enter a valid website domain (e.g. youtube.com).";
                return;
            }

            rule = new UsageLimitRule
            {
                TargetType = LimitTargetType.Website,
                TargetKey = domain,
                DisplayName = domain,
                DailyLimitMinutes = LimitMinutesInput,
                IsEnabled = true
            };
            WebsiteDomainInput = string.Empty;
        }
        else
        {
            if (SelectedAppOption is null)
            {
                StatusMessage = "No tracked applications available yet.";
                return;
            }

            rule = new UsageLimitRule
            {
                TargetType = LimitTargetType.Application,
                TargetKey = SelectedAppOption.ExecutableName,
                DisplayName = SelectedAppOption.DisplayName,
                DailyLimitMinutes = LimitMinutesInput,
                IsEnabled = true
            };
        }

        try
        {
            await _limitsRepository.UpsertLimitAsync(rule);
            await _wellbeingMonitor.ReloadRulesAsync();
            StatusMessage = $"Saved {LimitMinutesInput}m daily limit for {rule.DisplayName}.";
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Limits", "AddLimit", "Failed adding daily usage limit.", ex);
            StatusMessage = "Could not save daily usage limit. Check diagnostic logs.";
        }
    }

    private async Task ToggleLimitAsync(UsageLimitRule rule)
    {
        try
        {
            await _limitsRepository.UpsertLimitAsync(rule);
            await _wellbeingMonitor.ReloadRulesAsync();
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Limits", "ToggleLimit", "Failed toggling usage limit.", ex);
            StatusMessage = "Could not update usage limit toggle.";
        }
    }

    private async Task EditLimitAsync(UsageLimitRule rule, int newMinutes)
    {
        try
        {
            rule.DailyLimitMinutes = Math.Clamp(newMinutes, 5, 1440);
            await _limitsRepository.UpsertLimitAsync(rule);
            await _wellbeingMonitor.ReloadRulesAsync();
            StatusMessage = $"Updated daily limit for {rule.DisplayName} to {rule.DailyLimitMinutes}m.";
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Limits", "EditLimit", "Failed updating daily usage limit.", ex);
            StatusMessage = "Could not update usage limit.";
        }
    }

    private async Task GrantExtraTimeAsync(long limitId)
    {
        try
        {
            await _wellbeingMonitor.GrantExtraTimeAsync(limitId, 15);
            StatusMessage = "Granted +15 minutes extra budget for today.";
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Limits", "GrantExtraTime", "Failed granting extra limit time.", ex);
            StatusMessage = "Could not grant extra time for this limit.";
        }
    }

    private async Task DeleteLimitAsync(long limitId)
    {
        try
        {
            await _limitsRepository.DeleteLimitAsync(limitId);
            await _wellbeingMonitor.ReloadRulesAsync();
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Limits", "DeleteLimit", "Failed deleting usage limit.", ex);
            StatusMessage = "Could not delete usage limit.";
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _wellbeingMonitor.LimitAlertTriggered -= _limitAlertHandler;
    }
}
