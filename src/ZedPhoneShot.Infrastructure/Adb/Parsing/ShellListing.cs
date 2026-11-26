using System.Globalization;
using System.Text;
using ZedPhoneShot.Core.Adb;

namespace ZedPhoneShot.Infrastructure.Adb.Parsing;

/// <summary>
/// One shell command that lists name, size and modified time for every monitored folder, using only tools that
/// Android's toybox provides, and a parser that can tell a complete answer from a partial one.
/// </summary>
public static class ShellListing
{
    private const string End = "Z|end";
    private const string StorageUnavailable = "X|storage";

    public static string BuildCommand(IReadOnlyList<string> folders)
    {
        var command = new StringBuilder()
            // Shared storage that is not readable must not look like "all folders are missing".
            .Append("ls /sdcard/ >/dev/null 2>&1 || echo '").Append(StorageUnavailable).Append("'; ")
            .Append("for d in");
        foreach (var folder in folders) command.Append(' ').Append(Quote(folder));

        // "find -exec {} +" avoids the argument length limit that a shell glob would hit in a large folder.
        // Errors are merged into the output so that they mark the folder as incomplete.
        return command
            .Append("; do if [ -d \"$d\" ]; then echo \"D|$d\"; ")
            .Append("find \"$d\" -maxdepth 1 -type f -exec stat -c 'F|%s|%Y|%n' {} + 2>&1; ")
            .Append("else echo \"M|$d\"; fi; done; echo '").Append(End).Append('\'')
            .ToString();
    }

    public static IReadOnlyList<FolderListing> Parse(string output, IReadOnlyList<string> folders)
    {
        var found = new Dictionary<string, (bool Exists, bool Complete, List<RemoteFile> Files)>(StringComparer.Ordinal);
        string? current = null;
        var ended = false;

        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            if (line == End) { ended = true; break; }
            if (line == StorageUnavailable)
                throw new AdbException(AdbFailure.CommandFailed, "The phone's shared storage is not readable yet.");

            if (line.StartsWith("D|", StringComparison.Ordinal))
            {
                current = line[2..];
                found[current] = (true, true, []);
            }
            else if (line.StartsWith("M|", StringComparison.Ordinal))
            {
                found[line[2..]] = (false, true, []);
                current = null;
            }
            else if (current is not null)
            {
                if (TryParseFile(line) is { } file) found[current].Files.Add(file);
                else found[current] = found[current] with { Complete = false };
            }
        }

        if (!ended || folders.Any(f => !found.ContainsKey(f)))
            throw new AdbException(AdbFailure.CommandFailed, "The phone returned an incomplete folder listing.");

        return folders
            .Select(f => new FolderListing(f, found[f].Exists, found[f].Complete, found[f].Files))
            .ToList();
    }

    private static RemoteFile? TryParseFile(string line)
    {
        // F|size|modified|path - the path is last because it may itself contain '|'.
        var parts = line.Split('|', 4);
        return parts.Length == 4 && parts[0] == "F" &&
               long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var size) &&
               long.TryParse(parts[2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var modified) &&
               parts[3].StartsWith('/')
            ? new RemoteFile(parts[3], size, modified)
            : null;
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";
}
