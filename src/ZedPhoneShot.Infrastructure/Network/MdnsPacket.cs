using System.Text;
using ZedPhoneShot.Core.Adb;

namespace ZedPhoneShot.Infrastructure.Network;

/// <summary>
/// The small part of DNS needed to find ADB's wireless debugging services: build a query, and read the SRV
/// records of a reply. Replies come from the network, so every length and pointer is checked.
/// </summary>
public static class MdnsPacket
{
    private const int HeaderLength = 12;
    private const ushort TypePtr = 12;
    private const ushort TypeSrv = 33;

    /// <summary>Class IN with the bit that asks for a reply sent only to us.</summary>
    private const ushort UnicastResponseClass = 0x8001;

    private static readonly string[] ServiceTypes = [MdnsService.PairingType, MdnsService.ConnectType];

    public static byte[] BuildQuery(string serviceType)
    {
        var packet = new List<byte>(new byte[HeaderLength]) { [5] = 1 }; // one question
        foreach (var label in (serviceType + ".local").Split('.'))
        {
            packet.Add((byte)label.Length);
            packet.AddRange(Encoding.ASCII.GetBytes(label));
        }

        packet.Add(0);
        AddUInt16(packet, TypePtr);
        AddUInt16(packet, UnicastResponseClass);
        return [.. packet];
    }

    /// <summary>
    /// The ADB services announced in a reply. The sender's own address is used, so a reply cannot direct the
    /// app to some other machine. Anything malformed yields no services.
    /// </summary>
    public static IReadOnlyList<MdnsService> ParseServices(ReadOnlySpan<byte> packet, string senderAddress)
    {
        var services = new List<MdnsService>();
        if (packet.Length < HeaderLength || (packet[2] & 0x80) == 0) return services; // not a response

        var questions = ReadUInt16(packet, 4);
        var records = ReadUInt16(packet, 6) + ReadUInt16(packet, 8) + ReadUInt16(packet, 10);
        var offset = HeaderLength;

        for (var i = 0; i < questions; i++)
        {
            if (!TryReadName(packet, ref offset, out _)) return services;
            offset += 4;
        }

        for (var i = 0; i < records; i++)
        {
            if (!TryReadName(packet, ref offset, out var labels) || offset + 10 > packet.Length) break;
            var type = ReadUInt16(packet, offset);
            var timeToLive = (uint)(ReadUInt16(packet, offset + 4) << 16 | ReadUInt16(packet, offset + 6));
            var length = ReadUInt16(packet, offset + 8);
            offset += 10;
            if (offset + length > packet.Length) break;

            // A time to live of zero announces that the service is going away.
            if (type == TypeSrv && length >= 7 && timeToLive > 0 && TrySplit(labels, out var instance, out var serviceType))
            {
                var port = ReadUInt16(packet, offset + 4);
                if (port > 0) services.Add(new MdnsService(instance, serviceType, senderAddress, port));
            }

            offset += length;
        }

        return services.Distinct().ToList();
    }

    private static bool TrySplit(List<string> labels, out string instance, out string serviceType)
    {
        instance = serviceType = "";
        // instance... , "_adb-tls-xxx", "_tcp", "local"
        if (labels.Count < 4 || !labels[^1].Equals("local", StringComparison.OrdinalIgnoreCase)) return false;
        var type = $"{labels[^3]}.{labels[^2]}";
        var known = ServiceTypes.FirstOrDefault(t => t.Equals(type, StringComparison.OrdinalIgnoreCase));
        if (known is null) return false;
        instance = string.Join('.', labels.Take(labels.Count - 3));
        serviceType = known;
        return true;
    }

    /// <summary>Reads a possibly compressed name, leaving <paramref name="offset"/> just after it.</summary>
    private static bool TryReadName(ReadOnlySpan<byte> packet, ref int offset, out List<string> labels)
    {
        labels = [];
        var position = offset;
        int? afterName = null;
        var total = 0;

        while (true)
        {
            if (position >= packet.Length) return false;
            int length = packet[position];

            if ((length & 0xC0) == 0xC0)
            {
                if (position + 1 >= packet.Length) return false;
                var target = (length & 0x3F) << 8 | packet[position + 1];
                afterName ??= position + 2;
                // Pointers may only go backwards, which rules out loops.
                if (target >= position) return false;
                position = target;
                continue;
            }

            if ((length & 0xC0) != 0) return false;
            if (length == 0)
            {
                offset = afterName ?? position + 1;
                return true;
            }

            total += length + 1;
            if (total > 255 || position + 1 + length > packet.Length) return false;
            labels.Add(Encoding.UTF8.GetString(packet.Slice(position + 1, length)));
            position += 1 + length;
        }
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> packet, int offset) =>
        (ushort)(packet[offset] << 8 | packet[offset + 1]);

    private static void AddUInt16(List<byte> packet, ushort value)
    {
        packet.Add((byte)(value >> 8));
        packet.Add((byte)value);
    }
}
