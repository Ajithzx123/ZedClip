using System.Net;
using System.Net.Sockets;

namespace ZedPhoneShot.Core.Diagnostics;

public static class Subnet
{
    public static bool IsIpv4(string address) =>
        IPAddress.TryParse(address, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetwork;

    public static bool Contains(LocalNetwork network, string address)
    {
        if (!IsIpv4(address) || !IsIpv4(network.Address) || network.PrefixLength is < 1 or > 32) return false;
        var mask = uint.MaxValue << (32 - network.PrefixLength);
        return (ToUInt(address) & mask) == (ToUInt(network.Address) & mask);
    }

    private static uint ToUInt(string address)
    {
        var b = IPAddress.Parse(address).GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }
}
