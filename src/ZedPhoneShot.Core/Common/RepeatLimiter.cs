namespace ZedPhoneShot.Core.Common;

/// <summary>
/// Lets the first occurrence of a message through, suppresses identical ones for a window,
/// then reports how many were suppressed. Bounded, so it cannot grow over weeks of running.
/// </summary>
public sealed class RepeatLimiter(TimeProvider time, Func<TimeSpan> window, int capacity = 256)
{
    private readonly Dictionary<string, (DateTimeOffset Since, int Suppressed)> _seen = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public bool ShouldEmit(string key, out int suppressedSinceLast)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            if (_seen.TryGetValue(key, out var entry) && now - entry.Since < window())
            {
                _seen[key] = (entry.Since, entry.Suppressed + 1);
                suppressedSinceLast = 0;
                return false;
            }

            suppressedSinceLast = entry.Suppressed;
            if (_seen.Count >= capacity && !_seen.ContainsKey(key))
                _seen.Remove(_seen.MinBy(p => p.Value.Since).Key);
            _seen[key] = (now, 0);
            return true;
        }
    }

    public void Reset()
    {
        lock (_gate) _seen.Clear();
    }
}
