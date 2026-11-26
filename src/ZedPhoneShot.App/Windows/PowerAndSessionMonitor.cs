using System.Net.NetworkInformation;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using ZedPhoneShot.Core.Connection;
using ZedPhoneShot.Core.Pairing;

namespace ZedPhoneShot.App.Windows;

/// <summary>Forwards sleep, resume, sign-out and network changes, and unsubscribes from all of them on stop.</summary>
public sealed class PowerAndSessionMonitor(
    DeviceConnectionManager connection, PairingService pairing, ILogger<PowerAndSessionMonitor> logger) : IHostedService
{
    /// <summary>Windows is signing out or shutting down.</summary>
    public event Action? SessionEnding;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionEnding += OnSessionEnding;
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
        NetworkChange.NetworkAvailabilityChanged += OnAvailabilityChanged;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionEnding -= OnSessionEnding;
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnAvailabilityChanged;
        return Task.CompletedTask;
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            logger.LogInformation("Windows is going to sleep");
            pairing.Cancel();
            connection.Suspend();
        }
        else if (e.Mode == PowerModes.Resume)
        {
            logger.LogInformation("Windows resumed");
            connection.Resume();
        }
    }

    private void OnSessionEnding(object sender, SessionEndingEventArgs e)
    {
        logger.LogInformation("Windows session ending: {Reason}", e.Reason);
        pairing.Cancel();
        SessionEnding?.Invoke();
    }

    private void OnAddressChanged(object? sender, EventArgs e)
    {
        logger.LogDebug("Network address changed");
        connection.NetworkChanged();
    }

    private void OnAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        logger.LogInformation("Network availability changed: {Available}", e.IsAvailable);
        connection.NetworkChanged();
    }
}
