using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;

namespace MindTrack.App.ViewModels;

public sealed class WebsiteRowViewModel : ObservableObject
{
    private AppCategory _category;
    private bool _isExcluded;
    private readonly Func<long, AppCategory, Task> _onCategoryChanged;
    private readonly Func<long, bool, Task> _onExclusionChanged;

    public WebsiteRowViewModel(
        WebsiteRecord record,
        long todaySeconds,
        long weekSeconds,
        int todayVisits,
        int weekVisits,
        Func<long, AppCategory, Task> onCategoryChanged,
        Func<long, bool, Task> onExclusionChanged)
    {
        WebsiteId = record.Id;
        Domain = record.Domain;
        TodaySeconds = todaySeconds;
        WeekSeconds = weekSeconds;
        TodayVisits = todayVisits;
        WeekVisits = weekVisits;
        _category = record.Category;
        _isExcluded = record.IsExcluded;
        _onCategoryChanged = onCategoryChanged;
        _onExclusionChanged = onExclusionChanged;
    }

    public long WebsiteId { get; }
    public string Domain { get; }
    public string Initial => string.IsNullOrWhiteSpace(Domain) ? "?" : Domain[..1].ToUpperInvariant();
    public long TodaySeconds { get; }
    public long WeekSeconds { get; }
    public int TodayVisits { get; }
    public int WeekVisits { get; }

    public string TodayText => DurationFormatter.FormatCompact(TodaySeconds);
    public string WeekText => DurationFormatter.FormatCompact(WeekSeconds);

    public AppCategory Category
    {
        get => _category;
        set
        {
            if (SetProperty(ref _category, value))
                _ = _onCategoryChanged(WebsiteId, value);
        }
    }

    public bool IsExcluded
    {
        get => _isExcluded;
        set
        {
            if (SetProperty(ref _isExcluded, value))
                _ = _onExclusionChanged(WebsiteId, value);
        }
    }
}

public sealed class WebsitesViewModel : ObservableObject, IDisposable
{
    private readonly IWebsiteRepository _websiteRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly IBrowserBridgeService _browserBridge;
    private readonly EventHandler<BrowserBridgeStatus> _statusHandler;

    private readonly List<WebsiteRowViewModel> _allSites = [];
    private string _searchText = string.Empty;
    private string _selectedCategoryFilter = "All";
    private bool _websiteTrackingEnabled;
    private bool _isConnected;
    private bool _isNativeRegistered;
    private bool _showSetupGuide = true;
    private string _connectionBadgeText = "Extension Not Connected";
    private string _customExtensionId = string.Empty;
    private string _setupMessage = string.Empty;
    private string _todayBrowsingText = "0m";
    private string _weekBrowsingText = "0m";
    private string _todayVisitsText = "0";
    private bool _hasWebsites;
    private bool _isLoading;

    public WebsitesViewModel(
        IWebsiteRepository websiteRepository,
        ISettingsRepository settingsRepository,
        IBrowserBridgeService browserBridge)
    {
        _websiteRepository = websiteRepository;
        _settingsRepository = settingsRepository;
        _browserBridge = browserBridge;

        RegisterBridgeCommand = new AsyncRelayCommand(RegisterBridgeAsync);
        OpenExtensionFolderCommand = new RelayCommand(OpenExtensionFolder);
        ToggleSetupGuideCommand = new RelayCommand(() => ShowSetupGuide = !ShowSetupGuide);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);

        _statusHandler = (_, status) =>
            Application.Current?.Dispatcher.BeginInvoke(() => ApplyBridgeStatus(status));
        _browserBridge.StatusChanged += _statusHandler;

        ApplyBridgeStatus(_browserBridge.CurrentStatus);
    }

    public ObservableCollection<WebsiteRowViewModel> FilteredWebsites { get; } = [];
    public IReadOnlyList<AppCategory> AvailableCategories { get; } = Enum.GetValues<AppCategory>();
    public IReadOnlyList<string> CategoryFilters { get; } =
    [
        "All",
        "Productive",
        "Entertainment",
        "Social",
        "Gaming",
        "Education",
        "Communication",
        "Neutral"
    ];

    public AsyncRelayCommand RegisterBridgeCommand { get; }
    public RelayCommand OpenExtensionFolderCommand { get; }
    public RelayCommand ToggleSetupGuideCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }

    public string ExtensionDirectory => _browserBridge.CurrentStatus.ExtensionDirectory;

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
                ApplyFilters();
        }
    }

    public string SelectedCategoryFilter
    {
        get => _selectedCategoryFilter;
        set
        {
            if (SetProperty(ref _selectedCategoryFilter, value))
                ApplyFilters();
        }
    }

    public bool WebsiteTrackingEnabled
    {
        get => _websiteTrackingEnabled;
        set
        {
            if (SetProperty(ref _websiteTrackingEnabled, value) && !_isLoading)
                _ = SaveWebsiteTrackingSettingAsync(value);
        }
    }

    public bool IsConnected { get => _isConnected; private set => SetProperty(ref _isConnected, value); }
    public bool IsNativeRegistered { get => _isNativeRegistered; private set => SetProperty(ref _isNativeRegistered, value); }
    public bool ShowSetupGuide { get => _showSetupGuide; set => SetProperty(ref _showSetupGuide, value); }
    public string ConnectionBadgeText { get => _connectionBadgeText; private set => SetProperty(ref _connectionBadgeText, value); }
    public string CustomExtensionId { get => _customExtensionId; set => SetProperty(ref _customExtensionId, value); }
    public string SetupMessage { get => _setupMessage; private set => SetProperty(ref _setupMessage, value); }
    public string TodayBrowsingText { get => _todayBrowsingText; private set => SetProperty(ref _todayBrowsingText, value); }
    public string WeekBrowsingText { get => _weekBrowsingText; private set => SetProperty(ref _weekBrowsingText, value); }
    public string TodayVisitsText { get => _todayVisitsText; private set => SetProperty(ref _todayVisitsText, value); }
    public bool HasWebsites { get => _hasWebsites; private set => SetProperty(ref _hasWebsites, value); }

    public async Task RefreshAsync()
    {
        _isLoading = true;
        try
        {
            var settings = await _settingsRepository.GetSettingsAsync();
            _websiteTrackingEnabled = settings.WebsiteTrackingEnabled;
            OnPropertyChanged(nameof(WebsiteTrackingEnabled));
        }
        finally
        {
            _isLoading = false;
        }

        ApplyBridgeStatus(_browserBridge.CurrentStatus);

        var today = DateOnly.FromDateTime(DateTime.Now);
        var weekStart = today.AddDays(-6);

        var allSites = await _websiteRepository.GetAllWebsitesAsync();
        var todayRows = await _websiteRepository.GetDailyWebsiteUsageAsync(today);
        var weekRows = await _websiteRepository.GetWebsiteUsageRangeAsync(weekStart, today);

        var todayMap = todayRows.ToDictionary(r => r.WebsiteId);
        var weekMap = weekRows.GroupBy(r => r.WebsiteId).ToDictionary(
            g => g.Key,
            g => new { Seconds = g.Sum(x => x.TotalActiveSeconds), Visits = g.Sum(x => x.VisitCount) });

        TodayBrowsingText = DurationFormatter.FormatCompact(todayRows.Sum(r => r.TotalActiveSeconds));
        WeekBrowsingText = DurationFormatter.FormatCompact(weekRows.Sum(r => r.TotalActiveSeconds));
        TodayVisitsText = todayRows.Sum(r => r.VisitCount).ToString();

        _allSites.Clear();
        foreach (var site in allSites)
        {
            todayMap.TryGetValue(site.Id, out var t);
            weekMap.TryGetValue(site.Id, out var w);

            _allSites.Add(new WebsiteRowViewModel(
                site,
                t?.TotalActiveSeconds ?? 0,
                w?.Seconds ?? 0,
                t?.VisitCount ?? 0,
                w?.Visits ?? 0,
                UpdateCategoryAsync,
                UpdateExclusionAsync));
        }

        _allSites.Sort((a, b) =>
        {
            var cmp = b.TodaySeconds.CompareTo(a.TodaySeconds);
            return cmp != 0 ? cmp : b.WeekSeconds.CompareTo(a.WeekSeconds);
        });

        ApplyFilters();
    }

    private void ApplyFilters()
    {
        var query = SearchText.Trim();
        var catFilter = SelectedCategoryFilter;

        FilteredWebsites.Clear();
        foreach (var item in _allSites)
        {
            if (!string.IsNullOrEmpty(query) &&
                !item.Domain.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!string.Equals(catFilter, "All", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(item.Category.ToString(), catFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            FilteredWebsites.Add(item);
        }

        HasWebsites = FilteredWebsites.Count > 0;
    }

    private void ApplyBridgeStatus(BrowserBridgeStatus status)
    {
        IsConnected = status.IsConnected;
        IsNativeRegistered = status.IsNativeHostRegistered;

        if (status.IsConnected)
        {
            var browser = string.IsNullOrWhiteSpace(status.LastBrowserName) ? "Browser" : status.LastBrowserName;
            var dom = string.IsNullOrWhiteSpace(status.LastDomain) ? "Idle" : status.LastDomain;
            ConnectionBadgeText = $"Connected ({browser}) • {dom}";
            ShowSetupGuide = false;
        }
        else if (status.IsNativeHostRegistered)
        {
            ConnectionBadgeText = "Bridge Registered — Load extension in Chrome/Edge";
        }
        else
        {
            ConnectionBadgeText = "Setup Required";
        }
    }

    private async Task RegisterBridgeAsync()
    {
        try
        {
            var ok = _browserBridge.RegisterNativeMessagingHosts(CustomExtensionId);
            if (ok)
            {
                var settings = await _settingsRepository.GetSettingsAsync();
                if (!settings.WebsiteTrackingEnabled)
                {
                    settings.WebsiteTrackingEnabled = true;
                    await _settingsRepository.SaveSettingsAsync(settings);
                    _websiteTrackingEnabled = true;
                    OnPropertyChanged(nameof(WebsiteTrackingEnabled));
                }
                SetupMessage = "Chrome & Edge native messaging host registered and Website Tracking enabled.";
            }
            else
            {
                SetupMessage = "Could not register native messaging host. Check custom Extension ID format (32 characters a-p) and diagnostic logs.";
            }
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Websites", "RegisterBridge", "Failed registering browser bridge.", ex);
            SetupMessage = "Registration failed. Check diagnostic logs.";
        }
    }

    private void OpenExtensionFolder()
    {
        var dir = _browserBridge.CurrentStatus.ExtensionDirectory;
        if (Directory.Exists(dir))
        {
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
    }

    private async Task SaveWebsiteTrackingSettingAsync(bool enabled)
    {
        try
        {
            var settings = await _settingsRepository.GetSettingsAsync();
            settings.WebsiteTrackingEnabled = enabled;
            await _settingsRepository.SaveSettingsAsync(settings);
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Websites", "SaveSetting", "Failed saving WebsiteTrackingEnabled setting.", ex);
        }
    }

    private async Task UpdateCategoryAsync(long websiteId, AppCategory category)
    {
        try
        {
            await _websiteRepository.UpdateWebsiteCategoryAsync(websiteId, category, userAssigned: true);
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Websites", "UpdateCategory", "Failed updating website category.", ex);
        }
    }

    private async Task UpdateExclusionAsync(long websiteId, bool isExcluded)
    {
        try
        {
            await _websiteRepository.UpdateWebsiteExclusionAsync(websiteId, isExcluded);
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Websites", "UpdateExclusion", "Failed updating website exclusion.", ex);
        }
    }

    public void Dispose()
    {
        _browserBridge.StatusChanged -= _statusHandler;
    }
}
