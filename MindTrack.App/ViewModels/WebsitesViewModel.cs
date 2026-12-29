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
        bool isTopWebsite,
        double distributionPercent,
        Func<long, AppCategory, Task> onCategoryChanged,
        Func<long, bool, Task> onExclusionChanged)
    {
        WebsiteId = record.Id;
        Domain = record.Domain;
        TodaySeconds = todaySeconds;
        WeekSeconds = weekSeconds;
        TodayVisits = todayVisits;
        WeekVisits = weekVisits;
        IsTopWebsite = isTopWebsite;
        DistributionPercent = Math.Clamp(distributionPercent, 0.0, 100.0);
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
    public bool IsTopWebsite { get; }
    public double DistributionPercent { get; }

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
    private readonly ISettingsService _settingsService;
    private readonly IBrowserBridgeService _browserBridge;
    private readonly EventHandler<BrowserBridgeStatus> _statusHandler;
    private readonly EventHandler<UserSettings> _settingsChangedHandler;

    private readonly List<WebsiteRowViewModel> _allSites = [];
    private string _searchText = string.Empty;
    private string _selectedCategoryFilter = "All";
    private bool _websiteTrackingEnabled;
    private bool _isConnected;
    private bool _showSetupGuide = true;
    private string _connectionBadgeText = "Experimental Setup Required";
    private string _customExtensionId = string.Empty;
    private string _setupMessage = string.Empty;
    private string _todayBrowsingText = "0m";
    private string _weekBrowsingText = "0m";
    private string _todayVisitsText = "0";
    private bool _hasWebsites;
    private bool _isLoading;
    private bool _isPageLoading = true;
    private bool _hasLoadedOnce;
    private bool _hasError;
    private string _errorMessage = string.Empty;
    private string _sortColumn = "Today";
    private bool _sortDescending = true;
    private bool _disposed;

    public WebsitesViewModel(
        IWebsiteRepository websiteRepository,
        ISettingsService settingsService,
        IBrowserBridgeService browserBridge)
    {
        _websiteRepository = websiteRepository;
        _settingsService = settingsService;
        _browserBridge = browserBridge;

        RegisterBridgeCommand = new AsyncRelayCommand(RegisterBridgeAsync);
        OpenExtensionFolderCommand = new RelayCommand(OpenExtensionFolder);
        ToggleSetupGuideCommand = new RelayCommand(() => ShowSetupGuide = !ShowSetupGuide);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        SortCommand = new RelayCommand(param => SortBy(param as string ?? "Today"));

        _statusHandler = (_, status) =>
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (_disposed)
                    return;
                ApplyBridgeStatus(status);
            });
        _settingsChangedHandler = (_, updated) =>
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (_disposed)
                    return;
                _isLoading = true;
                try
                {
                    if (_websiteTrackingEnabled != updated.WebsiteTrackingEnabled)
                    {
                        _websiteTrackingEnabled = updated.WebsiteTrackingEnabled;
                        OnPropertyChanged(nameof(WebsiteTrackingEnabled));
                    }
                }
                finally
                {
                    _isLoading = false;
                }
            });
        _browserBridge.StatusChanged += _statusHandler;
        _settingsService.SettingsChanged += _settingsChangedHandler;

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
    public RelayCommand SortCommand { get; }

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
    public bool ShowSetupGuide { get => _showSetupGuide; set => SetProperty(ref _showSetupGuide, value); }
    public string ConnectionBadgeText { get => _connectionBadgeText; private set => SetProperty(ref _connectionBadgeText, value); }
    public string CustomExtensionId { get => _customExtensionId; set => SetProperty(ref _customExtensionId, value); }
    public string SetupMessage { get => _setupMessage; private set => SetProperty(ref _setupMessage, value); }
    public string TodayBrowsingText { get => _todayBrowsingText; private set => SetProperty(ref _todayBrowsingText, value); }
    public string WeekBrowsingText { get => _weekBrowsingText; private set => SetProperty(ref _weekBrowsingText, value); }
    public string TodayVisitsText { get => _todayVisitsText; private set => SetProperty(ref _todayVisitsText, value); }
    public bool HasWebsites { get => _hasWebsites; private set => SetProperty(ref _hasWebsites, value); }
    public bool IsPageLoading { get => _isPageLoading; private set => SetProperty(ref _isPageLoading, value); }
    public bool HasError { get => _hasError; private set => SetProperty(ref _hasError, value); }
    public string ErrorMessage { get => _errorMessage; private set => SetProperty(ref _errorMessage, value); }

    public async Task RefreshAsync()
    {
        if (!_hasLoadedOnce)
            IsPageLoading = true;

        _isLoading = true;
        try
        {
            HasError = false;
            ErrorMessage = string.Empty;
            var settings = await _settingsService.GetCurrentAsync();
            _websiteTrackingEnabled = settings.WebsiteTrackingEnabled;
            OnPropertyChanged(nameof(WebsiteTrackingEnabled));
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Websites", "RefreshSettings", "Failed reading website settings.", ex);
        }
        finally
        {
            _isLoading = false;
        }

        try
        {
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

            var maxWeekSeconds = weekMap.Values.Select(v => v.Seconds).DefaultIfEmpty(0).Max();
            var topSiteId = weekMap.OrderByDescending(kv => kv.Value.Seconds).FirstOrDefault().Key;

            _allSites.Clear();
            foreach (var site in allSites)
            {
                todayMap.TryGetValue(site.Id, out var t);
                weekMap.TryGetValue(site.Id, out var w);
                var weekSecs = w?.Seconds ?? 0;
                var isTop = maxWeekSeconds > 0 && site.Id == topSiteId && !site.IsExcluded;
                var distPct = maxWeekSeconds > 0 ? (double)weekSecs / maxWeekSeconds * 100.0 : 0.0;

                _allSites.Add(new WebsiteRowViewModel(
                    site,
                    t?.TotalActiveSeconds ?? 0,
                    weekSecs,
                    t?.VisitCount ?? 0,
                    w?.Visits ?? 0,
                    isTop,
                    distPct,
                    UpdateCategoryAsync,
                    UpdateExclusionAsync));
            }

            ApplyFilters();
            _hasLoadedOnce = true;
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Websites", "Refresh", "Failed loading website usage.", ex);
            HasError = true;
            ErrorMessage = "Unable to load website usage. Please try again.";
        }
        finally
        {
            IsPageLoading = false;
        }
    }

    private void SortBy(string column)
    {
        if (string.Equals(_sortColumn, column, StringComparison.OrdinalIgnoreCase))
            _sortDescending = !_sortDescending;
        else
        {
            _sortColumn = column;
            _sortDescending = !string.Equals(column, "Domain", StringComparison.OrdinalIgnoreCase);
        }
        ApplyFilters();
    }

    private void ApplyFilters()
    {
        var query = SearchText.Trim();
        var catFilter = SelectedCategoryFilter;

        var matched = _allSites.Where(item =>
        {
            if (!string.IsNullOrEmpty(query) &&
                !item.Domain.Contains(query, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!string.Equals(catFilter, "All", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(item.Category.ToString(), catFilter, StringComparison.OrdinalIgnoreCase))
                return false;

            return true;
        });

        IEnumerable<WebsiteRowViewModel> ordered = (_sortColumn, _sortDescending) switch
        {
            ("Domain", false) => matched.OrderBy(x => x.Domain, StringComparer.OrdinalIgnoreCase),
            ("Domain", true) => matched.OrderByDescending(x => x.Domain, StringComparer.OrdinalIgnoreCase),
            ("Week", false) => matched.OrderBy(x => x.WeekSeconds),
            ("Week", true) => matched.OrderByDescending(x => x.WeekSeconds),
            ("Visits", false) => matched.OrderBy(x => x.TodayVisits),
            ("Visits", true) => matched.OrderByDescending(x => x.TodayVisits),
            ("Today", false) => matched.OrderBy(x => x.TodaySeconds),
            _ => matched.OrderByDescending(x => x.TodaySeconds).ThenByDescending(x => x.WeekSeconds)
        };

        FilteredWebsites.Clear();
        foreach (var item in ordered)
            FilteredWebsites.Add(item);

        HasWebsites = FilteredWebsites.Count > 0;
    }

    private void ApplyBridgeStatus(BrowserBridgeStatus status)
    {
        IsConnected = status.IsConnected;

        if (status.IsConnected)
        {
            var browser = string.IsNullOrWhiteSpace(status.LastBrowserName) ? "Browser" : status.LastBrowserName;
            var dom = string.IsNullOrWhiteSpace(status.LastDomain) ? "Idle" : status.LastDomain;
            var heartbeat = status.LastHeartbeatUtc.HasValue
                ? $" • Heartbeat {status.LastHeartbeatUtc.Value.ToLocalTime():HH:mm:ss}"
                : string.Empty;
            ConnectionBadgeText = $"Connected ({browser}) • {dom}{heartbeat}";
            ShowSetupGuide = false;
        }
        else if (status.IsNativeHostRegistered)
        {
            ConnectionBadgeText = "Bridge Registered (Experimental) — Load extension in Chrome/Edge";
        }
        else
        {
            ConnectionBadgeText = "Experimental Setup Required";
        }
    }

    private async Task RegisterBridgeAsync()
    {
        try
        {
            var ok = _browserBridge.RegisterNativeMessagingHosts(CustomExtensionId);
            if (ok)
            {
                var updated = await _settingsService.UpdateAsync(s => s.WebsiteTrackingEnabled = true);
                _isLoading = true;
                try
                {
                    _websiteTrackingEnabled = updated.WebsiteTrackingEnabled;
                    OnPropertyChanged(nameof(WebsiteTrackingEnabled));
                }
                finally
                {
                    _isLoading = false;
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
        if (!Directory.Exists(dir))
        {
            SetupMessage = "Browser extension folder could not be located next to application.";
            return;
        }

        try
        {
            using var proc = Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Websites", "OpenExtensionFolder", "Failed opening browser extension folder.", ex);
            SetupMessage = $"Extension folder: {dir}";
        }
    }

    private async Task SaveWebsiteTrackingSettingAsync(bool enabled)
    {
        try
        {
            await _settingsService.UpdateAsync(s => s.WebsiteTrackingEnabled = enabled);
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
        _disposed = true;
        _browserBridge.StatusChanged -= _statusHandler;
        _settingsService.SettingsChanged -= _settingsChangedHandler;
    }
}
