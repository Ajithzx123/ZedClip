using Microsoft.Extensions.Logging;
using ZedPhoneShot.Core.Configuration;

namespace ZedPhoneShot.Infrastructure.Storage;

public sealed class SettingsService : ISettingsService
{
    private readonly string _path;
    private readonly ILogger<SettingsService> _logger;
    private readonly object _gate = new();
    private volatile AppSettings _current;

    public SettingsService(AppPaths paths, ILogger<SettingsService> logger)
    {
        _path = paths.SettingsFile;
        _logger = logger;

        var loaded = JsonFile.Read<AppSettings>(_path, logger);
        _current = Validated(loaded ?? new AppSettings());
        // Write the defaults on first run, so there is a file to edit.
        if (loaded is null && !File.Exists(_path)) Save(_current);
    }

    public AppSettings Current => _current;

    public event Action<AppSettings>? Changed;

    /// <summary>
    /// A failed write is logged and the change stays in effect for this run, so a locked or read-only file
    /// never stops monitoring.
    /// </summary>
    public AppSettings Update(Func<AppSettings, AppSettings> change)
    {
        AppSettings next;
        lock (_gate)
        {
            next = Validated(change(_current));
            _current = next;
            Save(next);
        }

        Changed?.Invoke(next);
        return next;
    }

    private AppSettings Validated(AppSettings settings)
    {
        var (valid, problems) = SettingsValidator.Validate(settings);
        foreach (var problem in problems) _logger.LogWarning("Settings: {Problem}", problem);
        return valid;
    }

    private void Save(AppSettings settings)
    {
        try
        {
            JsonFile.Write(_path, settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not save settings to {File}", _path);
        }
    }
}
