using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using ZedPhoneShot.Core.Adb;
using ZedPhoneShot.Core.Configuration;

namespace ZedPhoneShot.Infrastructure.Network;

public interface IMdnsBrowser
{
    /// <summary>Asks the local networks for ADB's wireless debugging services.</summary>
    Task<IReadOnlyList<MdnsService>> BrowseAsync(CancellationToken cancellationToken);
}

/// <summary>
/// ZedPhoneShot's own mDNS query, used when adb's discovery lists nothing. It sends one-shot queries from an
/// ephemeral port on each local network and listens briefly. It needs no firewall rule of its own because
/// Windows lets replies to a multicast query back in.
/// </summary>
public sealed class MdnsBrowser(ISettingsService settings, ILogger<MdnsBrowser> logger) : IMdnsBrowser
{
    private static readonly IPEndPoint Multicast = new(IPAddress.Parse("224.0.0.251"), 5353);

    public async Task<IReadOnlyList<MdnsService>> BrowseAsync(CancellationToken cancellationToken)
    {
        List<IPAddress> addresses;
        try
        {
            addresses = LocalAddresses();
        }
        catch (NetworkInformationException ex)
        {
            logger.LogWarning(ex, "Could not read the network adapters for discovery");
            return [];
        }

        var window = TimeSpan.FromSeconds(settings.Current.Advanced.MdnsFallbackListenSeconds);
        var results = await Task.WhenAll(addresses.Select(a => QueryAsync(a, window, cancellationToken)))
            .ConfigureAwait(false);
        return results.SelectMany(r => r).Distinct().ToList();
    }

    private async Task<IReadOnlyList<MdnsService>> QueryAsync(IPAddress local, TimeSpan window, CancellationToken cancellationToken)
    {
        var services = new List<MdnsService>();
        try
        {
            using var client = new UdpClient(new IPEndPoint(local, 0));
            client.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.GetAddressBytes());

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(window);
            foreach (var type in new[] { MdnsService.PairingType, MdnsService.ConnectType })
                await client.SendAsync(MdnsPacket.BuildQuery(type), Multicast, limit.Token).ConfigureAwait(false);

            try
            {
                while (true)
                {
                    var reply = await client.ReceiveAsync(limit.Token).ConfigureAwait(false);
                    services.AddRange(MdnsPacket.ParseServices(reply.Buffer, reply.RemoteEndPoint.Address.ToString()));
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The listening window has closed.
            }
        }
        catch (SocketException ex)
        {
            logger.LogDebug(ex, "Discovery on {Address} failed", local);
        }

        return services;
    }

    /// <summary>IPv4 addresses of adapters that are up, including a hotspot; VPN adapters are skipped.</summary>
    private static List<IPAddress> LocalAddresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(a => a.OperationalStatus == OperationalStatus.Up &&
                    a.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                    a.SupportsMulticast &&
                    !NetworkInspector.IsVpn(a.NetworkInterfaceType, a.Name, a.Description))
        .SelectMany(a => a.GetIPProperties().UnicastAddresses)
        .Select(u => u.Address)
        .Where(a => a.AddressFamily == AddressFamily.InterNetwork &&
                    !a.ToString().StartsWith("169.254.", StringComparison.Ordinal))
        .ToList();
}
