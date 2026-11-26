using ZedPhoneShot.Core.Adb;

namespace ZedPhoneShot.Core.Connection;

/// <summary>
/// The stable identity is the phone's hardware serial number. Android embeds it in its wireless
/// debugging service names: "adb-&lt;serial&gt;-&lt;random&gt;".
/// </summary>
public static class DeviceIdentity
{
    public static bool InstanceMatches(string instanceName, string id) =>
        instanceName == $"adb-{id}" || instanceName.StartsWith($"adb-{id}-", StringComparison.Ordinal);

    /// <summary>The identity readable from a serial alone: USB serials and mDNS serials, but not IP:PORT.</summary>
    public static string? FromSerial(string serial)
    {
        switch (AdbSerial.Classify(serial))
        {
            case AdbTransport.Usb:
                return serial;
            case AdbTransport.Mdns when serial.StartsWith("adb-", StringComparison.Ordinal):
                var instance = serial[4..serial.IndexOf("._adb", StringComparison.Ordinal)];
                var dash = instance.LastIndexOf('-');
                return dash > 0 ? instance[..dash] : instance;
            default:
                return null;
        }
    }
}
