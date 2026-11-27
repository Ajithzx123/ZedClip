namespace ZedPhoneShot.Core.Connection;

/// <summary>
/// Looks for the wireless debugging port of a phone whose address is known but whose port has changed and is not
/// being announced.
/// </summary>
public interface IPortFinder
{
    /// <summary>Open TCP ports of <paramref name="host"/> within the configured range.</summary>
    Task<IReadOnlyList<int>> FindOpenPortsAsync(string host, CancellationToken cancellationToken);
}
