using ZedClip.Core.Adb;

namespace ZedClip.Core.Screenshots;

/// <param name="LocalPath">Where the file was saved; null if it was only recorded as already there.</param>
public sealed record ProcessedEntry(string Path, long Size, long Modified, DateTimeOffset RecordedAt, string? LocalPath = null);

public sealed record ProcessedData
{
    /// <summary>Entries per device stable identity.</summary>
    public Dictionary<string, List<ProcessedEntry>> Devices { get; init; } = new();

    public string? LastDownloadedPath { get; init; }
}

public interface IProcessedStore
{
    ProcessedData Load();

    /// <summary>Writes atomically.</summary>
    void Save(ProcessedData data);
}

/// <summary>Remembers which phone files are already handled, so none is downloaded twice.</summary>
public sealed class ProcessedFileTracker
{
    private readonly IProcessedStore _store;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, Dictionary<(string, long, long), ProcessedEntry>> _devices = new();
    private string? _lastDownloadedPath;
    private bool _dirty;

    public ProcessedFileTracker(IProcessedStore store, TimeProvider time)
    {
        _store = store;
        _time = time;
        var data = store.Load();
        _lastDownloadedPath = data.LastDownloadedPath;
        foreach (var (device, entries) in data.Devices)
        {
            var map = _devices[device] = new();
            foreach (var entry in entries) map[(entry.Path, entry.Size, entry.Modified)] = entry;
        }
    }

    public string? LastDownloadedPath
    {
        get { lock (_gate) return _lastDownloadedPath; }
    }

    public bool HasHistory(string deviceId)
    {
        lock (_gate) return _devices.TryGetValue(deviceId, out var map) && map.Count > 0;
    }

    public bool Contains(string deviceId, RemoteFile file)
    {
        lock (_gate) return _devices.TryGetValue(deviceId, out var map) && map.ContainsKey(Key(file));
    }

    public int Count(string deviceId)
    {
        lock (_gate) return _devices.TryGetValue(deviceId, out var map) ? map.Count : 0;
    }

    public void Add(string deviceId, RemoteFile file, string? localPath = null)
    {
        lock (_gate)
        {
            if (!_devices.TryGetValue(deviceId, out var map)) map = _devices[deviceId] = new();
            if (map.TryAdd(Key(file), new(file.Path, file.Size, file.ModifiedUnixSeconds, _time.GetUtcNow()))) _dirty = true;
            if (localPath is not null)
            {
                map[Key(file)] = map[Key(file)] with { LocalPath = localPath };
                _lastDownloadedPath = localPath;
                _dirty = true;
            }
        }
    }

    /// <summary>Where this phone file was saved, if it was.</summary>
    public string? LocalPathOf(string deviceId, RemoteFile file)
    {
        lock (_gate)
        {
            return _devices.TryGetValue(deviceId, out var map) && map.TryGetValue(Key(file), out var entry)
                ? entry.LocalPath
                : null;
        }
    }

    /// <summary>
    /// Drops the oldest entries beyond <paramref name="keep"/>, but never one whose file is still on the phone,
    /// which would be downloaded again. Pass only the result of a complete listing.
    /// </summary>
    public void Prune(string deviceId, IEnumerable<RemoteFile> present, int keep)
    {
        lock (_gate)
        {
            if (!_devices.TryGetValue(deviceId, out var map) || map.Count <= keep) return;
            var onPhone = present.Select(Key).ToHashSet();
            var removable = map
                .Where(p => !onPhone.Contains(p.Key))
                .OrderBy(p => p.Value.RecordedAt).ThenBy(p => p.Value.Modified)
                .Take(map.Count - keep)
                .Select(p => p.Key)
                .ToList();
            foreach (var key in removable) map.Remove(key);
            _dirty |= removable.Count > 0;
        }
    }

    /// <summary>Persists changes. Throws if the file cannot be written; the changes stay pending.</summary>
    public void Save()
    {
        lock (_gate)
        {
            if (!_dirty) return;
            _store.Save(new ProcessedData
            {
                Devices = _devices.ToDictionary(d => d.Key, d => d.Value.Values.OrderBy(e => e.RecordedAt).ToList()),
                LastDownloadedPath = _lastDownloadedPath,
            });
            _dirty = false;
        }
    }

    private static (string, long, long) Key(RemoteFile file) => (file.Path, file.Size, file.ModifiedUnixSeconds);
}
