using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ZedPhoneShot.Core.Common;
using ZedPhoneShot.Core.Connection;
using ZedPhoneShot.Core.Notifications;
using ZedPhoneShot.Core.Screenshots;

namespace ZedPhoneShot.App;

/// <summary>Runs connection management and screenshot sync, and connects their events to the user.</summary>
public sealed class SyncWorker(
    DeviceConnectionManager connection,
    ScreenshotSyncService sync,
    ArrivalHandler arrivals,
    INotificationService notifications,
    TimeProvider time,
    ILogger<SyncWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        void OnNotice(ConnectionNotice notice)
        {
            var (level, title) = ConnectionNotifications.Describe(notice.Kind);
            notifications.Show(level, title, notice.Message);
        }

        void OnProblem(string message) =>
            notifications.Show(NotificationLevel.Error, "Screenshot not saved", message);

        connection.Notice += OnNotice;
        sync.Problem += OnProblem;
        sync.Arrived += arrivals.HandleAsync;
        try
        {
            // Off the caller's thread: starting the host must never block the UI.
            // The host starts this on the UI thread. Resuming there would deadlock at exit, when that thread
            // is blocked waiting for this task.
            await Task.WhenAll(
                Component("connection", connection.RunAsync, stoppingToken),
                Component("screenshot sync", sync.RunAsync, stoppingToken)).ConfigureAwait(false);
        }
        finally
        {
            connection.Notice -= OnNotice;
            sync.Problem -= OnProblem;
            sync.Arrived -= arrivals.HandleAsync;
        }
    }

    private Task Component(string name, Func<CancellationToken, Task> run, CancellationToken stoppingToken) => Task.Run(
        async () =>
        {
            await Supervisor.RunAsync(name, run, logger, time, stoppingToken);
            logger.LogInformation("Background component {Component} stopped", name);
        },
        CancellationToken.None);
}
