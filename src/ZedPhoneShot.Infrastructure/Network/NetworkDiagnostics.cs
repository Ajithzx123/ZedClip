using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using ZedPhoneShot.Core.Diagnostics;

namespace ZedPhoneShot.Infrastructure.Network;

public interface INetworkInspector
{
    /// <summary>Active IPv4 networks, including a Mobile Hotspot hosted by this PC.</summary>
    IReadOnlyList<LocalNetwork> GetNetworks();
}

public sealed partial class NetworkInspector(ILogger<NetworkInspector> logger) : INetworkInspector
{
    private static readonly Guid NetworkListManager = new("DCB00C01-570F-4A9B-8D69-199FDBA5723B");

    public IReadOnlyList<LocalNetwork> GetNetworks()
    {
        var categories = ReadCategories();
        var networks = new List<LocalNetwork>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

            var category = Guid.TryParse(adapter.Id, out var id) && categories.TryGetValue(id, out var found)
                ? found
                : NetworkCategory.Unknown;

            foreach (var address in adapter.GetIPProperties().UnicastAddresses)
            {
                if (address.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var text = address.Address.ToString();
                if (text.StartsWith("169.254.", StringComparison.Ordinal)) continue;

                networks.Add(new LocalNetwork(
                    adapter.Name, text, address.PrefixLength, category,
                    IsVpn(adapter.NetworkInterfaceType, adapter.Name, adapter.Description),
                    IsHotspot(adapter.Description)));
            }
        }

        return networks;
    }

    internal static bool IsVpn(NetworkInterfaceType type, string name, string description) =>
        type is NetworkInterfaceType.Ppp or NetworkInterfaceType.Tunnel ||
        VpnName().IsMatch(name) || VpnName().IsMatch(description);

    internal static bool IsHotspot(string description) =>
        description.Contains("Wi-Fi Direct Virtual Adapter", StringComparison.OrdinalIgnoreCase);

    /// <summary>Windows network profiles by adapter, readable without administrator rights.</summary>
    private Dictionary<Guid, NetworkCategory> ReadCategories()
    {
        var result = new Dictionary<Guid, NetworkCategory>();
        object? manager = null;
        try
        {
            var type = Type.GetTypeFromCLSID(NetworkListManager);
            manager = type is null ? null : Activator.CreateInstance(type);
            if (manager is null) return result;

            var connections = ((INetworkListManager)manager).GetNetworkConnections();
            while (connections.Next(1, out var connection, out var fetched) == 0 && fetched == 1)
            {
                result[connection.GetAdapterId()] = connection.GetNetwork().GetCategory() switch
                {
                    0 => NetworkCategory.Public,
                    1 => NetworkCategory.Private,
                    2 => NetworkCategory.Domain,
                    _ => NetworkCategory.Unknown,
                };
                Marshal.ReleaseComObject(connection);
            }

            Marshal.ReleaseComObject(connections);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or ArgumentException
                                       or NotSupportedException or System.Reflection.TargetInvocationException)
        {
            logger.LogWarning(ex, "Could not read the Windows network profiles");
        }
        finally
        {
            if (manager is not null && Marshal.IsComObject(manager)) Marshal.ReleaseComObject(manager);
        }

        return result;
    }

    [GeneratedRegex(@"VPN|WireGuard|Wintun|TAP-|\bTAP\b|\bTUN\b|AnyConnect|Fortinet|FortiClient|ZeroTier|Tailscale|PANGP|Juniper|SonicWall|NordLynx",
        RegexOptions.IgnoreCase)]
    private static partial Regex VpnName();
}

/// <summary>Explains a failure. Run only after something has failed, never continuously.</summary>
public sealed class NetworkDiagnostics(INetworkInspector inspector, ILogger<NetworkDiagnostics> logger) : IConnectionDiagnostics
{
    public async Task<Diagnosis> DiagnoseAsync(FailureFacts facts, CancellationToken cancellationToken)
    {
        IReadOnlyList<LocalNetwork> networks = [];
        try
        {
            networks = await Task.Run(inspector.GetNetworks, cancellationToken).ConfigureAwait(false);
        }
        catch (NetworkInformationException ex)
        {
            logger.LogWarning(ex, "Could not read the network adapters");
        }

        var diagnosis = FailureClassifier.Classify(facts, networks);
        logger.LogDebug("Diagnosed {Operation} failure as {Kind}: {Message}", facts.Operation, diagnosis.Kind, diagnosis.Message);
        return diagnosis;
    }
}
