using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using MindTrack.App.Services;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;
using MindTrack.Data.Database;

namespace MindTrack.App.ViewModels;

public sealed record IdleThresholdOption(string Label, int Seconds);
public sealed record RetentionOption(string Label, int Days);

public sealed class SettingsViewModel : ObservableObject
{
    private readonly ISettingsRepository _settingsRepository;
    private readonly IUsageRepository _usageRepository;
    private readonly IUsageTracker _tracker;
    private readonly IStartupManager _startupManager;
    private readonly ThemeService _themeService;
    private readonly DatabaseOptions _databaseOptions;

    private UserSettings _current = new();
    private bool _isLoading;
    private bool _confirmDeletePending;
    private string _statusMessage = string.Empty;
    private string _databaseSizeText = "0 KB";

    public SettingsViewModel(
        ISettingsRepository settingsRepository,
        IUsageRepository usageRepository,
        IUsageTracker tracker,
        IStartupManager startupManager,
        ThemeService themeService,
        DatabaseOptions databaseOptions)
    {
        _settingsRepository = settingsRepository;
        _usageRepository = usageRepository;
        _tracker = tracker;
        _startupManager = startupManager;
        _themeService = themeService;
        _databaseOptions = databaseOptions;

        BackupNowCommand = new AsyncRelayCommand(BackupNowAsync);
        ExportCsvCommand = new AsyncRelayCommand(ExportTodayCsvAsync);
        OpenDataFolderCommand = new RelayCommand(OpenDataFolder);
        DeleteHistoryCommand = new AsyncRelayCommand(DeleteHistoryAsync);
        ResetSettingsCommand = new AsyncRelayCommand(ResetSettingsAsync);
        OpenLicenseCommand = new RelayCommand(() => OpenRepoDocument("LICENSE"));
        OpenPrivacyCommand = new RelayCommand(() => OpenRepoDocument("PRIVACY.md"));
        OpenChangelogCommand = new RelayCommand(() => OpenRepoDocument("CHANGELOG.md"));
    }

    public IReadOnlyList<IdleThresholdOption> IdleOptions { get; } =
    [
        new("30 seconds", 30),
        new("1 minute", 60),
        new("2 minutes (Recommended)", 120),
        new("5 minutes", 300),
        new("10 minutes", 600)
    ];

    public IReadOnlyList<RetentionOption> RetentionOptions { get; } =
    [
        new("30 days", 30),
        new("90 days", 90),
        new("180 days", 180),
        new("1 year (Recommended)", 365),
        new("Keep indefinitely", 3650)
    ];

    public AsyncRelayCommand BackupNowCommand { get; }
    public AsyncRelayCommand ExportCsvCommand { get; }
    public RelayCommand OpenDataFolderCommand { get; }
    public AsyncRelayCommand DeleteHistoryCommand { get; }
    public AsyncRelayCommand ResetSettingsCommand { get; }
    public RelayCommand OpenLicenseCommand { get; }
    public RelayCommand OpenPrivacyCommand { get; }
    public RelayCommand OpenChangelogCommand { get; }

    public string DatabasePath => _databaseOptions.DatabasePath;
    public string AppVersion => "v0.1.0";

    public string DatabaseSizeText
    {
        get => _databaseSizeText;
        private set => SetProperty(ref _databaseSizeText, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public bool ConfirmDeletePending
    {
        get => _confirmDeletePending;
        private set
        {
            if (SetProperty(ref _confirmDeletePending, value))
                OnPropertyChanged(nameof(DeleteHistoryLabel));
        }
    }

    public string DeleteHistoryLabel => ConfirmDeletePending
        ? "Confirm: Permanently Delete History"
        : "Delete Usage History";

    public bool StartWithWindows
    {
        get => _current.StartWithWindows;
        set
        {
            if (_current.StartWithWindows != value)
            {
                _current.StartWithWindows = value;
                OnPropertyChanged();
                if (!_isLoading)
                {
                    _startupManager.SetStartupEnabled(value);
                    _ = SaveAsync();
                }
            }
        }
    }

    public bool MinimizeToTray
    {
        get => _current.MinimizeToTray;
        set
        {
            if (_current.MinimizeToTray != value)
            {
                _current.MinimizeToTray = value;
                OnPropertyChanged();
                if (!_isLoading) _ = SaveAsync();
            }
        }
    }

    public bool IsDarkTheme
    {
        get => _current.ThemeMode == AppThemeMode.Dark;
        set
        {
            var target = value ? AppThemeMode.Dark : AppThemeMode.Light;
            if (_current.ThemeMode != target)
            {
                _current.ThemeMode = target;
                OnPropertyChanged();
                if (!_isLoading)
                {
                    _themeService.ApplyTheme(target);
                    _ = SaveAsync();
                }
            }
        }
    }

    public bool TrackingEnabled
    {
        get => _current.TrackingEnabled;
        set
        {
            if (_current.TrackingEnabled != value)
            {
                _current.TrackingEnabled = value;
                OnPropertyChanged();
                if (!_isLoading)
                {
                    _ = value ? _tracker.ResumeAsync() : _tracker.PauseAsync();
                }
            }
        }
    }

    public bool WebsiteTrackingEnabled
    {
        get => _current.WebsiteTrackingEnabled;
        set
        {
            if (_current.WebsiteTrackingEnabled != value)
            {
                _current.WebsiteTrackingEnabled = value;
                OnPropertyChanged();
                if (!_isLoading) _ = SaveAsync();
            }
        }
    }

    public IdleThresholdOption SelectedIdleOption
    {
        get => IdleOptions.FirstOrDefault(o => o.Seconds == _current.IdleThresholdSeconds) ?? IdleOptions[2];
        set
        {
            if (value is not null && _current.IdleThresholdSeconds != value.Seconds)
            {
                _current.IdleThresholdSeconds = value.Seconds;
                OnPropertyChanged();
                if (!_isLoading) _ = SaveAsync();
            }
        }
    }

    public int DailyGoalMinutes
    {
        get => _current.DailyGoalMinutes;
        set
        {
            var clamped = Math.Clamp(value, 15, 1440);
            if (_current.DailyGoalMinutes != clamped)
            {
                _current.DailyGoalMinutes = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DailyGoalFormatted));
                if (!_isLoading) _ = SaveAsync();
            }
        }
    }

    public string DailyGoalFormatted => DurationFormatter.FormatCompact(_current.DailyGoalMinutes * 60L);

    public bool AutoBackupEnabled
    {
        get => _current.AutoBackupEnabled;
        set
        {
            if (_current.AutoBackupEnabled != value)
            {
                _current.AutoBackupEnabled = value;
                OnPropertyChanged();
                if (!_isLoading) _ = SaveAsync();
            }
        }
    }

    public RetentionOption SelectedRetentionOption
    {
        get => RetentionOptions.FirstOrDefault(o => o.Days == _current.DataRetentionDays) ?? RetentionOptions[3];
        set
        {
            if (value is not null && _current.DataRetentionDays != value.Days)
            {
                _current.DataRetentionDays = value.Days;
                OnPropertyChanged();
                if (!_isLoading) _ = SaveAsync();
            }
        }
    }

    public bool ShowBreakReminders
    {
        get => _current.ShowBreakReminders;
        set
        {
            if (_current.ShowBreakReminders != value)
            {
                _current.ShowBreakReminders = value;
                OnPropertyChanged();
                if (!_isLoading) _ = SaveAsync();
            }
        }
    }

    public bool ShowLimitAlerts
    {
        get => _current.ShowLimitAlerts;
        set
        {
            if (_current.ShowLimitAlerts != value)
            {
                _current.ShowLimitAlerts = value;
                OnPropertyChanged();
                if (!_isLoading) _ = SaveAsync();
            }
        }
    }

    public bool ShowFocusNotifications
    {
        get => _current.ShowFocusNotifications;
        set
        {
            if (_current.ShowFocusNotifications != value)
            {
                _current.ShowFocusNotifications = value;
                OnPropertyChanged();
                if (!_isLoading) _ = SaveAsync();
            }
        }
    }

    public async Task LoadAsync()
    {
        _isLoading = true;
        try
        {
            _current = await _settingsRepository.GetSettingsAsync();
            _current.StartWithWindows = _startupManager.IsStartupEnabled();
            ConfirmDeletePending = false;

            OnPropertyChanged(nameof(StartWithWindows));
            OnPropertyChanged(nameof(MinimizeToTray));
            OnPropertyChanged(nameof(IsDarkTheme));
            OnPropertyChanged(nameof(TrackingEnabled));
            OnPropertyChanged(nameof(WebsiteTrackingEnabled));
            OnPropertyChanged(nameof(SelectedIdleOption));
            OnPropertyChanged(nameof(DailyGoalMinutes));
            OnPropertyChanged(nameof(DailyGoalFormatted));
            OnPropertyChanged(nameof(AutoBackupEnabled));
            OnPropertyChanged(nameof(SelectedRetentionOption));
            OnPropertyChanged(nameof(ShowBreakReminders));
            OnPropertyChanged(nameof(ShowLimitAlerts));
            OnPropertyChanged(nameof(ShowFocusNotifications));

            var sizeBytes = await _usageRepository.GetDatabaseSizeBytesAsync();
            DatabaseSizeText = sizeBytes < 1024 * 1024
                ? $"{Math.Max(1, sizeBytes / 1024.0):0.#} KB"
                : $"{sizeBytes / (1024.0 * 1024.0):0.##} MB";
        }
        finally
        {
            _isLoading = false;
        }
    }

    private async Task SaveAsync()
    {
        await _settingsRepository.SaveSettingsAsync(_current);
        _tracker.ReloadSettings(_current);
        StatusMessage = "Settings saved locally.";
    }

    private async Task BackupNowAsync()
    {
        await _tracker.FlushPendingAsync();
        var path = await _usageRepository.CreateDatabaseBackupAsync(_databaseOptions.BackupDirectory);
        StatusMessage = $"Backup created: {Path.GetFileName(path)}";
    }

    private async Task ExportTodayCsvAsync()
    {
        await _tracker.FlushPendingAsync();
        var today = DateOnly.FromDateTime(DateTime.Now);
        var rows = await _usageRepository.GetDailyUsageAsync(today);

        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var filePath = Path.Combine(docs, $"MindTrack-{today:yyyyMMdd}.csv");

        var sb = new StringBuilder();
        sb.AppendLine("Date,Application,Executable,Category,ActiveSeconds,IdleSeconds,TotalElapsedSeconds,Sessions");
        foreach (var r in rows)
        {
            var safeDisplay = $"\"{r.DisplayName.Replace("\"", "\"\"")}\"";
            var safeExe = $"\"{r.ExecutableName.Replace("\"", "\"\"")}\"";
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{r.LocalDate},{safeDisplay},{safeExe},{r.Category},{r.TotalActiveSeconds},{r.TotalIdleSeconds},{r.TotalElapsedSeconds},{r.SessionCount}"));
        }

        await File.WriteAllTextAsync(filePath, sb.ToString(), Encoding.UTF8);
        StatusMessage = $"Exported {rows.Count} app rows to {filePath}";
    }

    private void OpenDataFolder()
    {
        var dir = Path.GetDirectoryName(_databaseOptions.DatabasePath);
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
    }

    private void OpenRepoDocument(string fileName)
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, fileName),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", fileName))
        };

        var target = candidates.FirstOrDefault(File.Exists);
        if (target is not null)
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        else
        {
            StatusMessage = $"Document '{fileName}' not found next to application.";
        }
    }

    private async Task DeleteHistoryAsync()
    {
        if (!ConfirmDeletePending)
        {
            ConfirmDeletePending = true;
            StatusMessage = "Click again to confirm permanent deletion of all usage history.";
            return;
        }

        ConfirmDeletePending = false;
        await _usageRepository.DeleteAllUsageHistoryAsync();
        StatusMessage = "All usage history cleared.";
        await LoadAsync();
    }

    private async Task ResetSettingsAsync()
    {
        await _settingsRepository.ResetAllAsync();
        _startupManager.SetStartupEnabled(false);
        await LoadAsync();
        _themeService.ApplyTheme(_current.ThemeMode);
        _tracker.ReloadSettings(_current);
        StatusMessage = "Settings reset to defaults.";
    }
}
