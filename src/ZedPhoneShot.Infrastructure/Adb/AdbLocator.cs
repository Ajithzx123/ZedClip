using System.Collections.Concurrent;
using System.ComponentModel;
using Microsoft.Extensions.Logging;
using ZedPhoneShot.Core.Adb;
using ZedPhoneShot.Core.Configuration;
using ZedPhoneShot.Infrastructure.Adb.Parsing;

namespace ZedPhoneShot.Infrastructure.Adb;

public interface IAdbInstallationProvider
{
    /// <summary>
    /// The adb to run the next command with, re-checked against the running server so that a mismatched client
    /// is never started. Throws <see cref="AdbException"/> when there is none.
    /// </summary>
    Task<AdbInstallation> RequireAsync(CancellationToken cancellationToken);

    bool IsServerRunning();
}

/// <summary>Finds and selects the adb.exe to use. The selection rules live in <see cref="AdbSelector"/>.</summary>
public sealed class AdbLocator(
    IAdbServerInspector inspector,
    IAdbCandidateFinder finder,
    IAdbProcessRunner runner,
    ISettingsService settings,
    ILogger<AdbLocator> logger) : IAdbLocator, IAdbInstallationProvider, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, (DateTime Written, long Length, Version Version)> _versions =
        new(StringComparer.OrdinalIgnoreCase);

    private volatile Detection? _detection;

    public AdbSelectionResult? Current => _detection?.Result;

    public async Task<AdbSelectionResult> RefreshAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return (await DetectAsync(cancellationToken).ConfigureAwait(false)).Result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string?> CheckOverrideAsync(string path, CancellationToken cancellationToken)
    {
        var expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        var version = await VersionOfAsync(expanded, cancellationToken).ConfigureAwait(false);
        if (version is null) return $"{expanded} was not found or is not a working adb.exe.";

        if (FindServer() is not { } owner) return null;
        var serverVersion = owner.ExecutablePath is null
            ? null
            : await VersionOfAsync(owner.ExecutablePath, cancellationToken).ConfigureAwait(false);
        if (serverVersion is null)
            return "The running ADB server's version cannot be read, so another adb.exe cannot be checked against it.";
        return serverVersion == version
            ? null
            : AdbSelector.DescribeMismatch(
                new(expanded, version, AdbSource.SettingsOverride),
                new(owner.ProcessId, owner.ExecutablePath, serverVersion));
    }

    public async Task<AdbInstallation> RequireAsync(CancellationToken cancellationToken)
    {
        var detection = _detection;
        if (detection?.Result.Selected is null || IsStale(detection))
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                detection = _detection;
                if (detection?.Result.Selected is null || IsStale(detection))
                    detection = await DetectAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        return detection.Result.Selected ?? throw new AdbException(
            detection.Result.Conflict ? AdbFailure.VersionConflict : AdbFailure.NotFound,
            detection.Result.Error ?? "ADB not found.");
    }

    public bool IsServerRunning() => FindServer() is not null;

    public void Dispose() => _gate.Dispose();

    /// <summary>A server that started, stopped or was replaced, or a changed override, invalidates the choice.</summary>
    private bool IsStale(Detection detection) =>
        detection.ServerProcessId != FindServer()?.ProcessId ||
        detection.Override != settings.Current.AdbPathOverride;

    private PortOwner? FindServer()
    {
        try
        {
            return inspector.Find(settings.Current.Advanced.AdbServerPort);
        }
        catch (Win32Exception ex)
        {
            // Without knowing about the server it is not safe to pick any adb.
            throw new AdbException(AdbFailure.VersionConflict, $"Could not check for a running ADB server: {ex.Message}", ex);
        }
    }

    private async Task<Detection> DetectAsync(CancellationToken cancellationToken)
    {
        var overridePath = settings.Current.AdbPathOverride;
        var owner = FindServer();

        AdbServerProcess? server = null;
        if (owner is not null)
        {
            var version = owner.ExecutablePath is null
                ? null
                : await VersionOfAsync(owner.ExecutablePath, cancellationToken).ConfigureAwait(false);
            server = new(owner.ProcessId, owner.ExecutablePath, version);
        }

        AdbCandidate? overrideCandidate = null;
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            var expanded = Environment.ExpandEnvironmentVariables(overridePath);
            overrideCandidate = new(expanded,
                await VersionOfAsync(expanded, cancellationToken).ConfigureAwait(false), AdbSource.SettingsOverride);
        }

        var discovered = new List<AdbCandidate>();
        if (server is null)
        {
            foreach (var found in finder.Find())
            {
                discovered.Add(new(found.Path,
                    await VersionOfAsync(found.Path, cancellationToken).ConfigureAwait(false), found.Source));
            }
        }

        var result = AdbSelector.Select(
            server,
            string.IsNullOrWhiteSpace(overridePath) ? null : overrideCandidate!.Path,
            overrideCandidate,
            discovered);

        if (result != _detection?.Result)
        {
            if (result.Selected is { } selected)
            {
                logger.LogInformation("Using adb {AdbVersion} at {AdbPath} (source {Source}, server process {ProcessId})",
                    selected.Version, selected.Path, selected.Source, server?.ProcessId);
                if (!selected.SupportsWirelessPairing)
                    logger.LogWarning("adb {AdbVersion} is older than {Minimum}: wireless pairing is unavailable; update platform-tools",
                        selected.Version, AdbInstallation.MinimumPairingVersion);
            }
            else
            {
                logger.LogWarning("No usable adb: {Reason}", result.Error);
            }

            if (result.Warning is not null) logger.LogWarning("{Warning}", result.Warning);
        }

        return _detection = new(result, owner?.ProcessId, overridePath);
    }

    private async Task<Version?> VersionOfAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) return null;
            if (_versions.TryGetValue(path, out var cached) &&
                cached.Written == file.LastWriteTimeUtc && cached.Length == file.Length)
                return cached.Version;

            // "adb version" neither contacts nor starts a server.
            var timeout = TimeSpan.FromSeconds(settings.Current.Advanced.VersionTimeoutSeconds);
            var result = await runner.RunAsync(path, ["version"], timeout, cancellationToken).ConfigureAwait(false);
            var version = result.ExitCode == 0 ? AdbOutputParser.ParseVersion(result.Output) : null;
            if (version is not null) _versions[path] = (file.LastWriteTimeUtc, file.Length, version);
            return version;
        }
        catch (Exception ex) when (ex is AdbException or IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException)
        {
            logger.LogWarning(ex, "Could not read the version of {AdbPath}", path);
            return null;
        }
    }

    private sealed record Detection(AdbSelectionResult Result, int? ServerProcessId, string Override);
}
