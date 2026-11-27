using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ZedPhoneShot.Core.Adb;
using ZedPhoneShot.Core.Configuration;
using ZedPhoneShot.Core.Screenshots;
using ZedPhoneShot.Infrastructure.Adb;
using ZedPhoneShot.Infrastructure.Network;
using ZedPhoneShot.Infrastructure.Startup;
using ZedPhoneShot.Infrastructure.Storage;
using ZedPhoneShot.Tests.Fakes;

namespace ZedPhoneShot.Tests;

public class InfrastructureTests
{
    private static readonly string Cmd = Environment.GetEnvironmentVariable("ComSpec")!;

    [Fact]
    public async Task Runner_returns_both_streams_and_the_exit_code()
    {
        using var runner = new AdbProcessRunner(new FakeSettings(), NullLogger<AdbProcessRunner>.Instance);
        var result = await runner.RunAsync(Cmd, ["/c", "echo out& echo err 1>&2& exit 3"], TimeSpan.FromSeconds(10), default);
        Assert.Equal(3, result.ExitCode);
        Assert.Contains("out", result.Output);
        Assert.Contains("err", result.Error);
    }

    [Fact]
    public async Task Runner_times_out_and_honours_cancellation()
    {
        using var runner = new AdbProcessRunner(new FakeSettings(), NullLogger<AdbProcessRunner>.Instance);
        string[] slow = ["/c", "ping -n 20 127.0.0.1 >nul"];
        var watch = Stopwatch.StartNew();
        var timeout = await Assert.ThrowsAsync<AdbException>(
            () => runner.RunAsync(Cmd, slow, TimeSpan.FromMilliseconds(300), default));
        Assert.Equal(AdbFailure.TimedOut, timeout.Failure);

        using var cancel = new CancellationTokenSource(300);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => runner.RunAsync(Cmd, slow, TimeSpan.FromSeconds(30), cancel.Token));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15));
    }

    /// <summary>Regression: exiting hung for 30 seconds because a silent "track-devices" ignored cancellation.</summary>
    [Fact]
    public async Task Cancelling_a_silent_long_running_command_returns_promptly()
    {
        using var runner = new AdbProcessRunner(new FakeSettings(), NullLogger<AdbProcessRunner>.Instance);
        using var cancel = new CancellationTokenSource(500);
        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner
            .StreamAsync(Cmd, ["/c", "ping -n 20 127.0.0.1 >nul"], _ => { }, cancel.Token)
            .WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), watch.Elapsed.ToString());
    }

    [Fact]
    public async Task Missing_adb_is_reported()
    {
        using var runner = new AdbProcessRunner(new FakeSettings(), NullLogger<AdbProcessRunner>.Instance);
        var error = await Assert.ThrowsAsync<AdbException>(
            () => runner.RunAsync(@"C:\no\such\adb.exe", ["devices"], TimeSpan.FromSeconds(1), default));
        Assert.Equal(AdbFailure.NotFound, error.Failure);
    }

    [Fact]
    public async Task Pairing_password_never_reaches_logs_results_or_errors()
    {
        var log = new CapturingLogger<AdbProcessRunner>();
        using var runner = new AdbProcessRunner(new FakeSettings(), log);
        // cmd.exe stands in for adb: it ignores these arguments and exits because its input is closed.
        var result = await runner.RunAsync(Cmd, ["pair", "10.0.0.2:1", "TopSecret2"], TimeSpan.FromSeconds(10), default);
        Assert.DoesNotContain("TopSecret2", result.Combined);
        Assert.DoesNotContain(log.Messages, m => m.Contains("TopSecret2"));
        Assert.Contains(log.Messages, m => m.Contains("******"));
    }

    [Fact]
    public async Task Disconnect_without_a_target_is_refused()
    {
        var service = Service(_ => "", new FakeBrowser());
        await Assert.ThrowsAsync<ArgumentException>(() => service.DisconnectAsync("  ", default));
    }

    [Fact]
    public async Task Own_discovery_is_used_only_when_adb_lists_nothing()
    {
        var browser = new FakeBrowser();
        browser.Services.Add(new("adb-own", MdnsService.ConnectType, "10.0.0.9", 1));

        var empty = Service(_ => "List of discovered mdns services\n", browser);
        Assert.Equal("adb-own", Assert.Single(await empty.GetMdnsServicesAsync(default)).InstanceName);
        Assert.Equal(1, browser.Calls);

        var listing = Service(_ => "adb-adb\t_adb-tls-connect._tcp\t10.0.0.2:5\n", browser);
        Assert.Equal("adb-adb", Assert.Single(await listing.GetMdnsServicesAsync(default)).InstanceName);
        Assert.Equal(1, browser.Calls);
    }

    [Fact]
    public async Task Locator_explains_why_a_chosen_adb_is_refused()
    {
        using var folder = new TempFolder();
        var server = Touch(folder, "server");
        var chosen = Touch(folder, "chosen");
        var runner = new ScriptedRunner(path => path == server ? "Version 37.0.0" : "Version 34.0.0");
        var inspector = new FakeInspector { Owner = new PortOwner(42, server) };
        using var locator = new AdbLocator(inspector, new FakeFinder(), runner, new FakeSettings(), NullLogger<AdbLocator>.Instance);

        Assert.Contains("restart the shared server", await locator.CheckOverrideAsync(chosen, default));
        Assert.Null(await locator.CheckOverrideAsync(server, default));
        Assert.Contains("not found", await locator.CheckOverrideAsync(chosen + "x", default));
        inspector.Owner = null;
        Assert.Null(await locator.CheckOverrideAsync(chosen, default));
    }

    [Fact]
    public void Start_with_windows_adds_repairs_and_removes_its_entry()
    {
        const string key = @"Software\ZedPhoneShot.Tests\Run";
        try
        {
            var startup = new StartupRegistration(NullLogger<StartupRegistration>.Instance, key);
            string? Value()
            {
                using var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key);
                return run?.GetValue("ZedPhoneShot") as string;
            }

            Assert.True(startup.Apply(true, @"C:\old\ZedPhoneShot.exe"));
            Assert.Equal("\"C:\\old\\ZedPhoneShot.exe\" --minimized", Value());
            Assert.True(startup.Apply(true, @"D:\new\ZedPhoneShot.exe"));
            Assert.Contains(@"D:\new", Value());
            Assert.True(startup.Apply(false, @"D:\new\ZedPhoneShot.exe"));
            Assert.Null(Value());
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\ZedPhoneShot.Tests", throwOnMissingSubKey: false);
        }
    }

    private static AdbService Service(Func<string, string> output, IMdnsBrowser browser) => new(
        new ScriptedRunner(output), new FakeProvider(), new FakeSettings(), browser, NullLogger<AdbService>.Instance);

    private sealed class FakeBrowser : IMdnsBrowser
    {
        public List<MdnsService> Services { get; } = [];
        public int Calls { get; private set; }

        public Task<IReadOnlyList<MdnsService>> BrowseAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<IReadOnlyList<MdnsService>>(Services);
        }
    }

    [Fact]
    public async Task Locator_uses_the_running_server_and_refuses_a_mismatched_override()
    {
        using var folder = new TempFolder();
        var server = Touch(folder, "server");
        var chosen = Touch(folder, "chosen");
        var runner = new ScriptedRunner(path => path == server ? "Version 37.0.0" : "Version 34.0.0");
        var inspector = new FakeInspector { Owner = new PortOwner(42, server) };
        var settings = new FakeSettings(new AppSettings { AdbPathOverride = chosen });
        using var locator = new AdbLocator(inspector, new FakeFinder(), runner, settings, NullLogger<AdbLocator>.Instance);

        var installation = await locator.RequireAsync(default);
        Assert.Equal(server, installation.Path);
        Assert.Contains("34.0.0", locator.Current!.Warning);

        // The server stops: the next command re-selects without being asked.
        inspector.Owner = null;
        Assert.Equal(chosen, (await locator.RequireAsync(default)).Path);

        // Another tool starts a different server: never run the old choice against it.
        inspector.Owner = new PortOwner(43, server);
        Assert.Equal(server, (await locator.RequireAsync(default)).Path);

        inspector.Owner = new PortOwner(44, null);
        var conflict = await Assert.ThrowsAsync<AdbException>(() => locator.RequireAsync(default));
        Assert.Equal(AdbFailure.VersionConflict, conflict.Failure);
    }

    [Fact]
    public void Finder_labels_sdk_and_path_copies_without_duplicates()
    {
        var environment = new Dictionary<string, string>
        {
            ["LOCALAPPDATA"] = @"C:\Users\u\AppData\Local",
            ["PATH"] = @"C:\Users\u\AppData\Local\Android\Sdk\platform-tools;D:\tools\;""bad|entry"";relative",
        };
        var finder = new AdbCandidateFinder(
            name => environment.GetValueOrDefault(name),
            path => path.StartsWith(@"C:\Users", StringComparison.OrdinalIgnoreCase) || path.StartsWith(@"D:\tools", StringComparison.Ordinal));

        Assert.Equal(
            [AdbSource.AndroidSdk, AdbSource.Path],
            finder.Find().Select(f => f.Source));
    }

    [Fact]
    public async Task Port_finder_reports_only_open_ports_and_does_so_quickly()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            var first = Math.Max(1, port - 1000);
            var finder = new TcpPortFinder(new FakeSettings(new AppSettings
            {
                Advanced = new AdvancedSettings { PortSearchFirstPort = first, PortSearchLastPort = Math.Min(65535, port + 1000) },
            }), NullLogger<TcpPortFinder>.Instance);
            var watch = Stopwatch.StartNew();

            // Other programs may listen nearby, so only the expected port is required.
            Assert.Contains(port, await finder.FindOpenPortsAsync("127.0.0.1", default));
            // Refused connections must not be retried for seconds each.
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), watch.Elapsed.ToString());
        }
        finally
        {
            listener.Stop();
        }
    }

    [Theory]
    [InlineData("192.168.137.31", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("192.169.0.1", false)]
    public void Only_private_addresses_are_ever_searched(string address, bool local) =>
        Assert.Equal(local, TcpPortFinder.IsLocal(System.Net.IPAddress.Parse(address)));

    [Fact]
    public void Server_inspector_finds_the_process_listening_on_a_port()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var owner = new AdbServerInspector().Find(((System.Net.IPEndPoint)listener.LocalEndpoint).Port);
            Assert.Equal(Environment.ProcessId, owner!.ProcessId);
            Assert.Equal(Environment.ProcessPath, owner.ExecutablePath, ignoreCase: true);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public void Settings_round_trip_atomically_and_corruption_is_backed_up()
    {
        using var folder = new TempFolder();
        var paths = new AppPaths(folder.Path, folder.Path, folder.Path);
        var service = new SettingsService(paths, NullLogger<SettingsService>.Instance);
        Assert.True(File.Exists(paths.SettingsFile));

        var changes = 0;
        service.Changed += _ => changes++;
        service.Update(s => s with { PollIntervalSeconds = 2, LastDevice = new SelectedDevice("id", "model", "1.2.3.4:5") });
        var reloaded = new SettingsService(paths, NullLogger<SettingsService>.Instance).Current;
        Assert.Equal(2, reloaded.PollIntervalSeconds);
        Assert.Equal("1.2.3.4:5", reloaded.LastDevice!.LastEndpoint);
        Assert.Equal(1, changes);

        File.WriteAllText(paths.SettingsFile, "{ not json");
        var recovered = new SettingsService(paths, NullLogger<SettingsService>.Instance).Current;
        Assert.Equal(1, recovered.PollIntervalSeconds);
        Assert.Single(Directory.GetFiles(folder.Path, "settings.json.corrupt-*"));
        Assert.Empty(Directory.GetFiles(folder.Path, "*.tmp"));
    }

    [Fact]
    public void Partial_settings_keep_the_other_defaults()
    {
        using var folder = new TempFolder();
        var paths = new AppPaths(folder.Path, folder.Path, folder.Path);
        File.WriteAllText(paths.SettingsFile, """{ "autoCopyToClipboard": false, "advanced": { "pullTimeoutSeconds": 90 }, }""");
        var settings = new SettingsService(paths, NullLogger<SettingsService>.Instance).Current;
        Assert.False(settings.AutoCopyToClipboard);
        Assert.True(settings.NotificationsEnabled);
        Assert.Equal(90, settings.Advanced.PullTimeoutSeconds);
        Assert.Equal(5, settings.Advanced.ShellTimeoutSeconds);
    }

    [Fact]
    public void Processed_store_round_trips_and_survives_corruption()
    {
        using var folder = new TempFolder();
        var paths = new AppPaths(folder.Path, folder.Path, folder.Path);
        var store = new JsonProcessedStore(paths, NullLogger<JsonProcessedStore>.Instance);
        var tracker = new ProcessedFileTracker(store, TimeProvider.System);
        var file = new RemoteFile("/a/b.png", 1, 2);
        tracker.Add("dev", file, @"C:\x\b.png");
        tracker.Save();

        var again = new ProcessedFileTracker(store, TimeProvider.System);
        Assert.True(again.Contains("dev", file));
        Assert.Equal(@"C:\x\b.png", again.LastDownloadedPath);

        File.WriteAllText(paths.ProcessedFile, "garbage");
        Assert.Empty(store.Load().Devices);
    }

    [Fact]
    public void File_store_does_not_overwrite()
    {
        using var folder = new TempFolder();
        var store = new FileStore(NullLogger<FileStore>.Instance);
        var source = Touch(folder, "source");
        var target = Touch(folder, "target");
        Assert.False(store.TryMove(source, target));
        Assert.True(File.Exists(source));
        Assert.True(store.TryMove(source, target + "2"));
    }

    private static string Touch(TempFolder folder, string name)
    {
        var path = Path.Combine(folder.Path, name);
        File.WriteAllText(path, name);
        return path;
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception) + exception);
    }

    private sealed class FakeProvider : IAdbInstallationProvider
    {
        public Task<AdbInstallation> RequireAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new AdbInstallation("adb", new Version(37, 0), AdbSource.Path));

        public bool IsServerRunning() => true;
    }

    private sealed class ScriptedRunner(Func<string, string> output) : IAdbProcessRunner
    {
        public Task<ProcessResult> RunAsync(string adbPath, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken) =>
            Task.FromResult(new ProcessResult(0, output(adbPath), "", TimeSpan.Zero));

        public Task<int> StreamAsync(string adbPath, IReadOnlyList<string> arguments, Action<string> output1, CancellationToken cancellationToken) =>
            Task.FromResult(0);
    }

    private sealed class FakeInspector : IAdbServerInspector
    {
        public PortOwner? Owner { get; set; }
        public PortOwner? Find(int port) => Owner;
    }

    private sealed class FakeFinder : IAdbCandidateFinder
    {
        public IReadOnlyList<FoundAdb> Find() => [];
    }
}
