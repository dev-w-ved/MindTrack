using System.Globalization;
using Microsoft.Data.Sqlite;
using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;
using MindTrack.Data.Database;

namespace MindTrack.Data.Repositories;

public sealed class SqliteSettingsRepository : ISettingsRepository
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SemaphoreSlim _writeLock;

    public SqliteSettingsRepository(SqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
        _writeLock = connectionFactory.DatabaseWriteGate;
    }

    public async Task<UserSettings> GetSettingsAsync(CancellationToken ct = default)
    {
        var settings = new UserSettings();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Key, Value FROM UserSettings;";
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            map[reader.GetString(0)] = reader.GetString(1);
        }

        if (map.TryGetValue(nameof(UserSettings.DailyGoalMinutes), out var goalStr) &&
            int.TryParse(goalStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var goalMin))
            settings.DailyGoalMinutes = Math.Clamp(goalMin, 15, 1440);

        if (map.TryGetValue(nameof(UserSettings.DailyFocusGoalMinutes), out var focusStr) &&
            int.TryParse(focusStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var focusMin))
            settings.DailyFocusGoalMinutes = Math.Clamp(focusMin, 5, 720);

        if (map.TryGetValue(nameof(UserSettings.IdleThresholdSeconds), out var idleStr) &&
            int.TryParse(idleStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idleSec))
            settings.IdleThresholdSeconds = Math.Clamp(idleSec, 15, 3600);

        if (map.TryGetValue(nameof(UserSettings.ThemeMode), out var themeStr) &&
            Enum.TryParse<AppThemeMode>(themeStr, true, out var theme))
            settings.ThemeMode = theme;

        if (map.TryGetValue(nameof(UserSettings.TrackingEnabled), out var trackStr) &&
            bool.TryParse(trackStr, out var tracking))
            settings.TrackingEnabled = tracking;

        if (map.TryGetValue(nameof(UserSettings.WebsiteTrackingEnabled), out var webStr) &&
            bool.TryParse(webStr, out var webTracking))
            settings.WebsiteTrackingEnabled = webTracking;

        if (map.TryGetValue(nameof(UserSettings.StartWithWindows), out var startStr) &&
            bool.TryParse(startStr, out var startWin))
            settings.StartWithWindows = startWin;

        if (map.TryGetValue(nameof(UserSettings.MinimizeToTray), out var trayStr) &&
            bool.TryParse(trayStr, out var minTray))
            settings.MinimizeToTray = minTray;

        if (map.TryGetValue(nameof(UserSettings.DataRetentionDays), out var retStr) &&
            int.TryParse(retStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var retDays))
            settings.DataRetentionDays = Math.Clamp(retDays, 7, 3650);

        if (map.TryGetValue(nameof(UserSettings.AutoBackupEnabled), out var backupStr) &&
            bool.TryParse(backupStr, out var autoBackup))
            settings.AutoBackupEnabled = autoBackup;

        if (map.TryGetValue(nameof(UserSettings.ShowBreakReminders), out var brStr) &&
            bool.TryParse(brStr, out var br))
            settings.ShowBreakReminders = br;

        if (map.TryGetValue(nameof(UserSettings.ShowLimitAlerts), out var limStr) &&
            bool.TryParse(limStr, out var lim))
            settings.ShowLimitAlerts = lim;

        if (map.TryGetValue(nameof(UserSettings.ShowFocusNotifications), out var fnStr) &&
            bool.TryParse(fnStr, out var fn))
            settings.ShowFocusNotifications = fn;

        if (map.TryGetValue(nameof(UserSettings.ShowDailySummaries), out var dsStr) &&
            bool.TryParse(dsStr, out var ds))
            settings.ShowDailySummaries = ds;

        if (map.TryGetValue(nameof(UserSettings.Language), out var lang) && !string.IsNullOrWhiteSpace(lang))
            settings.Language = lang;

        if (map.TryGetValue(nameof(UserSettings.BedtimeHour), out var btH) &&
            int.TryParse(btH, NumberStyles.Integer, CultureInfo.InvariantCulture, out var btHour))
            settings.BedtimeHour = Math.Clamp(btHour, 0, 23);

        if (map.TryGetValue(nameof(UserSettings.BedtimeMinute), out var btM) &&
            int.TryParse(btM, NumberStyles.Integer, CultureInfo.InvariantCulture, out var btMin))
            settings.BedtimeMinute = Math.Clamp(btMin, 0, 59);

        if (map.TryGetValue(nameof(UserSettings.WakeUpHour), out var wuH) &&
            int.TryParse(wuH, NumberStyles.Integer, CultureInfo.InvariantCulture, out var wuHour))
            settings.WakeUpHour = Math.Clamp(wuHour, 0, 23);

        if (map.TryGetValue(nameof(UserSettings.WakeUpMinute), out var wuM) &&
            int.TryParse(wuM, NumberStyles.Integer, CultureInfo.InvariantCulture, out var wuMin))
            settings.WakeUpMinute = Math.Clamp(wuMin, 0, 59);

        if (map.TryGetValue(nameof(UserSettings.BedtimeRemindersEnabled), out var brEn) &&
            bool.TryParse(brEn, out var bedtimeRem))
            settings.BedtimeRemindersEnabled = bedtimeRem;

        if (map.TryGetValue(nameof(UserSettings.GamificationEnabled), out var gamEn) &&
            bool.TryParse(gamEn, out var gamification))
            settings.GamificationEnabled = gamification;

        if (map.TryGetValue(nameof(UserSettings.KeepActiveDuringMedia), out var mediaEn) &&
            bool.TryParse(mediaEn, out var keepMedia))
            settings.KeepActiveDuringMedia = keepMedia;

        if (map.TryGetValue(nameof(UserSettings.WebsiteHistoryGeneration), out var genStr) &&
            long.TryParse(genStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var histGen))
            settings.WebsiteHistoryGeneration = Math.Max(0, histGen);

        if (map.TryGetValue(nameof(UserSettings.HasCompletedOnboarding), out var obStr) &&
            bool.TryParse(obStr, out var onboarding))
        {
            settings.HasCompletedOnboarding = onboarding;
        }
        else if (map.Count > 0)
        {
            // Upgrade path for installations that already saved settings before onboarding existed.
            settings.HasCompletedOnboarding = true;
        }
        else
        {
            await using var appCheck = conn.CreateCommand();
            appCheck.CommandText = "SELECT EXISTS(SELECT 1 FROM Applications);";
            var hasApps = Convert.ToInt32(await appCheck.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture) == 1;
            settings.HasCompletedOnboarding = hasApps;
        }

        return settings;
    }

    public async Task SaveSettingsAsync(UserSettings settings, CancellationToken ct = default)
    {
        var entries = BuildSettingsEntries(settings);
        var nowIso = DateTimeOffset.UtcNow.ToString("O");

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var transaction = SqliteConnectionFactory.BeginImmediateTransaction(conn);
            try
            {
                await UpsertSettingsInTransactionAsync(conn, transaction, entries, nowIso, ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task ResetAllAsync(CancellationToken ct = default) =>
        ResetAllAsync(new UserSettings(), ct);

    public async Task ResetAllAsync(UserSettings seedSettings, CancellationToken ct = default)
    {
        var entries = BuildSettingsEntries(seedSettings);
        var nowIso = DateTimeOffset.UtcNow.ToString("O");

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var transaction = SqliteConnectionFactory.BeginImmediateTransaction(conn);
            try
            {
                await using (var delCmd = conn.CreateCommand())
                {
                    delCmd.Transaction = transaction;
                    delCmd.CommandText = "DELETE FROM UserSettings;";
                    await delCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await UpsertSettingsInTransactionAsync(conn, transaction, entries, nowIso, ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static Dictionary<string, string> BuildSettingsEntries(UserSettings settings) => new()
    {
        [nameof(UserSettings.DailyGoalMinutes)] = settings.DailyGoalMinutes.ToString(CultureInfo.InvariantCulture),
        [nameof(UserSettings.DailyFocusGoalMinutes)] = settings.DailyFocusGoalMinutes.ToString(CultureInfo.InvariantCulture),
        [nameof(UserSettings.IdleThresholdSeconds)] = settings.IdleThresholdSeconds.ToString(CultureInfo.InvariantCulture),
        [nameof(UserSettings.ThemeMode)] = settings.ThemeMode.ToString(),
        [nameof(UserSettings.TrackingEnabled)] = settings.TrackingEnabled.ToString(),
        [nameof(UserSettings.WebsiteTrackingEnabled)] = settings.WebsiteTrackingEnabled.ToString(),
        [nameof(UserSettings.StartWithWindows)] = settings.StartWithWindows.ToString(),
        [nameof(UserSettings.MinimizeToTray)] = settings.MinimizeToTray.ToString(),
        [nameof(UserSettings.DataRetentionDays)] = settings.DataRetentionDays.ToString(CultureInfo.InvariantCulture),
        [nameof(UserSettings.AutoBackupEnabled)] = settings.AutoBackupEnabled.ToString(),
        [nameof(UserSettings.ShowBreakReminders)] = settings.ShowBreakReminders.ToString(),
        [nameof(UserSettings.ShowLimitAlerts)] = settings.ShowLimitAlerts.ToString(),
        [nameof(UserSettings.ShowFocusNotifications)] = settings.ShowFocusNotifications.ToString(),
        [nameof(UserSettings.ShowDailySummaries)] = settings.ShowDailySummaries.ToString(),
        [nameof(UserSettings.Language)] = settings.Language,
        [nameof(UserSettings.BedtimeHour)] = settings.BedtimeHour.ToString(CultureInfo.InvariantCulture),
        [nameof(UserSettings.BedtimeMinute)] = settings.BedtimeMinute.ToString(CultureInfo.InvariantCulture),
        [nameof(UserSettings.WakeUpHour)] = settings.WakeUpHour.ToString(CultureInfo.InvariantCulture),
        [nameof(UserSettings.WakeUpMinute)] = settings.WakeUpMinute.ToString(CultureInfo.InvariantCulture),
        [nameof(UserSettings.BedtimeRemindersEnabled)] = settings.BedtimeRemindersEnabled.ToString(),
        [nameof(UserSettings.GamificationEnabled)] = settings.GamificationEnabled.ToString(),
        [nameof(UserSettings.KeepActiveDuringMedia)] = settings.KeepActiveDuringMedia.ToString(),
        [nameof(UserSettings.HasCompletedOnboarding)] = settings.HasCompletedOnboarding.ToString(),
        [nameof(UserSettings.WebsiteHistoryGeneration)] = Math.Max(0, settings.WebsiteHistoryGeneration).ToString(CultureInfo.InvariantCulture)
    };

    private static async Task UpsertSettingsInTransactionAsync(
        SqliteConnection conn,
        SqliteTransaction transaction,
        Dictionary<string, string> entries,
        string nowIso,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO UserSettings (Key, Value, UpdatedUtc)
            VALUES ($key, $val, $updatedUtc)
            ON CONFLICT(Key) DO UPDATE SET
                Value = excluded.Value,
                UpdatedUtc = excluded.UpdatedUtc;
            """;

        var pKey = cmd.Parameters.Add("$key", SqliteType.Text);
        var pVal = cmd.Parameters.Add("$val", SqliteType.Text);
        var pUpd = cmd.Parameters.Add("$updatedUtc", SqliteType.Text);
        pUpd.Value = nowIso;

        foreach (var kvp in entries)
        {
            pKey.Value = kvp.Key;
            pVal.Value = kvp.Value;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }
}
