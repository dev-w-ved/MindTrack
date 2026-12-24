namespace MindTrack.Core.Models;

public sealed class UserSettings
{
    public int DailyGoalMinutes { get; set; } = 360;
    public int DailyFocusGoalMinutes { get; set; } = 90;
    public int IdleThresholdSeconds { get; set; } = 120;
    public AppThemeMode ThemeMode { get; set; } = AppThemeMode.Dark;
    public bool TrackingEnabled { get; set; } = true;
    public bool WebsiteTrackingEnabled { get; set; } = false;
    public bool StartWithWindows { get; set; } = false;
    public bool MinimizeToTray { get; set; } = true;
    public int DataRetentionDays { get; set; } = 365;
    public bool AutoBackupEnabled { get; set; } = true;
    public bool ShowBreakReminders { get; set; } = true;
    public bool ShowLimitAlerts { get; set; } = true;
    public bool ShowFocusNotifications { get; set; } = true;
    public bool ShowDailySummaries { get; set; } = false;
    public string Language { get; set; } = "en-US";
    public int BedtimeHour { get; set; } = 23;
    public int BedtimeMinute { get; set; } = 0;
    public int WakeUpHour { get; set; } = 7;
    public int WakeUpMinute { get; set; } = 0;
    public bool BedtimeRemindersEnabled { get; set; } = true;
    public bool GamificationEnabled { get; set; } = true;
    public bool KeepActiveDuringMedia { get; set; } = true;
    public bool HasCompletedOnboarding { get; set; } = false;
    public long WebsiteHistoryGeneration { get; set; } = 0;

    public UserSettings Clone() => (UserSettings)MemberwiseClone();
}
