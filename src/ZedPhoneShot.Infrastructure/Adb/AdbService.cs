using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using ZedPhoneShot.Core.Adb;
using ZedPhoneShot.Core.Common;
using ZedPhoneShot.Core.Configuration;
using ZedPhoneShot.Infrastructure.Adb.Parsing;
using ZedPhoneShot.Infrastructure.Network;

namespace ZedPhoneShot.Infrastructure.Adb;

/// <summary>Typed adb operations on top of the process runner.</summary>
public sealed class AdbService(
    IAdbProcessRunner runner, IAdbInstallationProvider adb, ISettingsService settings,
    IMdnsBrowser browser, ILogger<AdbService> logger) : IAdbService
{
    private readonly RepeatLimiter _fallbackLog = new(TimeProvider.System, () => TimeSpan.FromMinutes(10));

    /// <summary>At most one listing per device at a time.</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _listings = new(StringComparer.Ordinal);

    private AdvancedSettings Timeouts => settings.Current.Advanced;

    public async Task<IReadOnlyList<AdbDevice>> GetDevicesAsync(CancellationToken cancellationToken)
    {
        var result = await RunAsync(["devices", "-l"], Timeouts.DevicesTimeoutSeconds, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(result, "list devices");
        return AdbOutputParser.ParseDevices(result.Output);
    }

    public async Task<string> GetStableIdAsync(string serial, CancellationToken cancellationToken)
    {
        var result = await RunAsync(
            ["-s", Require(serial), "shell", "getprop ro.serialno; getprop ro.boot.serialno"],
            Timeouts.ShellTimeoutSeconds, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(result, "identify " + serial);
        return result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault()
               ?? throw new AdbException(AdbFailure.CommandFailed, $"{serial} did not report a serial number.");
    }

    public async Task<IReadOnlyList<FolderListing>> ListFoldersAsync(
        string serial, IReadOnlyList<string> folders, CancellationToken cancellationToken)
    {
        var gate = _listings.GetOrAdd(Require(serial), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await RunAsync(["-s", serial, "shell", ShellListing.BuildCommand(folders)],
                Timeouts.ShellTimeoutSeconds, cancellationToken).ConfigureAwait(false);
            EnsureSuccess(result, "list screenshots on " + serial);
            return ShellListing.Parse(result.Output, folders);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task PullAsync(string serial, string remotePath, string localPath, CancellationToken cancellationToken)
    {
        var result = await RunAsync(["-s", Require(serial), "pull", remotePath, localPath],
            Timeouts.PullTimeoutSeconds, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(result, "pull " + remotePath);
    }

    public async Task<ConnectResult> ConnectAsync(string endpoint, CancellationToken cancellationToken)
    {
        try
        {
            var result = await RunAsync(["connect", Require(endpoint)], Timeouts.ConnectTimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            return AdbOutputParser.ParseConnect(result.Combined);
        }
        catch (AdbException ex) when (ex.Failure == AdbFailure.TimedOut)
        {
            return new(ConnectOutcome.TimedOut, ex.Message);
        }
    }

    public async Task DisconnectAsync(string endpoint, CancellationToken cancellationToken)
    {
        // Require() guarantees a target: a bare "adb disconnect" would drop every device of every tool.
        var result = await RunAsync(["disconnect", Require(endpoint)], Timeouts.ConnectTimeoutSeconds, cancellationToken)
            .ConfigureAwait(false);
        if (result.ExitCode != 0 && !result.Combined.Contains("no such device", StringComparison.OrdinalIgnoreCase))
            EnsureSuccess(result, "disconnect " + endpoint);
    }

    public async Task<PairResult> PairAsync(string endpoint, string password, CancellationToken cancellationToken)
    {
        try
        {
            var result = await RunAsync(["pair", Require(endpoint), Require(password)],
                Timeouts.PairTimeoutSeconds, cancellationToken).ConfigureAwait(false);
            return AdbOutputParser.ParsePair(result.Combined);
        }
        catch (AdbException ex) when (ex.Failure == AdbFailure.TimedOut)
        {
            return new(PairOutcome.TimedOut, ex.Message);
        }
    }

    public async Task<bool> IsMdnsAvailableAsync(CancellationToken cancellationToken)
    {
        var result = await RunAsync(["mdns", "check"], Timeouts.DevicesTimeoutSeconds, cancellationToken).ConfigureAwait(false);
        return result.ExitCode == 0 && result.Combined.Contains("mdns daemon version", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>adb's discovery, or the app's own query when adb lists nothing.</summary>
    public async Task<IReadOnlyList<MdnsService>> GetMdnsServicesAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await RunAsync(["mdns", "services"], Timeouts.DevicesTimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            EnsureSuccess(result, "list mDNS services");
            var listed = AdbOutputParser.ParseMdnsServices(result.Output);
            if (listed.Count > 0) return listed;
        }
        catch (AdbException ex) when (ex.Failure is AdbFailure.CommandFailed or AdbFailure.TimedOut)
        {
            logger.LogDebug(ex, "adb mDNS discovery failed");
        }

        var own = await browser.BrowseAsync(cancellationToken).ConfigureAwait(false);
        if (own.Count > 0 && _fallbackLog.ShouldEmit("fallback", out _))
        {
            logger.LogWarning(
                "adb's mDNS discovery lists nothing, but a direct query found {Count} services. Using those. " +
                "Restarting the ADB server (this disconnects other ADB tools) may repair adb's discovery.", own.Count);
        }

        return own;
    }

    private async Task<ProcessResult> RunAsync(string[] arguments, double timeoutSeconds, CancellationToken cancellationToken)
    {
        var installation = await adb.RequireAsync(cancellationToken).ConfigureAwait(false);
        // Without a server this command starts one first, which takes longer.
        if (!adb.IsServerRunning()) timeoutSeconds += Timeouts.ServerStartTimeoutSeconds;
        return await runner.RunAsync(installation.Path, arguments, TimeSpan.FromSeconds(timeoutSeconds), cancellationToken)
            .ConfigureAwait(false);
    }

    private static void EnsureSuccess(ProcessResult result, string operation)
    {
        if (result.ExitCode == 0) return;
        var detail = (result.Error.Length > 0 ? result.Error : result.Output).Trim();
        var unavailable = new[] { "not found", "offline", "unauthorized", "no devices", "closed" }
            .Any(f => detail.Contains(f, StringComparison.OrdinalIgnoreCase)) &&
            detail.Contains("device", StringComparison.OrdinalIgnoreCase);
        throw new AdbException(
            unavailable ? AdbFailure.DeviceUnavailable : AdbFailure.CommandFailed,
            $"Could not {operation} (exit code {result.ExitCode}): {detail}");
    }

    private static string Require(string value) =>
        string.IsNullOrWhiteSpace(value) || value.StartsWith('-')
            ? throw new ArgumentException("A device, address or code is required.", nameof(value))
            : value;
}
