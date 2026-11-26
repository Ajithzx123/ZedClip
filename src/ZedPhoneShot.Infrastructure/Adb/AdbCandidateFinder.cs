using ZedPhoneShot.Core.Adb;

namespace ZedPhoneShot.Infrastructure.Adb;

public sealed record FoundAdb(string Path, AdbSource Source);

public interface IAdbCandidateFinder
{
    IReadOnlyList<FoundAdb> Find();
}

/// <summary>Looks for installed copies of adb.exe. Nothing is downloaded or bundled.</summary>
public sealed class AdbCandidateFinder(Func<string, string?> environment, Func<string, bool> exists) : IAdbCandidateFinder
{
    private const string Exe = "adb.exe";

    public AdbCandidateFinder()
        : this(Environment.GetEnvironmentVariable, File.Exists)
    {
    }

    public IReadOnlyList<FoundAdb> Find()
    {
        var found = new List<FoundAdb>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(AdbSource source, string? root, params string[] parts)
        {
            if (string.IsNullOrWhiteSpace(root)) return;
            string path;
            try
            {
                path = Path.GetFullPath(Path.Combine([root.Trim().Trim('"'), .. parts, Exe]));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return; // A malformed PATH entry is not an installation.
            }

            if (Path.IsPathFullyQualified(path) && seen.Add(path) && exists(path)) found.Add(new(path, source));
        }

        // SDK copies come first so that a copy also listed on PATH is still counted as the SDK's.
        Add(AdbSource.AndroidSdk, environment("LOCALAPPDATA"), "Android", "Sdk", "platform-tools");
        Add(AdbSource.AndroidSdk, environment("ANDROID_HOME"), "platform-tools");
        Add(AdbSource.AndroidSdk, environment("ANDROID_SDK_ROOT"), "platform-tools");

        foreach (var directory in (environment("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (Path.IsPathFullyQualified(directory.Trim().Trim('"'))) Add(AdbSource.Path, directory);
        }

        foreach (var variable in new[] { "ProgramFiles", "ProgramFiles(x86)" })
        {
            Add(AdbSource.KnownLocation, environment(variable), "Android", "android-sdk", "platform-tools");
            Add(AdbSource.KnownLocation, environment(variable), "Android", "platform-tools");
        }

        Add(AdbSource.KnownLocation, environment("USERPROFILE"), "scoop", "apps", "adb", "current", "platform-tools");
        Add(AdbSource.KnownLocation, environment("USERPROFILE"), "scoop", "apps", "android-clt", "current", "platform-tools");
        Add(AdbSource.KnownLocation, environment("ProgramData"), "chocolatey", "lib", "adb", "tools", "platform-tools");
        var drive = environment("SystemDrive") is { Length: > 0 } system ? system + "\\" : null;
        Add(AdbSource.KnownLocation, drive, "platform-tools");
        Add(AdbSource.KnownLocation, drive, "adb");
        return found;
    }
}
