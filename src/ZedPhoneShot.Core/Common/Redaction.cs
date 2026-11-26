namespace ZedPhoneShot.Core.Common;

/// <summary>Keeps pairing passwords out of logs and error messages.</summary>
public static class Redaction
{
    public const string Mask = "******";

    /// <summary>Renders an adb argument list for logging, masking the password of "pair host:port password".</summary>
    public static string CommandLine(IReadOnlyList<string> arguments)
    {
        var secret = SecretIndex(arguments);
        return "adb " + string.Join(' ', arguments.Select((a, i) =>
            i == secret ? Mask : a.Contains(' ') ? $"\"{a}\"" : a));
    }

    /// <summary>Removes any occurrence of the command's secret from its output.</summary>
    public static string Output(IReadOnlyList<string> arguments, string output)
    {
        var secret = SecretIndex(arguments);
        return secret < 0 || arguments[secret].Length == 0
            ? output
            : output.Replace(arguments[secret], Mask, StringComparison.Ordinal);
    }

    private static int SecretIndex(IReadOnlyList<string> arguments)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            // Skip global options such as "-s serial" and "-P port".
            if (arguments[i] is "-s" or "-P" or "-H" or "-t") { i++; continue; }
            if (arguments[i].StartsWith('-')) continue;
            return arguments[i] == "pair" && i + 2 < arguments.Count ? i + 2 : -1;
        }

        return -1;
    }
}
