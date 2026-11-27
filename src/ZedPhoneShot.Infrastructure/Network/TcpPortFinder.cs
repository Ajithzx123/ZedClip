using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using ZedPhoneShot.Core.Configuration;
using ZedPhoneShot.Core.Connection;

namespace ZedPhoneShot.Infrastructure.Network;

/// <summary>
/// Tries to open TCP connections to one private address. Nothing is sent on a connection; it is closed at once.
/// </summary>
public sealed class TcpPortFinder(ISettingsService settings, ILogger<TcpPortFinder> logger) : IPortFinder
{
    /// <summary>A phone has a handful of listening ports at most; more means the answers cannot be trusted.</summary>
    private const int MaxResults = 10;

    /// <summary>SIO_TCP_INITIAL_RTO.</summary>
    private const int InitialRtoControl = unchecked((int)0x98000011);

    // TCP_INITIAL_RTO_PARAMETERS: a 1000 ms round trip estimate and no SYN retransmissions. Without this
    // Windows retries a refused connection for about two seconds, and a search would take minutes.
    private static readonly byte[] NoRetransmissions = [0xE8, 0x03, 0xFE, 0x00];

    public async Task<IReadOnlyList<int>> FindOpenPortsAsync(string host, CancellationToken cancellationToken)
    {
        if (!IPAddress.TryParse(host, out var address) || !IsLocal(address))
        {
            logger.LogDebug("Not searching {Address}: it is not a private network address", host);
            return [];
        }

        var advanced = settings.Current.Advanced;
        var first = advanced.PortSearchFirstPort;
        var timeout = TimeSpan.FromMilliseconds(advanced.PortSearchProbeMilliseconds);
        var open = new ConcurrentBag<int>();
        var started = Stopwatch.GetTimestamp();

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(advanced.PortSearchMaxSeconds));
        try
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(first, advanced.PortSearchLastPort - first + 1),
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = advanced.PortSearchConcurrency, CancellationToken = limit.Token,
                },
                async (port, token) =>
                {
                    if (await IsOpenAsync(address, port, timeout, token).ConfigureAwait(false)) open.Add(port);
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("The port search of {Address} reached its time limit", host);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var result = open.Order().Take(MaxResults).ToList();
        logger.LogInformation("Port search of {Address} found {Count} open ports in {DurationMs}ms",
            host, open.Count, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return result;
    }

    /// <summary>Private, link-local and loopback IPv4 addresses. Nothing on the internet is ever searched.</summary>
    internal static bool IsLocal(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = address.GetAddressBytes();
        return b[0] is 10 or 127 ||
               (b[0] == 172 && b[1] is >= 16 and <= 31) ||
               (b[0] == 192 && b[1] == 168) ||
               (b[0] == 169 && b[1] == 254);
    }

    private async Task<bool> IsOpenAsync(IPAddress address, int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            socket.IOControl(InitialRtoControl, NoRetransmissions, null);
            limit.CancelAfter(timeout);
            await socket.ConnectAsync(address, port, limit.Token).ConfigureAwait(false);
            return true;
        }
        catch (SocketException)
        {
            return false; // Closed, the normal case.
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false; // No answer in time.
        }
    }
}
