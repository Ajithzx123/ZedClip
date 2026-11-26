namespace ZedPhoneShot.Core.Common;

/// <summary>Walks a list of delays and then repeats the last one until reset.</summary>
public sealed class Backoff
{
    private readonly IReadOnlyList<double> _seconds;

    public Backoff(IReadOnlyList<double> seconds)
    {
        if (seconds.Count == 0) throw new ArgumentException("At least one delay is required.", nameof(seconds));
        _seconds = seconds;
    }

    public int Attempts { get; private set; }

    public TimeSpan Next()
    {
        var delay = _seconds[Math.Min(Attempts, _seconds.Count - 1)];
        if (Attempts < int.MaxValue) Attempts++;
        return TimeSpan.FromSeconds(delay);
    }

    public void Reset() => Attempts = 0;
}
