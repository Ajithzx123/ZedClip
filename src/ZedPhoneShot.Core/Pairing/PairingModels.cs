using System.Security.Cryptography;
using ZedPhoneShot.Core.Configuration;
using ZedPhoneShot.Core.Diagnostics;

namespace ZedPhoneShot.Core.Pairing;

/// <summary>
/// The one-time secrets of a QR pairing session. They live only in memory: they are never saved, and
/// <see cref="ToString"/> hides the password.
/// </summary>
public sealed class PairingCredentials(string serviceName, string password)
{
    public string ServiceName { get; } = serviceName;
    public string Password { get; private set; } = password;

    /// <summary>The text Android's "Pair device with QR code" expects.</summary>
    public string QrPayload => $"WIFI:T:ADB;S:{ServiceName};P:{Password};;";

    /// <summary>Drops the reference to the password once the session is over.</summary>
    public void Clear() => Password = "";

    public override string ToString() => ServiceName;
}

public sealed class PairingCredentialGenerator
{
    // Letters and digits only, so nothing needs escaping in the QR payload.
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    public PairingCredentials Create() => new(
        "studio-" + RandomNumberGenerator.GetString(Alphabet, 10),
        RandomNumberGenerator.GetString(Alphabet, 12));
}

public enum PairingStage { WaitingForScan, PhoneFound, Pairing, Connecting, Connected, Failed, Expired, Cancelled, Busy }

public sealed record PairingProgress(PairingStage Stage, string Message);

/// <param name="Failure">The classified cause when pairing did not succeed.</param>
public sealed record PairingOutcome(PairingStage Stage, string Message, FailureKind? Failure = null)
{
    public bool Succeeded => Stage == PairingStage.Connected;
}

/// <summary>The part of connection management that pairing needs.</summary>
public interface IPairingHost
{
    /// <summary>Pauses reconnection and shows the pairing state.</summary>
    void BeginPairing();

    /// <summary>Leaves the pairing state, selecting <paramref name="paired"/> if pairing succeeded.</summary>
    void EndPairing(SelectedDevice? paired);
}
