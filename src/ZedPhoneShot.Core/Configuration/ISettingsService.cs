namespace ZedPhoneShot.Core.Configuration;

public interface ISettingsService
{
    AppSettings Current { get; }

    /// <summary>Raised after a successful change, so components apply it without a restart.</summary>
    event Action<AppSettings>? Changed;

    /// <summary>Atomically applies <paramref name="change"/> to the current settings, validates and saves.</summary>
    AppSettings Update(Func<AppSettings, AppSettings> change);
}
