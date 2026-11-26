using Microsoft.Extensions.Logging;
using ZedPhoneShot.Core.Adb;
using ZedPhoneShot.Core.Common;
using ZedPhoneShot.Core.Configuration;

namespace ZedPhoneShot.Infrastructure.Adb;

/// <summary>
/// Watches "adb track-devices". Its output is used only as a change signal; the list is always re-read with
/// "adb devices -l", so differences in the tracking format between versions do not matter. While tracking is
/// not usable the tracker polls instead and retries.
/// </summary>
public sealed class DeviceTracker(
    IAdbProcessRunner runner,
    IAdbInstallationProvider adb,
    ISettingsService settings,
    TimeProvider time,
    ILogger<DeviceTracker> logger) : IDeviceTracker
{
    private const int QuickFailuresBeforePolling = 3;

    public async Task RunAsync(Action devicesChanged, CancellationToken cancellationToken)
    {
        var backoff = new Backoff([1, 2, 5, 10]);
        var errors = new RepeatLimiter(time, () => TimeSpan.FromMinutes(10));

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var started = time.GetTimestamp();
            try
            {
                var installation = await adb.RequireAsync(cancellationToken).ConfigureAwait(false);
                var exitCode = await runner.StreamAsync(
                    installation.Path, ["track-devices"], _ => devicesChanged(), cancellationToken).ConfigureAwait(false);
                if (errors.ShouldEmit("exit " + exitCode, out var suppressed))
                    logger.LogWarning("adb track-devices exited with {ExitCode} ({Suppressed} repeats suppressed)", exitCode, suppressed);
            }
            catch (AdbException ex)
            {
                if (errors.ShouldEmit(ex.Failure.ToString(), out var suppressed))
                    logger.LogWarning(ex, "Device tracking unavailable ({Suppressed} repeats suppressed)", suppressed);
            }

            if (time.GetElapsedTime(started) > TimeSpan.FromMinutes(1)) backoff.Reset();
            devicesChanged();

            var delay = backoff.Next();
            if (backoff.Attempts < QuickFailuresBeforePolling)
            {
                await Task.Delay(delay, time, cancellationToken).ConfigureAwait(false);
                continue;
            }

            // Fall back to polling for a while before trying to track again.
            var interval = TimeSpan.FromSeconds(settings.Current.Advanced.DevicePollFallbackSeconds);
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(interval, time, cancellationToken).ConfigureAwait(false);
                devicesChanged();
            }
        }
    }
}
