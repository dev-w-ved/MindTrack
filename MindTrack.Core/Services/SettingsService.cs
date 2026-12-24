using MindTrack.Core.Interfaces;
using MindTrack.Core.Models;

namespace MindTrack.Core.Services;

/// <summary>
/// Thread-safe single owner for reading, mutating, and broadcasting user settings changes.
/// </summary>
public sealed class SettingsService : ISettingsService, IDisposable
{
    private readonly ISettingsRepository _repository;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private UserSettings? _cached;

    public SettingsService(ISettingsRepository repository)
    {
        _repository = repository;
    }

    public event EventHandler<UserSettings>? SettingsChanged;

    public async Task<UserSettings> GetCurrentAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _cached ??= NormalizeSettings(await _repository.GetSettingsAsync(ct).ConfigureAwait(false));
            return _cached.Clone();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<UserSettings> ReloadAsync(CancellationToken ct = default)
    {
        UserSettings snapshot;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _cached = NormalizeSettings(await _repository.GetSettingsAsync(ct).ConfigureAwait(false));
            snapshot = _cached.Clone();
        }
        finally
        {
            _gate.Release();
        }

        SettingsChanged?.Invoke(this, snapshot.Clone());
        return snapshot;
    }

    public async Task<UserSettings> UpdateAsync(Action<UserSettings> mutator, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(mutator);

        UserSettings snapshot;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = _cached ?? NormalizeSettings(await _repository.GetSettingsAsync(ct).ConfigureAwait(false));
            var working = current.Clone();
            mutator(working);
            NormalizeSettings(working);
            await _repository.SaveSettingsAsync(working, ct).ConfigureAwait(false);
            _cached = working;
            snapshot = working.Clone();
        }
        finally
        {
            _gate.Release();
        }

        SettingsChanged?.Invoke(this, snapshot.Clone());
        return snapshot;
    }

    public async Task<UserSettings> ResetToDefaultsAsync(CancellationToken ct = default)
    {
        UserSettings snapshot;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var keepOnboarding = _cached?.HasCompletedOnboarding ?? true;
            await _repository.ResetAllAsync(ct).ConfigureAwait(false);
            var reloaded = NormalizeSettings(await _repository.GetSettingsAsync(ct).ConfigureAwait(false));
            if (keepOnboarding && !reloaded.HasCompletedOnboarding)
            {
                reloaded.HasCompletedOnboarding = true;
                await _repository.SaveSettingsAsync(reloaded, ct).ConfigureAwait(false);
            }
            _cached = reloaded;
            snapshot = _cached.Clone();
        }
        finally
        {
            _gate.Release();
        }

        SettingsChanged?.Invoke(this, snapshot.Clone());
        return snapshot;
    }

    private static UserSettings NormalizeSettings(UserSettings s)
    {
        s.DailyGoalMinutes = Math.Clamp(s.DailyGoalMinutes, 15, 1440);
        s.DailyFocusGoalMinutes = Math.Clamp(s.DailyFocusGoalMinutes, 5, 720);
        s.IdleThresholdSeconds = Math.Clamp(s.IdleThresholdSeconds, 15, 3600);
        s.DataRetentionDays = Math.Clamp(s.DataRetentionDays, 7, 3650);
        s.BedtimeHour = Math.Clamp(s.BedtimeHour, 0, 23);
        s.BedtimeMinute = Math.Clamp(s.BedtimeMinute, 0, 59);
        s.WakeUpHour = Math.Clamp(s.WakeUpHour, 0, 23);
        s.WakeUpMinute = Math.Clamp(s.WakeUpMinute, 0, 59);
        if (string.IsNullOrWhiteSpace(s.Language))
            s.Language = "en-US";
        return s;
    }

    public void Dispose()
    {
        _gate.Dispose();
    }
}
