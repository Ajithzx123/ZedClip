using Microsoft.Extensions.Logging;
using ZedPhoneShot.Core.Adb;
using ZedPhoneShot.Core.Common;
using ZedPhoneShot.Core.Configuration;
using ZedPhoneShot.Core.Connection;
using ZedPhoneShot.Core.State;

namespace ZedPhoneShot.Core.Screenshots;

/// <summary>Resolves the folder screenshots are saved to.</summary>
public interface ISaveLocation
{
    string Resolve(AppSettings settings);
}

/// <summary>A downloaded screenshot.</summary>
public sealed record SavedScreenshot(string LocalPath, RemoteFile Source);

/// <summary>
/// Polls the phone while, and only while, it is connected and monitoring is not paused. Polls never overlap:
/// a tick that comes due while one is running is skipped.
/// </summary>
public sealed class ScreenshotSyncService
{
    private readonly DeviceConnectionManager _connection;
    private readonly IAdbService _adb;
    private readonly ScreenshotDownloader _downloader;
    private readonly ProcessedFileTracker _tracker;
    private readonly ISettingsService _settings;
    private readonly ISaveLocation _saveLocation;
    private readonly TimeProvider _time;
    private readonly ILogger<ScreenshotSyncService> _logger;
    private readonly RepeatLimiter _errors;
    private readonly Dictionary<string, ScreenshotDetector> _detectors = new();
    private readonly Dictionary<string, DateTimeOffset> _missingUntil = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _changed = new(0, 1);
    private readonly object _gate = new();
    private CancellationTokenSource? _session;
    private volatile bool _paused;
    private int _resetRequested;

    public ScreenshotSyncService(
        DeviceConnectionManager connection, IAdbService adb, ScreenshotDownloader downloader,
        ProcessedFileTracker tracker, ISettingsService settings, ISaveLocation saveLocation,
        TimeProvider time, ILogger<ScreenshotSyncService> logger)
    {
        _connection = connection;
        _adb = adb;
        _downloader = downloader;
        _tracker = tracker;
        _settings = settings;
        _saveLocation = saveLocation;
        _time = time;
        _logger = logger;
        _errors = new RepeatLimiter(time, () => TimeSpan.FromMinutes(5));
    }

    public bool Paused => _paused;

    /// <summary>The screenshots downloaded by one poll, oldest first.</summary>
    public event Func<IReadOnlyList<SavedScreenshot>, CancellationToken, Task>? Arrived;

    /// <summary>A failure the user has to act on, such as a save folder that cannot be written.</summary>
    public event Action<string>? Problem;

    public string? LatestScreenshot => _tracker.LastDownloadedPath;

    public void Pause()
    {
        _paused = true;
        _logger.LogInformation("Monitoring paused");
        Restart();
    }

    /// <summary>Resumes with a new baseline: screenshots taken while paused are not downloaded.</summary>
    public void Resume()
    {
        Interlocked.Exchange(ref _resetRequested, 1);
        _paused = false;
        _logger.LogInformation("Monitoring resumed");
        Restart();
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        void OnStatus(ConnectionStatus previous, ConnectionStatus next)
        {
            if (previous.State != next.State || previous.Serial != next.Serial || previous.DeviceId != next.DeviceId)
                Restart();
        }

        void OnSettings(AppSettings _) => Restart();

        _connection.StatusChanged += OnStatus;
        _settings.Changed += OnSettings;
        try
        {
            CleanUpLeftovers();
            while (!cancellationToken.IsCancellationRequested)
            {
                CancellationTokenSource session;
                ConnectionStatus status;
                lock (_gate)
                {
                    session = _session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    status = _connection.Status;
                }

                try
                {
                    if (!_paused && status is { State: ConnectionState.Connected, Serial: { } serial, DeviceId: { } id })
                        await MonitorAsync(serial, id, session.Token).ConfigureAwait(false);
                    await _changed.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // The connection or settings changed; start over.
                }
                finally
                {
                    lock (_gate) _session = null;
                    session.Dispose();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            _connection.StatusChanged -= OnStatus;
            _settings.Changed -= OnSettings;
        }
    }

    /// <summary>One listing and the downloads that follow from it.</summary>
    public async Task PollOnceAsync(string serial, string deviceId, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _resetRequested, 0) == 1) _detectors.Clear();

        var settings = _settings.Current;
        var now = _time.GetUtcNow();
        var folders = settings.PhoneFolders
            .Where(f => !_missingUntil.TryGetValue(f, out var until) || now >= until)
            .ToList();
        if (folders.Count == 0) return;

        var listings = await _adb.ListFoldersAsync(serial, folders, cancellationToken).ConfigureAwait(false);
        foreach (var listing in listings)
        {
            if (listing.Exists) _missingUntil.Remove(listing.Folder);
            else _missingUntil[listing.Folder] = now + TimeSpan.FromSeconds(settings.Advanced.MissingFolderRecheckSeconds);
        }

        if (!_detectors.TryGetValue(deviceId, out var detector))
        {
            var downloadExisting = settings.DownloadExistingOnFirstConnect && !_tracker.HasHistory(deviceId);
            detector = _detectors[deviceId] = new ScreenshotDetector(downloadExisting);
        }

        var detection = detector.Observe(listings, f => _tracker.Contains(deviceId, f));
        if (detection.Baseline.Count > 0)
        {
            foreach (var file in detection.Baseline) _tracker.Add(deviceId, file);
            _logger.LogInformation("Baseline for {DeviceId}: {Count} existing screenshots ignored", deviceId, detection.Baseline.Count);
        }

        var saved = new List<SavedScreenshot>();
        try
        {
            var folder = _saveLocation.Resolve(settings);
            foreach (var file in detection.Ready)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var started = _time.GetTimestamp();
                try
                {
                    var path = await _downloader.DownloadAsync(serial, file, folder, cancellationToken).ConfigureAwait(false);
                    _tracker.Add(deviceId, file, path);
                    Persist();
                    saved.Add(new(path, file));
                    _logger.LogInformation("Downloaded {RemotePath} from {Serial} to {LocalPath} ({Bytes} bytes) in {DurationMs}ms",
                        file.Path, serial, path, file.Size, (long)_time.GetElapsedTime(started).TotalMilliseconds);
                }
                catch (Exception ex) when (ex is AdbException or IOException or UnauthorizedAccessException)
                {
                    // The file stays unhandled, so the next successful poll retries it.
                    Report("download " + file.Path, ex, "Download of {RemotePath} failed; it will be retried", file.Path);
                    if (ex is not AdbException) Problem?.Invoke($"Could not save {file.Name} to {folder}: {ex.Message}");
                }
            }

            if (listings.All(l => l.Complete) && folders.Count == settings.PhoneFolders.Count)
                _tracker.Prune(deviceId, listings.SelectMany(l => l.Files), settings.Advanced.ProcessedEntriesPerDevice);
            Persist();
        }
        finally
        {
            // Screenshots already saved are announced even if a later one was interrupted.
            if (saved.Count > 0 && Arrived is { } arrived)
                await arrived(saved, cancellationToken.IsCancellationRequested ? CancellationToken.None : cancellationToken)
                    .ConfigureAwait(false);
        }
    }

    private async Task MonitorAsync(string serial, string deviceId, CancellationToken cancellationToken)
    {
        if (_detectors.TryGetValue(deviceId, out var existing)) existing.ResetCandidates();
        _missingUntil.Clear();

        var interval = TimeSpan.FromSeconds(_settings.Current.PollIntervalSeconds);
        _logger.LogInformation("Monitoring {Serial} every {IntervalSeconds}s", serial, interval.TotalSeconds);
        using var timer = new PeriodicTimer(interval, _time);
        do
        {
            try
            {
                await PollOnceAsync(serial, deviceId, cancellationToken).ConfigureAwait(false);
            }
            catch (AdbException ex)
            {
                detectorReset();
                Report("poll " + ex.Failure, ex, "Polling {Serial} failed", serial);
                // Let the connection manager verify the device state.
                if (ex.Failure != AdbFailure.CommandFailed) _connection.DevicesChanged();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                detectorReset();
                Report("poll " + ex.GetType().Name, ex, "Polling {Serial} failed unexpectedly", serial);
            }
        }
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));

        void detectorReset()
        {
            if (_detectors.TryGetValue(deviceId, out var detector)) detector.ResetCandidates();
        }
    }

    private void Persist()
    {
        try
        {
            _tracker.Save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Report("save processed", ex, "Could not save the processed-file list; {Reason}", "it will be retried");
        }
    }

    private void CleanUpLeftovers()
    {
        try
        {
            _downloader.CleanUp(_saveLocation.Resolve(_settings.Current));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not remove leftover temporary files");
        }
    }

    private void Report(string key, Exception exception, string message, string argument)
    {
        if (!_errors.ShouldEmit(key, out var suppressed)) return;
#pragma warning disable CA2254 // The templates are constants passed by the callers above.
        _logger.LogWarning(exception, message + " ({Suppressed} identical errors suppressed)", argument, suppressed);
#pragma warning restore CA2254
    }

    private void Restart()
    {
        lock (_gate)
        {
            _session?.Cancel();
            if (_changed.CurrentCount == 0) _changed.Release();
        }
    }
}
