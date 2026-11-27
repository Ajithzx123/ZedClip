using Microsoft.Extensions.Logging;

namespace ZedPhoneShot.Core.State;

public enum ConnectionState
{
    AdbNotFound, NoDevice, Pairing, Connecting, Connected, Unauthorized, Offline, Reconnecting, Suspended, Error,
}

/// <param name="Detail">A user-facing explanation, always set for <see cref="ConnectionState.Error"/>.</param>
public sealed record ConnectionStatus(
    ConnectionState State,
    string? Detail = null,
    string? DeviceId = null,
    string? Model = null,
    string? Serial = null);

/// <summary>
/// Explicit connection states and transitions. It is not thread safe: it has a single owner,
/// the connection manager's command loop.
/// </summary>
public sealed class ConnectionStateMachine(ILogger logger)
{
    private static readonly Dictionary<ConnectionState, ConnectionState[]> Allowed = new()
    {
        [ConnectionState.AdbNotFound] = [ConnectionState.NoDevice, ConnectionState.Suspended, ConnectionState.Error],
        [ConnectionState.NoDevice] = AllExcept(),
        // Leaving pairing, the state is whatever the phone's real state turns out to be.
        [ConnectionState.Pairing] = AllExcept(),
        [ConnectionState.Connecting] = AllExcept(),
        [ConnectionState.Connected] = AllExcept(),
        [ConnectionState.Unauthorized] = AllExcept(),
        [ConnectionState.Offline] = AllExcept(),
        [ConnectionState.Reconnecting] = AllExcept(),
        // After sleep nothing is assumed: the device must be verified again before it counts as connected.
        [ConnectionState.Suspended] = [ConnectionState.AdbNotFound, ConnectionState.NoDevice, ConnectionState.Connecting],
        [ConnectionState.Error] = AllExcept(),
    };

    public ConnectionStatus Current { get; private set; } = new(ConnectionState.NoDevice);

    /// <summary>Raised with the previous and new status.</summary>
    public event Action<ConnectionStatus, ConnectionStatus>? Changed;

    public static bool CanTransition(ConnectionState from, ConnectionState to) =>
        from == to || Allowed[from].Contains(to);

    public bool TryTransition(ConnectionStatus next)
    {
        var previous = Current;
        if (next == previous) return true;
        if (!CanTransition(previous.State, next.State))
        {
            logger.LogWarning("Rejected connection state transition {From} -> {To}", previous.State, next.State);
            return false;
        }

        Current = next;
        // Only the detail text changes on every reconnect attempt; that must not fill the log for weeks.
        logger.Log(previous.State == next.State ? LogLevel.Debug : LogLevel.Information,
            "Connection state {From} -> {To} (device {Serial}): {Detail}",
            previous.State, next.State, next.Serial ?? next.DeviceId, next.Detail);
        Changed?.Invoke(previous, next);
        return true;
    }

    private static ConnectionState[] AllExcept(params ConnectionState[] excluded) =>
        Enum.GetValues<ConnectionState>().Except(excluded).ToArray();
}
