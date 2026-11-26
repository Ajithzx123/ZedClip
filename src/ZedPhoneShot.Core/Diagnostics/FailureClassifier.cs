using ZedPhoneShot.Core.Adb;

namespace ZedPhoneShot.Core.Diagnostics;

public enum FailureKind
{
    MdnsBlind, PairingServiceNotFound, PairingRejected, ConnectionRefused, ConnectionTimedOutSameSubnet,
    DifferentSubnet, Unauthorized, AdbConflict, DeviceNotFound, Unknown,
}

public enum NetworkCategory { Unknown, Public, Private, Domain }

/// <param name="IsHotspot">The adapter hosts this PC's Mobile Hotspot, where the phone is a direct client.</param>
public sealed record LocalNetwork(
    string AdapterName, string Address, int PrefixLength, NetworkCategory Category, bool IsVpn, bool IsHotspot);

public enum FailedOperation { Connect, Pair, Discover, PairingDiscovery, Adb }

/// <param name="PhoneAddress">The phone's last known IP address, if any.</param>
/// <param name="MdnsServiceCount">Services adb can currently see; null when it was not or could not be checked.</param>
public sealed record FailureFacts(
    FailedOperation Operation,
    ConnectOutcome? Connect = null,
    PairOutcome? Pair = null,
    AdbDeviceState? DeviceState = null,
    string? PhoneAddress = null,
    int? MdnsServiceCount = null,
    AdbFailure? Adb = null);

public sealed record Diagnosis(FailureKind Kind, string Message);

public interface IConnectionDiagnostics
{
    /// <summary>Gathers network facts and explains a failure. Only called after something has failed.</summary>
    Task<Diagnosis> DiagnoseAsync(FailureFacts facts, CancellationToken cancellationToken);
}

/// <summary>Turns facts about a failure into one specific, actionable message.</summary>
public static class FailureClassifier
{
    public static Diagnosis Classify(FailureFacts facts, IReadOnlyList<LocalNetwork> networks)
    {
        if (facts.DeviceState is AdbDeviceState.Unauthorized)
            return new(FailureKind.Unauthorized, "The phone has not authorised this PC. Unlock it and accept the debugging prompt.");

        if (facts.Adb is AdbFailure.VersionConflict)
            return new(FailureKind.AdbConflict,
                "The ADB server was started by a different adb version. Choose the matching adb.exe in Settings.");

        var onSubnet = facts.PhoneAddress is { } address && networks.Any(n => !n.IsVpn && Subnet.Contains(n, address));
        var differentSubnet = facts.PhoneAddress is not null && networks.Count > 0 && !onSubnet &&
                              Subnet.IsIpv4(facts.PhoneAddress);
        var hotspot = networks.FirstOrDefault(n => n.IsHotspot);

        if (facts.Pair is PairOutcome.WrongCodeOrRejected)
            return new(FailureKind.PairingRejected,
                "Pairing was rejected. Check the 6-digit code, or open a new pairing screen on the phone.");

        if (facts.Connect is ConnectOutcome.AuthenticationFailed)
            return new(FailureKind.Unauthorized, "The phone refused this PC's key. Pair the phone with this PC again.");

        if (differentSubnet)
            return Decorate(new(FailureKind.DifferentSubnet,
                $"The phone ({facts.PhoneAddress}) is on a different network than this PC. " +
                "Connect both to the same Wi-Fi, or connect the phone to this PC's Mobile Hotspot."), networks);

        if (facts.Connect is ConnectOutcome.Refused || facts.Pair is PairOutcome.Refused)
            return Decorate(new(FailureKind.ConnectionRefused,
                "Connection refused. Wireless debugging is off on the phone, or its port changed."), networks);

        if (facts.Connect is ConnectOutcome.TimedOut or ConnectOutcome.Unreachable ||
            facts.Pair is PairOutcome.TimedOut or PairOutcome.Unreachable)
        {
            return Decorate(new(
                onSubnet ? FailureKind.ConnectionTimedOutSameSubnet : FailureKind.Unknown,
                onSubnet
                    ? "The phone did not answer although it is on the same network. It may be asleep or off Wi-Fi, " +
                      "or router client isolation (guest Wi-Fi) or a firewall is blocking it."
                    : "The phone did not answer. Check that it is on, on Wi-Fi, and that wireless debugging is enabled."), networks);
        }

        if (facts.Operation is FailedOperation.Discover or FailedOperation.PairingDiscovery && facts.MdnsServiceCount == 0)
        {
            var where = hotspot is null
                ? "the router, client isolation, a firewall or a VPN"
                : "this PC's Mobile Hotspot, Windows Firewall or a VPN";
            return Decorate(new(FailureKind.MdnsBlind,
                "Automatic discovery (mDNS) sees no devices at all, through ADB or ZedPhoneShot's own query. " +
                $"Keep the phone's screen on; otherwise it may be blocked by {where}. If it keeps happening, restart " +
                "the ADB server (adb kill-server, then adb start-server; this disconnects other ADB tools). " +
                "You can always use manual pairing with the IP address and port shown on the phone."), networks);
        }

        if (facts.Operation is FailedOperation.PairingDiscovery)
            return Decorate(new(FailureKind.PairingServiceNotFound,
                "The phone's pairing service was not found. The QR code may not have been scanned, or the phone is on another network."), networks);

        if (facts.Operation is FailedOperation.Discover)
            return Decorate(new(FailureKind.DeviceNotFound,
                "The phone was not found on the network. Check that wireless debugging is on and the phone is on the same Wi-Fi."), networks);

        return Decorate(new(FailureKind.Unknown, "The phone could not be reached. See the log for the adb output."), networks);
    }

    /// <summary>Adds the likely local causes: an active VPN or a Public network profile.</summary>
    private static Diagnosis Decorate(Diagnosis diagnosis, IReadOnlyList<LocalNetwork> networks)
    {
        var message = diagnosis.Message;
        var vpn = networks.FirstOrDefault(n => n.IsVpn);
        if (vpn is not null)
            message += $" A VPN adapter is active ({vpn.AdapterName}); it is a likely cause.";
        if (networks.Any(n => !n.IsVpn && n.Category == NetworkCategory.Public))
            message += " A network is set to Public in Windows, so the firewall may block discovery or adb on it.";
        return diagnosis with { Message = message };
    }
}
