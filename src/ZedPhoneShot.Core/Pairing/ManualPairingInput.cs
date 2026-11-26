using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace ZedPhoneShot.Core.Pairing;

/// <param name="PairEndpoint">Null when the phone is already paired.</param>
public sealed record ManualPairingRequest(string? PairEndpoint, string? Code, string ConnectEndpoint)
{
    public override string ToString() => $"pair {PairEndpoint ?? "-"}, connect {ConnectEndpoint}";
}

/// <summary>Validates what the user typed before any command runs.</summary>
public static class ManualPairingInput
{
    public static (ManualPairingRequest? Request, IReadOnlyList<string> Errors) Validate(
        string? pairEndpoint, string? code, string? connectEndpoint)
    {
        var errors = new List<string>();
        var pair = (pairEndpoint ?? "").Trim();
        var digits = (code ?? "").Trim().Replace(" ", "");
        var connect = (connectEndpoint ?? "").Trim();

        if (pair.Length > 0 || digits.Length > 0)
        {
            if (!TryParseEndpoint(pair, out pair))
                errors.Add("Pairing address must be IP:PORT, for example 192.168.1.20:37123.");
            if (digits.Length != 6 || !digits.All(char.IsAsciiDigit))
                errors.Add("The pairing code is the 6 digits shown on the phone.");
        }

        if (!TryParseEndpoint(connect, out connect))
            errors.Add("Connection address must be IP:PORT, as shown on the Wireless debugging screen.");

        return errors.Count > 0
            ? (null, errors)
            : (new ManualPairingRequest(pair.Length > 0 ? pair : null, digits.Length > 0 ? digits : null, connect), errors);
    }

    /// <summary>Accepts a dotted IPv4 address or a bracketed IPv6 address, followed by a port.</summary>
    public static bool TryParseEndpoint(string text, out string endpoint)
    {
        endpoint = text;
        var colon = text.LastIndexOf(':');
        if (colon <= 0 ||
            !int.TryParse(text.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535)
            return false;

        var host = text[..colon];
        var bracketed = host.Length > 2 && host[0] == '[' && host[^1] == ']';
        if (!IPAddress.TryParse(bracketed ? host[1..^1] : host, out var address)) return false;

        // IPAddress also accepts shorthand such as "1" or "10.1"; require all four numbers.
        var valid = bracketed
            ? address.AddressFamily == AddressFamily.InterNetworkV6
            : address.AddressFamily == AddressFamily.InterNetwork && host == address.ToString();
        if (valid) endpoint = $"{host}:{port}";
        return valid;
    }

    public static string HostOf(string endpoint) =>
        endpoint[..Math.Max(0, endpoint.LastIndexOf(':'))].Trim('[', ']');
}
