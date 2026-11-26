using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using ZedPhoneShot.App.Clipboard;
using ZedPhoneShot.App.Notifications;
using ZedPhoneShot.App.Tray;
using ZedPhoneShot.Core.Notifications;
using ZedPhoneShot.Core.Screenshots;
using ZedPhoneShot.Infrastructure;
using ZedPhoneShot.Infrastructure.Storage;

namespace ZedPhoneShot.App;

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
                Path.Combine(paths.LogDirectory, "zedphoneshot-.log"),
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
            Log.Information("ZedPhoneShot exited");
            return 0;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "ZedPhoneShot stopped because of an unexpected error");
            MessageBox.Show($"ZedPhoneShot could not run: {ex.Message}\n\nSee the logs in {paths.LogDirectory}.",
                "ZedPhoneShot", MessageBoxButtons.OK, MessageBoxIcon.Error);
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
        Log.Information("ZedPhoneShot {Version} starting", typeof(Program).Assembly.GetName().Version);

        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services
            .AddSerilog()
            .AddZedPhoneShot(paths)
            .AddSingleton<Shell>()
            .AddSingleton<IClipboardService, ClipboardService>()
            .AddSingleton<INotificationService, ToastNotificationService>()
            .AddSingleton<TrayApplication>()
            .AddHostedService<SyncWorker>();

        using var host = builder.Build();
        using var shutdown = new CancellationTokenSource();
        var tray = host.Services.GetRequiredService<TrayApplication>();
        var notifications = host.Services.GetRequiredService<INotificationService>();
        var logger = host.Services.GetRequiredService<ILogger<SingleInstance>>();

        host.Start();
        var listener = Task.Run(() => Core.Common.Supervisor.RunAsync("single instance",
            token => instance.ListenAsync(message =>
            {
                if (message == InstanceMessage.Exit) tray.RequestExit();
                else notifications.Show(NotificationLevel.Info, "ZedPhoneShot is already running", "Look for its icon in the system tray.");
            }, logger, token),
            logger, TimeProvider.System, shutdown.Token));

        try
        {
            Application.Run(tray);
        }
        finally
        {
            Log.Information("ZedPhoneShot exiting");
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
