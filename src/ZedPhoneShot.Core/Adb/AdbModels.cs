namespace ZedPhoneShot.Core.Adb;

public enum AdbDeviceState { Device, Offline, Unauthorized, Authorizing, Connecting, Other }

public enum AdbTransport { Usb, Tcp, Mdns, Emulator }

public sealed record AdbDevice(
    string Serial,
    AdbDeviceState State,
    string? Product = null,
    string? Model = null,
    string? Device = null,
    string? TransportId = null)
{
    public AdbTransport Transport => AdbSerial.Classify(Serial);
}

public static class AdbSerial
{
    public static AdbTransport Classify(string serial)
    {
        if (serial.Contains("._adb", StringComparison.Ordinal)) return AdbTransport.Mdns;
        if (serial.StartsWith("emulator-", StringComparison.Ordinal)) return AdbTransport.Emulator;
        var colon = serial.LastIndexOf(':');
        return colon > 0 && int.TryParse(serial.AsSpan(colon + 1), out var port) && port is > 0 and <= 65535
            ? AdbTransport.Tcp
            : AdbTransport.Usb;
    }

    public static bool IsWireless(string serial) => Classify(serial) is AdbTransport.Tcp or AdbTransport.Mdns;
}

public sealed record MdnsService(string InstanceName, string ServiceType, string Address, int Port)
{
    public const string PairingType = "_adb-tls-pairing._tcp";
    public const string ConnectType = "_adb-tls-connect._tcp";

    public string Endpoint => Address.Contains(':') ? $"[{Address}]:{Port}" : $"{Address}:{Port}";
}

public enum ConnectOutcome { Connected, AlreadyConnected, Refused, TimedOut, Unreachable, AuthenticationFailed, Failed }

public sealed record ConnectResult(ConnectOutcome Outcome, string Message)
{
    public bool Succeeded => Outcome is ConnectOutcome.Connected or ConnectOutcome.AlreadyConnected;
}

public enum PairOutcome { Paired, WrongCodeOrRejected, Refused, TimedOut, Unreachable, Failed }

public sealed record PairResult(PairOutcome Outcome, string Message, string? Guid = null)
{
    public bool Succeeded => Outcome == PairOutcome.Paired;
}

public sealed record RemoteFile(string Path, long Size, long ModifiedUnixSeconds)
{
    public string Name => Path[(Path.LastIndexOf('/') + 1)..];
}

/// <summary>
/// One folder's result. <see cref="Complete"/> is false when the phone could not list every file,
/// so the absence of a file proves nothing.
/// </summary>
public sealed record FolderListing(string Folder, bool Exists, bool Complete, IReadOnlyList<RemoteFile> Files);
