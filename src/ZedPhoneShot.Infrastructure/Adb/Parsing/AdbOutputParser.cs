using System.Globalization;
using System.Text.RegularExpressions;
using ZedPhoneShot.Core.Adb;

namespace ZedPhoneShot.Infrastructure.Adb.Parsing;

/// <summary>Tolerant parsers for adb's human-readable output, whose spacing and wording vary between versions.</summary>
public static partial class AdbOutputParser
{
    public static Version? ParseVersion(string output)
    {
        var match = VersionLine().Match(output);
        if (match.Success && Version.TryParse(match.Groups[1].Value, out var version)) return version;
        // Very old releases print only the protocol version: usable, but too old for pairing.
        return output.Contains("Android Debug Bridge", StringComparison.OrdinalIgnoreCase) ? new Version(0, 0, 0) : null;
    }

    public static IReadOnlyList<AdbDevice> ParseDevices(string output)
    {
        var devices = new List<AdbDevice>();
        foreach (var line in Lines(output))
        {
            // "* daemon started successfully" and the header are not devices.
            if (line.StartsWith('*') || line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("adb", StringComparison.Ordinal) && line.Contains("server", StringComparison.Ordinal))
                continue;

            var match = DeviceLine().Match(line);
            if (!match.Success) continue;

            var properties = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var token in match.Groups["rest"].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                var colon = token.IndexOf(':');
                if (colon > 0) properties[token[..colon]] = token[(colon + 1)..];
            }

            var state = match.Groups["state"].Value switch
            {
                "device" => AdbDeviceState.Device,
                "offline" => AdbDeviceState.Offline,
                "unauthorized" => AdbDeviceState.Unauthorized,
                "authorizing" => AdbDeviceState.Authorizing,
                "connecting" => AdbDeviceState.Connecting,
                _ => AdbDeviceState.Other,
            };

            devices.Add(new AdbDevice(
                match.Groups["serial"].Value,
                state,
                properties.GetValueOrDefault("product"),
                properties.GetValueOrDefault("model"),
                properties.GetValueOrDefault("device"),
                properties.GetValueOrDefault("transport_id")));
        }

        return devices;
    }

    public static IReadOnlyList<MdnsService> ParseMdnsServices(string output)
    {
        var services = new List<MdnsService>();
        foreach (var line in Lines(output))
        {
            var match = MdnsLine().Match(line);
            if (!match.Success ||
                !int.TryParse(match.Groups["port"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
                port is < 1 or > 65535)
                continue;

            services.Add(new MdnsService(
                match.Groups["name"].Value,
                match.Groups["type"].Value,
                match.Groups["address"].Value.Trim('[', ']'),
                port));
        }

        return services.Distinct().ToList();
    }

    /// <summary>"adb connect" exits with 0 even when it fails, so only the text decides.</summary>
    public static ConnectResult ParseConnect(string output)
    {
        var message = output.Trim();
        var outcome = true switch
        {
            _ when Lines(message).Any(l => l.StartsWith("already connected to", StringComparison.OrdinalIgnoreCase)) =>
                ConnectOutcome.AlreadyConnected,
            _ when Lines(message).Any(l => l.StartsWith("connected to", StringComparison.OrdinalIgnoreCase)) =>
                ConnectOutcome.Connected,
            _ when Has(message, "refused", "10061") => ConnectOutcome.Refused,
            _ when Has(message, "timed out", "timeout", "10060") => ConnectOutcome.TimedOut,
            _ when Has(message, "unreachable", "no route", "10051", "10065") => ConnectOutcome.Unreachable,
            _ when Has(message, "authenticat") => ConnectOutcome.AuthenticationFailed,
            _ => ConnectOutcome.Failed,
        };
        return new(outcome, message);
    }

    public static PairResult ParsePair(string output)
    {
        var message = output.Trim();
        if (Has(message, "successfully paired"))
        {
            var guid = PairGuid().Match(message);
            return new(PairOutcome.Paired, message, guid.Success ? guid.Groups[1].Value : null);
        }

        var outcome = true switch
        {
            _ when Has(message, "wrong password", "wrong pairing code", "rejected", "connection was dropped") =>
                PairOutcome.WrongCodeOrRejected,
            // adb 37 reports a closed pairing port only as a "protocol fault".
            _ when Has(message, "refused", "10061", "protocol fault") => PairOutcome.Refused,
            _ when Has(message, "timed out", "timeout", "10060") => PairOutcome.TimedOut,
            _ when Has(message, "unreachable", "no route", "10051", "10065", "unable to start pairing client") =>
                PairOutcome.Unreachable,
            _ => PairOutcome.Failed,
        };
        return new(outcome, message);
    }

    private static bool Has(string text, params string[] fragments) =>
        fragments.Any(f => text.Contains(f, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> Lines(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    [GeneratedRegex(@"^\s*Version\s+(\d+\.\d+(?:\.\d+){0,2})", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex VersionLine();

    // The serial may contain spaces: mDNS adds " (2)" to a duplicated instance name.
    [GeneratedRegex(@"^(?<serial>.+?)\s+(?<state>device|offline|unauthorized|authorizing|connecting|recovery|sideload|bootloader|rescue|host|unknown|detached|no permissions)(?=\s|$)(?<rest>.*)$")]
    private static partial Regex DeviceLine();

    [GeneratedRegex(@"^(?<name>.+?)\s+(?<type>_adb[a-z0-9-]*\._tcp)\.?(?:local\.?)?\s+(?<address>\S+):(?<port>\d+)$")]
    private static partial Regex MdnsLine();

    [GeneratedRegex(@"guid=([^\]\s]+)", RegexOptions.IgnoreCase)]
    private static partial Regex PairGuid();
}
