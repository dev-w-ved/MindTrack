using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using MindTrack.App.Services;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Core.Services;
using MindTrack.Data.Database;

namespace MindTrack.App.ViewModels;

public sealed record IdleThresholdOption(string Label, int Seconds);
public sealed record RetentionOption(string Label, int Days);
public sealed record BackupFileItem(string FileName, string FullPath, string DisplayLabel);

public sealed class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly ISettingsService _settingsService;
    private readonly IUsageRepository _usageRepository;
    private readonly IWebsiteRepository _websiteRepository;
    private readonly IUsageTracker _tracker;
    private readonly IWellbeingMonitor _wellbeingMonitor;
    private readonly IStartupManager _startupManager;
    private readonly ThemeService _themeService;
    private readonly DatabaseOptions _databaseOptions;
    private readonly IFocusManager? _focusManager;
    private readonly IBrowserBridgeService? _browserBridge;
    private readonly EventHandler<UserSettings> _settingsChangedHandler;
    private bool _disposed;

    private UserSettings _current = new();
    private bool _isLoading;
    private bool _isPageLoading = true;
    private bool _hasLoadedOnce;
    private bool _hasError;
    private string _errorMessage = string.Empty;
    private bool _confirmDeletePending;
    private bool _confirmClearWebsitesPending;
    private bool _confirmResetPending;
    private bool _confirmRestorePending;
    private bool _deleteBackupsOnClear;
    private bool _deleteLimitsOnClear;
    private BackupFileItem? _selectedBackup;
    private string _statusMessage = string.Empty;
    private string _databaseSizeText = "0 KB";

    public SettingsViewModel(
        ISettingsService settingsService,
        IUsageRepository usageRepository,
        IWebsiteRepository websiteRepository,
        IUsageTracker tracker,
        IWellbeingMonitor wellbeingMonitor,
        IStartupManager startupManager,
        ThemeService themeService,
        DatabaseOptions databaseOptions,
        IFocusManager? focusManager = null,
        IBrowserBridgeService? browserBridge = null)
    {
        _settingsService = settingsService;
        _usageRepository = usageRepository;
        _websiteRepository = websiteRepository;
        _tracker = tracker;
        _wellbeingMonitor = wellbeingMonitor;
        _startupManager = startupManager;
        _themeService = themeService;
        _databaseOptions = databaseOptions;
        _focusManager = focusManager;
        _browserBridge = browserBridge;

        BackupNowCommand = new AsyncRelayCommand(BackupNowAsync);
        RestoreBackupCommand = new AsyncRelayCommand(RestoreBackupAsync);
        ExportCsvCommand = new AsyncRelayCommand(ExportHistoryCsvAsync);
        OpenDataFolderCommand = new RelayCommand(OpenDataFolder);
        OpenDiagnosticLogsCommand = new RelayCommand(OpenDiagnosticLogs);
        DeleteHistoryCommand = new AsyncRelayCommand(DeleteHistoryAsync);
        ClearWebsiteHistoryCommand = new AsyncRelayCommand(ClearWebsiteHistoryAsync);
        ResetSettingsCommand = new AsyncRelayCommand(ResetSettingsAsync);
        OpenLicenseCommand = new RelayCommand(() => OpenRepoDocument("LICENSE"));
        OpenPrivacyCommand = new RelayCommand(() => OpenRepoDocument("PRIVACY.md"));
        OpenChangelogCommand = new RelayCommand(() => OpenRepoDocument("CHANGELOG.md"));

        _settingsChangedHandler = (_, updated) =>
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (_disposed)
                    return;
                ApplyExternalSettings(updated);
            });
        _settingsService.SettingsChanged += _settingsChangedHandler;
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

    public ObservableCollection<BackupFileItem> AvailableBackups { get; } = [];

    public AsyncRelayCommand BackupNowCommand { get; }
    public AsyncRelayCommand RestoreBackupCommand { get; }
    public AsyncRelayCommand ExportCsvCommand { get; }
    public RelayCommand OpenDataFolderCommand { get; }
    public RelayCommand OpenDiagnosticLogsCommand { get; }
    public AsyncRelayCommand DeleteHistoryCommand { get; }
    public AsyncRelayCommand ClearWebsiteHistoryCommand { get; }
    public AsyncRelayCommand ResetSettingsCommand { get; }
    public RelayCommand OpenLicenseCommand { get; }
    public RelayCommand OpenPrivacyCommand { get; }
    public RelayCommand OpenChangelogCommand { get; }

    public string DatabasePath => _databaseOptions.DatabasePath;
    public string AppVersion { get; } = ResolveAppVersionLabel();

    private static string ResolveAppVersionLabel()
    {
        var raw = typeof(SettingsViewModel).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3)
            ?? "0.1.0";
        var clean = raw.Split('+')[0];
        return clean.StartsWith('v') ? clean : $"v{clean}";
    }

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

    public bool ConfirmClearWebsitesPending
    {
        get => _confirmClearWebsitesPending;
        private set
        {
            if (SetProperty(ref _confirmClearWebsitesPending, value))
                OnPropertyChanged(nameof(ClearWebsiteHistoryLabel));
        }
    }

    public bool ConfirmResetPending
    {
        get => _confirmResetPending;
        private set
        {
            if (SetProperty(ref _confirmResetPending, value))
                OnPropertyChanged(nameof(ResetSettingsLabel));
        }
    }

    public bool ConfirmRestorePending
    {
        get => _confirmRestorePending;
        private set
        {
            if (SetProperty(ref _confirmRestorePending, value))
                OnPropertyChanged(nameof(RestoreBackupLabel));
        }
    }

    public bool DeleteBackupsOnClear
    {
        get => _deleteBackupsOnClear;
        set => SetProperty(ref _deleteBackupsOnClear, value);
    }

    public bool DeleteLimitsOnClear
    {
        get => _deleteLimitsOnClear;
        set => SetProperty(ref _deleteLimitsOnClear, value);
    }

    public BackupFileItem? SelectedBackup
    {
        get => _selectedBackup;
        set
        {
            if (SetProperty(ref _selectedBackup, value))
            {
                ConfirmRestorePending = false;
                OnPropertyChanged(nameof(HasBackups));
            }
        }
    }

    public bool HasBackups => AvailableBackups.Count > 0;

    public string RestoreBackupLabel => ConfirmRestorePending
        ? "Confirm Restore"
        : "Restore";

    public string ClearWebsiteHistoryLabel => ConfirmClearWebsitesPending
        ? "Confirm: Clear Website History"
        : "Clear Website History";

    public string DeleteHistoryLabel => ConfirmDeletePending
        ? "Confirm: Permanently Delete History"
        : "Delete Usage History";

    public string ResetSettingsLabel => ConfirmResetPending
        ? "Confirm: Reset All Settings"
        : "Reset Settings";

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
                    _ = UpdateSettingAsync(s => s.StartWithWindows = value);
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
                if (!_isLoading)
                    _ = UpdateSettingAsync(s => s.MinimizeToTray = value);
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
                    _ = UpdateSettingAsync(s => s.ThemeMode = target);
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
                    _ = ToggleTrackingSafeAsync(value);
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
                if (!_isLoading)
                    _ = UpdateSettingAsync(s => s.WebsiteTrackingEnabled = value);
            }
        }
    }

    public bool KeepActiveDuringMedia
    {
        get => _current.KeepActiveDuringMedia;
        set
        {
            if (_current.KeepActiveDuringMedia != value)
            {
                _current.KeepActiveDuringMedia = value;
                OnPropertyChanged();
                if (!_isLoading)
                    _ = UpdateSettingAsync(s => s.KeepActiveDuringMedia = value);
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
                if (!_isLoading)
                    _ = UpdateSettingAsync(s => s.IdleThresholdSeconds = value.Seconds);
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
                if (!_isLoading)
                    _ = UpdateSettingAsync(s => s.DailyGoalMinutes = clamped);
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
                if (!_isLoading)
                    _ = UpdateSettingAsync(s => s.AutoBackupEnabled = value);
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
                var prevDays = _current.DataRetentionDays;
                _current.DataRetentionDays = value.Days;
                OnPropertyChanged();
                if (!_isLoading)
                {
                    _ = UpdateRetentionAsync(prevDays, value);
                }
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
                if (!_isLoading)
                    _ = UpdateSettingAsync(s => s.ShowBreakReminders = value);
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
                if (!_isLoading)
                    _ = UpdateSettingAsync(s => s.ShowLimitAlerts = value);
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
                if (!_isLoading)
                    _ = UpdateSettingAsync(s => s.ShowFocusNotifications = value);
            }
        }
    }

    public bool IsPageLoading { get => _isPageLoading; private set => SetProperty(ref _isPageLoading, value); }
    public bool HasError { get => _hasError; private set => SetProperty(ref _hasError, value); }
    public string ErrorMessage { get => _errorMessage; private set => SetProperty(ref _errorMessage, value); }

    public async Task LoadAsync()
    {
        if (!_hasLoadedOnce)
            IsPageLoading = true;

        try
        {
            HasError = false;
            ErrorMessage = string.Empty;

            var loaded = await _settingsService.GetCurrentAsync();
            loaded.StartWithWindows = _startupManager.IsStartupEnabled();
            ApplyExternalSettings(loaded);

            ConfirmDeletePending = false;
            ConfirmClearWebsitesPending = false;
            ConfirmResetPending = false;
            ConfirmRestorePending = false;

            var sizeBytes = await _usageRepository.GetDatabaseSizeBytesAsync();
            DatabaseSizeText = sizeBytes < 1024 * 1024
                ? $"{Math.Max(1, sizeBytes / 1024.0):0.#} KB"
                : $"{sizeBytes / (1024.0 * 1024.0):0.##} MB";

            RefreshBackupsList();
            _hasLoadedOnce = true;
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Settings", "Load", "Failed loading settings.", ex);
            HasError = true;
            ErrorMessage = "Unable to load settings. Please try again.";
        }
        finally
        {
            IsPageLoading = false;
        }
    }

    private void ApplyExternalSettings(UserSettings updated)
    {
        _isLoading = true;
        try
        {
            _current = updated.Clone();
            OnPropertyChanged(nameof(StartWithWindows));
            OnPropertyChanged(nameof(MinimizeToTray));
            OnPropertyChanged(nameof(IsDarkTheme));
            OnPropertyChanged(nameof(TrackingEnabled));
            OnPropertyChanged(nameof(WebsiteTrackingEnabled));
            OnPropertyChanged(nameof(KeepActiveDuringMedia));
            OnPropertyChanged(nameof(SelectedIdleOption));
            OnPropertyChanged(nameof(DailyGoalMinutes));
            OnPropertyChanged(nameof(DailyGoalFormatted));
            OnPropertyChanged(nameof(AutoBackupEnabled));
            OnPropertyChanged(nameof(SelectedRetentionOption));
            OnPropertyChanged(nameof(ShowBreakReminders));
            OnPropertyChanged(nameof(ShowLimitAlerts));
            OnPropertyChanged(nameof(ShowFocusNotifications));
        }
        finally
        {
            _isLoading = false;
        }
    }

    private async Task ToggleTrackingSafeAsync(bool enabled)
    {
        try
        {
            if (enabled)
                await _tracker.ResumeAsync();
            else
                await _tracker.PauseAsync();
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Settings", "TrackingToggle", "Failed toggling tracking state.", ex);
            StatusMessage = "Could not update tracking state. Pending data is preserved in recovery diagnostics.";
        }
    }

    private async Task UpdateSettingAsync(Action<UserSettings> mutator)
    {
        try
        {
            await _settingsService.UpdateAsync(mutator);
            StatusMessage = "Settings saved locally.";
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Settings", "Save", "Failed saving settings.", ex);
            StatusMessage = "Could not save settings locally. Check diagnostic logs.";
        }
    }

    private async Task UpdateRetentionAsync(int prevDays, RetentionOption nextOption)
    {
        try
        {
            await _settingsService.UpdateAsync(s => s.DataRetentionDays = nextOption.Days);
            StatusMessage = nextOption.Days < prevDays && nextOption.Days < 3650
                ? $"Retention set to {nextOption.Label}. History older than {nextOption.Days} days will be pruned on next launch."
                : $"Retention updated to {nextOption.Label}.";
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Settings", "Retention", "Failed updating data retention.", ex);
            StatusMessage = "Could not update retention preference. Check diagnostic logs.";
        }
    }

    private async Task BackupNowAsync()
    {
        try
        {
            await _tracker.FlushPendingAsync();
            var path = await _usageRepository.CreateDatabaseBackupAsync(_databaseOptions.BackupDirectory);
            RefreshBackupsList();
            StatusMessage = $"Backup created: {Path.GetFileName(path)}";
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Settings", "Backup", "Database backup failed.", ex);
            StatusMessage = "Database backup failed. Check diagnostic logs.";
        }
    }

    private async Task RestoreBackupAsync()
    {
        if (SelectedBackup is null)
        {
            StatusMessage = "Select a backup file to restore.";
            return;
        }

        if (!ConfirmRestorePending)
        {
            ConfirmRestorePending = true;
            StatusMessage = $"Click Confirm Restore to replace the current database with '{SelectedBackup.FileName}' (a pre-restore backup will be created automatically).";
            return;
        }

        ConfirmRestorePending = false;
        var wasPaused = _tracker.IsPaused;
        var pausedMonitor = false;
        var pausedBridge = false;
        var pausedTracker = false;
        try
        {
            if (_focusManager is not null)
            {
                await _focusManager.FlushCheckpointAsync();
                if (_focusManager.CurrentState.IsRunning)
                    await _focusManager.StopFocusAsync(completed: false);
            }

            await _wellbeingMonitor.PauseForMaintenanceAsync();
            pausedMonitor = true;

            if (_browserBridge is not null)
            {
                await _browserBridge.PauseForMaintenanceAsync();
                pausedBridge = true;
            }

            if (!wasPaused)
            {
                await _tracker.PauseForMaintenanceAsync();
                pausedTracker = true;
            }

            await _tracker.FlushPendingAsync();
            await _tracker.ResetTrackedStateAfterHistoryDeleteAsync();

            var restoredFile = SelectedBackup.FullPath;
            var restoredName = SelectedBackup.FileName;
            var ok = await _usageRepository.RestoreFromBackupAsync(restoredFile);
            if (!ok)
            {
                StatusMessage = "Backup verification failed; existing database was preserved.";
                return;
            }

            var reloaded = await _settingsService.ReloadAsync();
            await _tracker.ResetTrackedStateAfterHistoryDeleteAsync();
            _browserBridge?.ClearCachedStatus();
            await _wellbeingMonitor.ReloadRulesAsync();
            if (!reloaded.TrackingEnabled)
                pausedTracker = false;

            await LoadAsync();
            StatusMessage = $"Restored database from {restoredName} (pre-restore backup saved).";
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Settings", "RestoreBackup", "Failed restoring backup.", ex);
            StatusMessage = "Backup restore failed. Check diagnostic logs.";
        }
        finally
        {
            if (pausedBridge && _browserBridge is not null)
            {
                try { await _browserBridge.ResumeFromMaintenanceAsync(); } catch { /* best-effort resume */ }
            }
            if (pausedMonitor)
            {
                try { await _wellbeingMonitor.ResumeFromMaintenanceAsync(); } catch { /* best-effort resume */ }
            }
            if (pausedTracker && !wasPaused)
            {
                try { await _tracker.ResumeFromMaintenanceAsync(); } catch { /* best-effort resume */ }
            }
        }
    }

    private void RefreshBackupsList()
    {
        var previous = SelectedBackup?.FullPath;
        AvailableBackups.Clear();

        if (Directory.Exists(_databaseOptions.BackupDirectory))
        {
            var dirInfo = new DirectoryInfo(_databaseOptions.BackupDirectory);
            var files = dirInfo.GetFiles("mindtrack-backup-*.db")
                .Concat(dirInfo.GetFiles("mindtrack-pre-restore-*.db"))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ThenByDescending(f => f.Name, StringComparer.Ordinal);

            foreach (var f in files)
            {
                var sizeKb = Math.Max(1, f.Length / 1024);
                AvailableBackups.Add(new BackupFileItem(
                    f.Name,
                    f.FullName,
                    $"{f.LastWriteTime:yyyy-MM-dd HH:mm} ({sizeKb:N0} KB)"));
            }
        }

        SelectedBackup = AvailableBackups.FirstOrDefault(b => string.Equals(b.FullPath, previous, StringComparison.OrdinalIgnoreCase))
            ?? AvailableBackups.FirstOrDefault();
        OnPropertyChanged(nameof(HasBackups));
    }

    private async Task ExportHistoryCsvAsync()
    {
        try
        {
            await _tracker.FlushPendingAsync();
            var today = DateOnly.FromDateTime(DateTime.Now);
            var lookbackDays = Math.Clamp(_current.DataRetentionDays, 7, 3650);
            var fromDate = today.AddDays(-(lookbackDays - 1));
            var rows = await _usageRepository.GetUsageRangeAsync(fromDate, today);

            var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            Directory.CreateDirectory(docs);
            var filePath = Path.Combine(docs, $"{BrandInfo.ProductName}-History-{today:yyyyMMdd}-{DateTime.Now:HHmmss}.csv");

            var sb = new StringBuilder();
            sb.AppendLine("Date,Application,Executable,Category,ActiveSeconds,IdleSeconds,TotalElapsedSeconds,Sessions");
            foreach (var r in rows)
            {
                var safeDate = CsvSanitizer.EscapeCell(r.LocalDate);
                var safeDisplay = CsvSanitizer.EscapeCell(r.DisplayName);
                var safeExe = CsvSanitizer.EscapeCell(r.ExecutableName);
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"{safeDate},{safeDisplay},{safeExe},{r.Category},{r.TotalActiveSeconds},{r.TotalIdleSeconds},{r.TotalElapsedSeconds},{r.SessionCount}"));
            }

            var tmpPath = Path.Combine(docs, $".export-history-{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllTextAsync(tmpPath, sb.ToString(), Encoding.UTF8);
                File.Move(tmpPath, filePath, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(tmpPath))
                        File.Delete(tmpPath);
                }
                catch { /* Best-effort temp cleanup. */ }
            }
            StatusMessage = $"Exported {rows.Count} history rows to {filePath}";
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Settings", "ExportCsv", "CSV export failed.", ex);
            StatusMessage = "CSV export failed. Check diagnostic logs.";
        }
    }

    private void OpenDataFolder()
    {
        try
        {
            var dir = Path.GetDirectoryName(_databaseOptions.DatabasePath);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                using var proc = Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Settings", "OpenDataFolder", "Failed opening data directory.", ex);
            StatusMessage = $"Data folder: {Path.GetDirectoryName(_databaseOptions.DatabasePath)}";
        }
    }

    private void OpenDiagnosticLogs()
    {
        try
        {
            var logPath = MindTrackLogger.CurrentLogFilePath;
            var dir = Path.GetDirectoryName(logPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var target = File.Exists(logPath) ? logPath : dir;
            if (!string.IsNullOrWhiteSpace(target))
            {
                using var proc = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            MindTrackLogger.Warning("Settings", "OpenLogs", "Failed opening diagnostic log path.", ex);
            StatusMessage = $"Logs location: {MindTrackLogger.CurrentLogFilePath}";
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
        if (target is null)
        {
            StatusMessage = $"Document '{fileName}' not found next to application.";
            return;
        }

        try
        {
            using var proc = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            try
            {
                var notepadPsi = new ProcessStartInfo("notepad.exe") { UseShellExecute = false };
                notepadPsi.ArgumentList.Add(target);
                using var notepadProc = Process.Start(notepadPsi);
            }
            catch
            {
                MindTrackLogger.Warning("Settings", "OpenDocument", $"Failed opening document '{fileName}'.", ex);
                StatusMessage = $"Document location: {target}";
            }
        }
    }

    private async Task ClearWebsiteHistoryAsync()
    {
        if (!ConfirmClearWebsitesPending)
        {
            ConfirmClearWebsitesPending = true;
            StatusMessage = DeleteBackupsOnClear
                ? "Click again to confirm deletion of all recorded website domains, browsing history, and saved backups."
                : "Click again to confirm deletion of all recorded website domains and browsing history (existing backups may still retain older snapshots).";
            return;
        }

        ConfirmClearWebsitesPending = false;
        var pausedBridge = false;
        try
        {
            if (_browserBridge is not null)
            {
                await _browserBridge.PauseForMaintenanceAsync();
                pausedBridge = true;
            }

            var clearResult = await _websiteRepository.ClearWebsiteHistoryWithResultAsync(DeleteBackupsOnClear);
            await _settingsService.UpdateAsync(s => s.WebsiteHistoryGeneration++);
            _browserBridge?.ClearCachedStatus();
            await _wellbeingMonitor.ReloadRulesAsync();
            StatusMessage = !clearResult.Success
                ? $"Website history cleared, but {clearResult.FailedFiles.Count} backup file(s) could not be deleted (in use). Check diagnostic logs."
                : DeleteBackupsOnClear
                    ? "Website domains, browsing history, and saved backups were cleared."
                    : "Website domains and browsing history cleared (saved backups preserved).";
            await LoadAsync();
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Settings", "ClearWebsites", "Failed clearing website history.", ex);
            StatusMessage = "Could not clear website history. Check diagnostic logs.";
        }
        finally
        {
            if (pausedBridge && _browserBridge is not null)
            {
                try { await _browserBridge.ResumeFromMaintenanceAsync(); } catch { /* best-effort resume */ }
            }
        }
    }

    private async Task DeleteHistoryAsync()
    {
        if (!ConfirmDeletePending)
        {
            ConfirmDeletePending = true;
            StatusMessage = DeleteBackupsOnClear
                ? "Click again to permanently delete all history, app/website records, and saved backups."
                : "Click again to permanently delete all history and app/website records (backups will be kept).";
            return;
        }

        ConfirmDeletePending = false;
        var wasPaused = _tracker.IsPaused;
        var pausedMonitor = false;
        var pausedBridge = false;
        var pausedTracker = false;
        try
        {
            if (_focusManager is not null && _focusManager.CurrentState.IsRunning)
                await _focusManager.StopFocusAsync(completed: false);

            await _wellbeingMonitor.PauseForMaintenanceAsync();
            pausedMonitor = true;

            if (_browserBridge is not null)
            {
                await _browserBridge.PauseForMaintenanceAsync();
                pausedBridge = true;
            }

            if (!wasPaused)
            {
                await _tracker.PauseForMaintenanceAsync();
                pausedTracker = true;
            }

            var deleteResult = await _usageRepository.DeleteAllUsageHistoryWithResultAsync(DeleteBackupsOnClear, DeleteLimitsOnClear);
            await _settingsService.UpdateAsync(s => s.WebsiteHistoryGeneration++);
            await _tracker.ResetTrackedStateAfterHistoryDeleteAsync();
            _browserBridge?.ClearCachedStatus();
            await _wellbeingMonitor.ReloadRulesAsync();
            StatusMessage = !deleteResult.Success
                ? $"Database history cleared, but {deleteResult.FailedFiles.Count} backup/copy file(s) could not be deleted (in use). Check diagnostic logs."
                : DeleteBackupsOnClear
                    ? "All usage history, app/site records, and backups were deleted."
                    : "All usage history and app/site records were cleared (saved backups preserved).";
            await LoadAsync();
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Settings", "DeleteHistory", "Failed deleting usage history.", ex);
            StatusMessage = "Could not delete usage history. Check diagnostic logs.";
        }
        finally
        {
            if (pausedBridge && _browserBridge is not null)
            {
                try { await _browserBridge.ResumeFromMaintenanceAsync(); } catch { /* best-effort resume */ }
            }
            if (pausedMonitor)
            {
                try { await _wellbeingMonitor.ResumeFromMaintenanceAsync(); } catch { /* best-effort resume */ }
            }
            if (pausedTracker && !wasPaused)
            {
                try { await _tracker.ResumeFromMaintenanceAsync(); } catch { /* best-effort resume */ }
            }
        }
    }

    private async Task ResetSettingsAsync()
    {
        if (!ConfirmResetPending)
        {
            ConfirmResetPending = true;
            StatusMessage = $"Click again to confirm resetting all {BrandInfo.ProductName} settings to defaults.";
            return;
        }

        ConfirmResetPending = false;
        try
        {
            var defaults = await _settingsService.ResetToDefaultsAsync();
            _startupManager.SetStartupEnabled(false);
            _themeService.ApplyTheme(defaults.ThemeMode);
            await LoadAsync();
            StatusMessage = "Settings reset to defaults.";
        }
        catch (Exception ex)
        {
            MindTrackLogger.Error("Settings", "ResetSettings", "Failed resetting settings.", ex);
            StatusMessage = "Could not reset settings. Check diagnostic logs.";
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _settingsService.SettingsChanged -= _settingsChangedHandler;
    }
}
