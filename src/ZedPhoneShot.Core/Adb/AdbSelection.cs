namespace ZedPhoneShot.Core.Adb;

/// <summary>Where a copy of adb.exe was found. The order breaks ties between equal versions.</summary>
public enum AdbSource { RunningServer, SettingsOverride, AndroidSdk, Path, KnownLocation }

public sealed record AdbCandidate(string Path, Version? Version, AdbSource Source);

public sealed record AdbInstallation(string Path, Version Version, AdbSource Source)
{
    public static readonly Version MinimumPairingVersion = new(30, 0, 0);

    public bool SupportsWirelessPairing => Version >= MinimumPairingVersion;
}

/// <summary>A running ADB server, identified by the executable of the process that owns the server port.</summary>
public sealed record AdbServerProcess(int ProcessId, string? ExecutablePath, Version? Version);

/// <param name="Selected">Null when nothing safe to use was found.</param>
/// <param name="Error">Why nothing was selected.</param>
/// <param name="Warning">Why the user's override was not honoured.</param>
/// <param name="Conflict">A running server blocks every choice, as opposed to adb being absent.</param>
public sealed record AdbSelectionResult(
    AdbInstallation? Selected, string? Error = null, string? Warning = null, bool Conflict = false);

public static class AdbSelector
{
    public static AdbSelectionResult Select(
        AdbServerProcess? server,
        string? overridePath,
        AdbCandidate? overrideCandidate,
        IReadOnlyList<AdbCandidate> discovered)
    {
        var hasOverride = !string.IsNullOrWhiteSpace(overridePath);

        if (server is not null)
        {
            if (server.ExecutablePath is null || server.Version is null)
            {
                return new(null, $"An ADB server is running (process {server.ProcessId}) but its adb.exe could not be read. " +
                                 "Using a different version would restart it, so ZedPhoneShot will not run adb until it can be identified.",
                    Conflict: true);
            }

            string? warning = null;
            if (hasOverride && !PathsEqual(overridePath!, server.ExecutablePath))
            {
                if (overrideCandidate?.Version is null)
                    warning = $"The adb.exe chosen in Settings was not found or did not run: {overridePath}. Using the running server's adb.";
                else if (overrideCandidate.Version != server.Version)
                    warning = DescribeMismatch(overrideCandidate, server);
            }

            // The running server's own executable is used even when it is older than the pairing minimum.
            return new(new AdbInstallation(server.ExecutablePath, server.Version, AdbSource.RunningServer), Warning: warning);
        }

        if (hasOverride && overrideCandidate?.Version is { } overrideVersion)
            return new(new AdbInstallation(overrideCandidate.Path, overrideVersion, AdbSource.SettingsOverride));

        // Android SDK copies first, then everything else; the newest version wins within each group.
        var best = discovered
            .Where(c => c.Version is not null)
            .OrderBy(c => c.Source == AdbSource.AndroidSdk ? 0 : 1)
            .ThenByDescending(c => c.Version)
            .ThenBy(c => c.Source)
            .FirstOrDefault();

        var missing = hasOverride ? $"The adb.exe chosen in Settings was not found or did not run: {overridePath}." : null;
        return best is null
            ? new(null, "ADB not found. Install Android platform-tools or choose adb.exe in Settings.", missing)
            : new(new AdbInstallation(best.Path, best.Version!, best.Source), Warning: missing);
    }

    public static string DescribeMismatch(AdbCandidate chosen, AdbServerProcess server) =>
        $"Cannot use {chosen.Path} (version {chosen.Version}): the running ADB server is version {server.Version} " +
        $"({server.ExecutablePath}). A different version would restart the shared server and disconnect Android Studio, " +
        "scrcpy and other tools. Using the running server's adb instead.";

    private static bool PathsEqual(string a, string b) =>
        string.Equals(a.Replace('/', '\\').TrimEnd('\\'), b.Replace('/', '\\').TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
}

public interface IAdbLocator
{
    /// <summary>The result of the last detection; null before the first.</summary>
    AdbSelectionResult? Current { get; }

    /// <summary>Re-inspects the running server and installed copies.</summary>
    Task<AdbSelectionResult> RefreshAsync(CancellationToken cancellationToken);

    /// <summary>Why a user-chosen adb.exe cannot be used, or null if it can.</summary>
    Task<string?> CheckOverrideAsync(string path, CancellationToken cancellationToken);
}
