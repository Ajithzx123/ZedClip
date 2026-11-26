namespace ZedPhoneShot.Core.Adb;

public enum AdbFailure { NotFound, VersionConflict, TimedOut, DeviceUnavailable, CommandFailed }

/// <summary>An adb operation that could not produce a result.</summary>
public sealed class AdbException(AdbFailure failure, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public AdbFailure Failure { get; } = failure;
}

/// <summary>Typed ADB operations. All of them throw <see cref="AdbException"/> when no result is obtained.</summary>
public interface IAdbService
{
    Task<IReadOnlyList<AdbDevice>> GetDevicesAsync(CancellationToken cancellationToken);

    /// <summary>The phone's hardware serial number, which survives IP, port and transport changes.</summary>
    Task<string> GetStableIdAsync(string serial, CancellationToken cancellationToken);

    Task<IReadOnlyList<FolderListing>> ListFoldersAsync(string serial, IReadOnlyList<string> folders, CancellationToken cancellationToken);

    Task PullAsync(string serial, string remotePath, string localPath, CancellationToken cancellationToken);

    Task<ConnectResult> ConnectAsync(string endpoint, CancellationToken cancellationToken);

    /// <summary>Disconnects one wireless endpoint. A blank endpoint is rejected: bare "adb disconnect" is never run.</summary>
    Task DisconnectAsync(string endpoint, CancellationToken cancellationToken);

    Task<PairResult> PairAsync(string endpoint, string password, CancellationToken cancellationToken);

    Task<bool> IsMdnsAvailableAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<MdnsService>> GetMdnsServicesAsync(CancellationToken cancellationToken);
}

/// <summary>Reports that the device list may have changed. The list itself is always read with <see cref="IAdbService"/>.</summary>
public interface IDeviceTracker
{
    /// <summary>Runs until cancelled, restarting or falling back to polling as needed.</summary>
    Task RunAsync(Action devicesChanged, CancellationToken cancellationToken);
}
