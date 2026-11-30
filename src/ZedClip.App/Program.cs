using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using ZedClip.App.Clipboard;
using ZedClip.App.Dialogs;
using ZedClip.App.Notifications;
using ZedClip.App.Panel;
using ZedClip.App.Tray;
using ZedClip.App.Windows;
using ZedClip.Core.Notifications;
using ZedClip.Core.Pairing;
using ZedClip.Core.Screenshots;
using ZedClip.Infrastructure;
using ZedClip.Infrastructure.Storage;

namespace ZedClip.App;

internal static class Program
{
    private const long MaxLogFileBytes = 10 * 1024 * 1024;

    [STAThread]
    private static int Main(string[] args)
    {
        var paths = AppPaths.ForCurrentUser();
        using var instance = SingleInstance.Acquire();
        var exitRequested = args.Contains("--exit", StringComparer.OrdinalIgnoreCase);
        if (!instance.IsFirst)
        {
            return instance.Send(exitRequested ? InstanceMessage.Exit : InstanceMessage.AlreadyRunning) ? 0 : 1;
        }

        if (exitRequested) return 0; // Nothing is running.

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .WriteTo.File(
                Path.Combine(paths.LogDirectory, "zedclip-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: null,
                retainedFileTimeLimit: TimeSpan.FromDays(7),
                fileSizeLimitBytes: MaxLogFileBytes,
                rollOnFileSizeLimit: true,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
            .CreateLogger();

        try
        {
            HookUnhandledExceptions();
            Run(paths, instance);
            Log.Information("ZedClip exited");
            return 0;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "ZedClip stopped because of an unexpected error");
            MessageBox.Show($"ZedClip could not run: {ex.Message}\n\nSee the logs in {paths.LogDirectory}.",
                "ZedClip", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }

    private static void Run(AppPaths paths, SingleInstance instance)
    {
        ApplicationConfiguration.Initialize();
        Log.Information("ZedClip {Version} starting", typeof(Program).Assembly.GetName().Version);

        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services
            .AddSerilog()
            .AddZedClip(paths)
            .AddSingleton<Shell>()
            .AddSingleton<IClipboardService, ClipboardService>()
            .AddSingleton<INotificationService, ToastNotificationService>()
            // Windows are created outside the container's tracking, so that closed ones can be collected.
            .AddSingleton<Func<ConnectDialog>>(p => () => ActivatorUtilities.CreateInstance<ConnectDialog>(p))
            .AddSingleton<Func<SettingsDialog>>(p => () => ActivatorUtilities.CreateInstance<SettingsDialog>(p))
            .AddSingleton<Func<TrayPanel>>(p => () => ActivatorUtilities.CreateInstance<TrayPanel>(p))
            .AddSingleton<TrayApplication>()
            .AddSingleton<PowerAndSessionMonitor>()
            .AddHostedService(p => p.GetRequiredService<PowerAndSessionMonitor>())
            .AddHostedService<SyncWorker>();

        using var host = builder.Build();
        using var shutdown = new CancellationTokenSource();
        var tray = host.Services.GetRequiredService<TrayApplication>();
        var notifications = host.Services.GetRequiredService<INotificationService>();
        var logger = host.Services.GetRequiredService<ILogger<SingleInstance>>();
        var pairing = host.Services.GetRequiredService<PairingService>();
        host.Services.GetRequiredService<PowerAndSessionMonitor>().SessionEnding += tray.RequestExit;

        host.Start();
        var listener = Task.Run(() => Core.Common.Supervisor.RunAsync("single instance",
            token => instance.ListenAsync(message =>
            {
                if (message == InstanceMessage.Exit) tray.RequestExit();
                else notifications.Show(NotificationLevel.Info, "ZedClip is already running", "Look for its icon in the system tray.");
            }, logger, token),
            logger, TimeProvider.System, shutdown.Token));

        try
        {
            Application.Run(tray);
        }
        finally
        {
            Log.Information("ZedClip exiting");
            pairing.Cancel();
            tray.Dispose();
            shutdown.Cancel();
            // Run the shutdown off the UI thread so that nothing waits on a stopped message loop.
            Task.Run(async () =>
            {
                await host.StopAsync();
                await listener;
            }).GetAwaiter().GetResult();
            Log.Information("Background work stopped");
        }
    }

    private static void HookUnhandledExceptions()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log.Error(e.Exception, "Unhandled error on the UI thread");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.Fatal(e.ExceptionObject as Exception, "Unhandled error; terminating: {Terminating}", e.IsTerminating);
            if (e.IsTerminating) Log.CloseAndFlush();
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error(e.Exception, "Unobserved task error");
            e.SetObserved();
        };
    }
}
