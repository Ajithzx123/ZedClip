using Microsoft.Extensions.DependencyInjection;
using ZedPhoneShot.Core.Adb;
using ZedPhoneShot.Core.Configuration;
using ZedPhoneShot.Core.Connection;
using ZedPhoneShot.Core.Diagnostics;
using ZedPhoneShot.Core.Screenshots;
using ZedPhoneShot.Infrastructure.Adb;
using ZedPhoneShot.Infrastructure.Network;
using ZedPhoneShot.Infrastructure.Storage;

namespace ZedPhoneShot.Infrastructure;

public static class ServiceRegistration
{
    /// <summary>
    /// Registers the application logic and its ADB and operating system implementations. The host application
    /// adds the clipboard, notifications and UI.
    /// </summary>
    public static IServiceCollection AddZedPhoneShot(this IServiceCollection services, AppPaths paths) => services
        .AddSingleton(paths)
        .AddSingleton<ISaveLocation>(paths)
        .AddSingleton(TimeProvider.System)
        .AddSingleton<ISettingsService, SettingsService>()
        .AddSingleton<IProcessedStore, JsonProcessedStore>()
        .AddSingleton<IFileStore, FileStore>()
        .AddSingleton<IAdbProcessRunner, AdbProcessRunner>()
        .AddSingleton<IAdbServerInspector, AdbServerInspector>()
        .AddSingleton<IAdbCandidateFinder>(_ => new AdbCandidateFinder())
        .AddSingleton<AdbLocator>()
        .AddSingleton<IAdbLocator>(p => p.GetRequiredService<AdbLocator>())
        .AddSingleton<IAdbInstallationProvider>(p => p.GetRequiredService<AdbLocator>())
        .AddSingleton<IAdbService, AdbService>()
        .AddSingleton<IDeviceTracker, DeviceTracker>()
        .AddSingleton<INetworkInspector, NetworkInspector>()
        .AddSingleton<IConnectionDiagnostics, NetworkDiagnostics>()
        .AddSingleton<DeviceConnectionManager>()
        .AddSingleton<ProcessedFileTracker>()
        .AddSingleton<ScreenshotDownloader>()
        .AddSingleton<ScreenshotSyncService>()
        .AddSingleton<ArrivalHandler>();
}
