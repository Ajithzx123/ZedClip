using ZedPhoneShot.Core.Adb;
using ZedPhoneShot.Core.Configuration;
using ZedPhoneShot.Core.Connection;
using ZedPhoneShot.Core.Diagnostics;
using ZedPhoneShot.Core.Screenshots;

namespace ZedPhoneShot.Tests.Fakes;

internal sealed class ManualTime : TimeProvider
{
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public override long GetTimestamp() => _now.Ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public void Advance(double seconds) => _now += TimeSpan.FromSeconds(seconds);
}

internal sealed class FakeSettings(AppSettings? initial = null) : ISettingsService
{
    public AppSettings Current { get; private set; } = initial ?? new AppSettings();
    public event Action<AppSettings>? Changed;

    public AppSettings Update(Func<AppSettings, AppSettings> change)
    {
        Current = change(Current);
        Changed?.Invoke(Current);
        return Current;
    }
}

internal sealed class FakeAdb : IAdbService
{
    public List<AdbDevice> Devices { get; } = [];
    public Dictionary<string, string> Ids { get; } = new();
    public List<MdnsService> Services { get; } = [];
    public List<string> Connects { get; } = [];
    public List<string> Disconnects { get; } = [];
    public Func<string, ConnectResult> OnConnect { get; set; } = _ => new(ConnectOutcome.Refused, "refused");
    public Func<IReadOnlyList<string>, IReadOnlyList<FolderListing>> OnList { get; set; } = _ => [];
    public Func<string, byte[]> OnPull { get; set; } = _ => [];
    public int Pulls { get; private set; }

    public void AddDevice(string serial, string id, AdbDeviceState state = AdbDeviceState.Device)
    {
        Devices.Add(new AdbDevice(serial, state, Model: "Pixel"));
        Ids[serial] = id;
    }

    public Task<IReadOnlyList<AdbDevice>> GetDevicesAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<AdbDevice>>(Devices.ToList());

    public Task<string> GetStableIdAsync(string serial, CancellationToken cancellationToken) => Task.FromResult(Ids[serial]);

    public Task<IReadOnlyList<FolderListing>> ListFoldersAsync(
        string serial, IReadOnlyList<string> folders, CancellationToken cancellationToken) => Task.FromResult(OnList(folders));

    public async Task PullAsync(string serial, string remotePath, string localPath, CancellationToken cancellationToken)
    {
        Pulls++;
        await File.WriteAllBytesAsync(localPath, OnPull(remotePath), cancellationToken);
    }

    public Task<ConnectResult> ConnectAsync(string endpoint, CancellationToken cancellationToken)
    {
        Connects.Add(endpoint);
        return Task.FromResult(OnConnect(endpoint));
    }

    public Task DisconnectAsync(string endpoint, CancellationToken cancellationToken)
    {
        Disconnects.Add(endpoint);
        Devices.RemoveAll(d => d.Serial == endpoint);
        return Task.CompletedTask;
    }

    public List<(string, string)> Pairs { get; } = [];
    public Func<string, string, PairResult> OnPair { get; set; } = (_, _) => new(PairOutcome.Failed, "not configured");

    public Task<PairResult> PairAsync(string endpoint, string password, CancellationToken cancellationToken)
    {
        Pairs.Add((endpoint, password));
        return Task.FromResult(OnPair(endpoint, password));
    }

    public Task<bool> IsMdnsAvailableAsync(CancellationToken cancellationToken) => Task.FromResult(true);

    public Task<IReadOnlyList<MdnsService>> GetMdnsServicesAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<MdnsService>>(Services.ToList());
}

internal sealed class FakeLocator : IAdbLocator
{
    public AdbSelectionResult? Current { get; set; } =
        new(new AdbInstallation(@"C:\adb\adb.exe", new Version(37, 0, 0), AdbSource.RunningServer));

    public Task<AdbSelectionResult> RefreshAsync(CancellationToken cancellationToken) => Task.FromResult(Current!);

    public Task<string?> CheckOverrideAsync(string path, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
}

internal sealed class IdleTracker : IDeviceTracker
{
    public Task RunAsync(Action devicesChanged, CancellationToken cancellationToken) =>
        Task.Delay(Timeout.Infinite, cancellationToken);
}

internal sealed class FakeDiagnostics : IConnectionDiagnostics
{
    public Task<Diagnosis> DiagnoseAsync(FailureFacts facts, CancellationToken cancellationToken) =>
        Task.FromResult(new Diagnosis(FailureKind.Unknown, "unreachable"));
}

internal sealed class FakePortFinder : IPortFinder
{
    public List<string> Searched { get; } = [];
    public List<int> Open { get; } = [];

    public Task<IReadOnlyList<int>> FindOpenPortsAsync(string host, CancellationToken cancellationToken)
    {
        Searched.Add(host);
        return Task.FromResult<IReadOnlyList<int>>(Open.ToList());
    }
}

internal sealed class MemoryProcessedStore : IProcessedStore
{
    public ProcessedData Data { get; private set; } = new();
    public ProcessedData Load() => Data;
    public void Save(ProcessedData data) => Data = data;
}

internal sealed class DiskFileStore : IFileStore
{
    public void CreateDirectory(string path) => Directory.CreateDirectory(path);
    public long? GetLength(string path) => File.Exists(path) ? new FileInfo(path).Length : null;

    public bool TryMove(string source, string destination)
    {
        if (File.Exists(destination)) return false;
        File.Move(source, destination);
        return true;
    }

    public void DeleteIfExists(string path) => File.Delete(path);
    public void DeleteMatching(string directory, string pattern) { }
}

internal sealed class FixedSaveLocation(string folder) : ISaveLocation
{
    public string Resolve(AppSettings settings) => folder;
}

internal sealed class TempFolder : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("zps-test-").FullName;
    public void Dispose() => Directory.Delete(Path, recursive: true);
}
