using Microsoft.Extensions.DependencyInjection;
using ZedClip.Core.Adb;
using ZedClip.Core.Configuration;
using ZedClip.Core.Connection;
using ZedClip.Core.Diagnostics;
using ZedClip.Core.Pairing;
using ZedClip.Core.Screenshots;
using ZedClip.Core.Startup;
using ZedClip.Infrastructure.Adb;
using ZedClip.Infrastructure.Network;
using ZedClip.Infrastructure.Startup;
using ZedClip.Infrastructure.Storage;

namespace ZedClip.Infrastructure;

public static class ServiceRegistration
{
    /// <summary>
    /// Registers the application logic and its ADB and operating system implementations. The host application
    /// adds the clipboard, notifications and UI.
    /// </summary>
    public static IServiceCollection AddZedClip(this IServiceCollection services, AppPaths paths) => services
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
        .AddSingleton<IMdnsBrowser, MdnsBrowser>()
        .AddSingleton<IPortFinder, TcpPortFinder>()
        .AddSingleton<IAdbService, AdbService>()
        .AddSingleton<PairingCredentialGenerator>()
        .AddSingleton<IPairingHost>(p => p.GetRequiredService<DeviceConnectionManager>())
        .AddSingleton<PairingService>()
        .AddSingleton<IStartupRegistration, StartupRegistration>()
        .AddSingleton<IDeviceTracker, DeviceTracker>()
        .AddSingleton<INetworkInspector, NetworkInspector>()
        .AddSingleton<IConnectionDiagnostics, NetworkDiagnostics>()
        .AddSingleton<DeviceConnectionManager>()
        .AddSingleton<ProcessedFileTracker>()
        .AddSingleton<ScreenshotDownloader>()
        .AddSingleton<ScreenshotSyncService>()
        .AddSingleton<ArrivalHandler>();
}
