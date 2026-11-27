using Microsoft.Extensions.Logging.Abstractions;
using ZedPhoneShot.Core.Adb;
using ZedPhoneShot.Core.Configuration;
using ZedPhoneShot.Core.Connection;
using ZedPhoneShot.Core.State;
using ZedPhoneShot.Tests.Fakes;

namespace ZedPhoneShot.Tests;

public class ConnectionManagerTests
{
    private const string Endpoint = "192.168.137.31:38041";
    private readonly ManualTime _time = new();
    private readonly FakeAdb _adb = new();
    private readonly FakeSettings _settings;
    private readonly FakeLocator _locator = new();
    private readonly FakePortFinder _ports = new();
    private readonly DeviceConnectionManager _manager;
    private readonly List<ConnectionNoticeKind> _notices = [];

    public ConnectionManagerTests()
    {
        _settings = new FakeSettings(new AppSettings { LastDevice = new SelectedDevice("abc123", "Pixel", Endpoint) });
        _manager = new DeviceConnectionManager(_adb, _locator, new IdleTracker(), _settings,
            new FakeDiagnostics(), _ports, _time, NullLogger<DeviceConnectionManager>.Instance);
        _manager.Notice += n => _notices.Add(n.Kind);
    }

    private Task<TimeSpan> Tick() => _manager.TickAsync(CancellationToken.None);

    [Fact]
    public async Task Connected_means_listed_in_device_state()
    {
        _adb.AddDevice(Endpoint, "abc123");
        await Tick();
        Assert.Equal(ConnectionState.Connected, _manager.Status.State);
        Assert.Equal(Endpoint, _manager.Status.Serial);
        Assert.Equal([ConnectionNoticeKind.Connected], _notices);
    }

    [Fact]
    public async Task A_successful_connect_alone_is_not_connected()
    {
        _adb.OnConnect = _ => new(ConnectOutcome.Connected, "connected to x");
        await Tick();
        Assert.NotEqual(ConnectionState.Connected, _manager.Status.State);
    }

    private void OnlyPort(int port, string id) => _adb.OnConnect = endpoint =>
    {
        if (!endpoint.EndsWith($":{port}", StringComparison.Ordinal)) return new(ConnectOutcome.Refused, "refused");
        _adb.AddDevice(endpoint, id);
        return new(ConnectOutcome.Connected, "ok");
    };

    [Fact]
    public async Task A_changed_port_that_is_not_announced_is_found_and_remembered()
    {
        _ports.Open.AddRange([38041, 40000, 43299]);
        OnlyPort(43299, "abc123");

        await Tick();

        Assert.Equal(["192.168.137.31"], _ports.Searched);
        Assert.Equal([Endpoint, "192.168.137.31:40000", "192.168.137.31:43299"], _adb.Connects);
        // The unrelated open port leaves nothing behind in adb.
        Assert.Equal(["192.168.137.31:40000"], _adb.Disconnects);
        Assert.Equal(ConnectionState.Connected, _manager.Status.State);
        Assert.Equal("192.168.137.31:43299", _settings.Current.LastDevice!.LastEndpoint);
    }

    [Fact]
    public async Task Another_device_found_by_the_search_is_not_kept()
    {
        _ports.Open.Add(43299);
        OnlyPort(43299, "stranger");

        await Tick();

        Assert.Equal(["192.168.137.31:43299"], _adb.Disconnects);
        Assert.NotEqual(ConnectionState.Connected, _manager.Status.State);
        Assert.Equal(Endpoint, _settings.Current.LastDevice!.LastEndpoint);
    }

    /// <summary>Found live: adb retried a non-debugging port several times a second until disconnected.</summary>
    [Theory]
    [InlineData(ConnectOutcome.Connected)]
    [InlineData(ConnectOutcome.AlreadyConnected)]
    [InlineData(ConnectOutcome.Failed)]
    [InlineData(ConnectOutcome.TimedOut)]
    public async Task Every_unsuccessful_searched_port_is_removed_from_adb(ConnectOutcome outcome)
    {
        _ports.Open.Add(46888);
        _adb.OnConnect = endpoint =>
        {
            if (endpoint == Endpoint) return new(ConnectOutcome.Refused, "refused");
            if (outcome is ConnectOutcome.Connected or ConnectOutcome.AlreadyConnected)
                _adb.AddDevice(endpoint, "?", AdbDeviceState.Offline);
            return new(outcome, "x");
        };

        await Tick();

        Assert.Equal(["192.168.137.31:46888"], _adb.Disconnects);
        Assert.Empty(_adb.Devices);
    }

    [Fact]
    public async Task Searches_are_spaced_out_and_a_user_reconnect_searches_at_once()
    {
        for (var i = 0; i < 10; i++)
        {
            await Tick();
            _time.Advance(20);
        }

        // At once, then after 60 s; the next is 300 s later.
        Assert.Equal(2, _ports.Searched.Count);
        Assert.True(_adb.Connects.Count >= 5);

        _manager.ReconnectNow();
        await Tick();
        Assert.Equal(3, _ports.Searched.Count);
    }

    [Theory]
    [InlineData(ConnectOutcome.TimedOut)]
    [InlineData(ConnectOutcome.Unreachable)]
    public async Task A_phone_that_does_not_answer_is_not_searched(ConnectOutcome outcome)
    {
        _adb.OnConnect = _ => new(outcome, "no");
        await Tick();
        Assert.Empty(_ports.Searched);
    }

    [Fact]
    public async Task No_search_when_the_port_is_announced_or_the_setting_is_off()
    {
        _adb.Services.Add(new("adb-abc123-Qx", MdnsService.ConnectType, "192.168.137.31", 45555));
        await Tick();
        Assert.Empty(_ports.Searched);

        _adb.Services.Clear();
        _settings.Update(s => s with { FindChangedPort = false });
        _time.Advance(100);
        await Tick();
        Assert.Empty(_ports.Searched);
    }

    [Fact]
    public async Task Disconnect_stops_a_running_search()
    {
        var finder = new BlockingFinder();
        var manager = new DeviceConnectionManager(_adb, _locator, new IdleTracker(), _settings,
            new FakeDiagnostics(), finder, _time, NullLogger<DeviceConnectionManager>.Instance);

        var tick = manager.TickAsync(CancellationToken.None);
        await finder.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        manager.Disconnect();
        await tick.WaitAsync(TimeSpan.FromSeconds(5));

        await manager.TickAsync(CancellationToken.None);
        Assert.Equal(ConnectionState.NoDevice, manager.Status.State);
    }

    private sealed class BlockingFinder : IPortFinder
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<int>> FindOpenPortsAsync(string host, CancellationToken cancellationToken)
        {
            Started.SetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return [];
        }
    }

    [Fact]
    public async Task Repeated_reconnect_failures_are_not_logged_every_time()
    {
        var log = new Messages();
        var manager = new DeviceConnectionManager(_adb, _locator, new IdleTracker(), _settings,
            new FakeDiagnostics(), _ports, _time, log);

        for (var i = 0; i < 8; i++)
        {
            await manager.TickAsync(CancellationToken.None);
            _time.Advance(60);
        }

        Assert.True(_adb.Connects.Count >= 5);
        Assert.Single(log.Information, m => m.Contains("failed ("));
        Assert.True(log.Information.Count <= 4, string.Join("\n", log.Information));
    }

    private sealed class Messages : Microsoft.Extensions.Logging.ILogger<DeviceConnectionManager>
    {
        public List<string> Information { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= Microsoft.Extensions.Logging.LogLevel.Information) Information.Add(formatter(state, exception));
        }
    }

    [Fact]
    public async Task Startup_connects_to_the_last_known_address_immediately()
    {
        _adb.OnConnect = endpoint =>
        {
            _adb.AddDevice(endpoint, "abc123");
            return new(ConnectOutcome.Connected, "ok");
        };
        await Tick();
        Assert.Equal([Endpoint], _adb.Connects);
        Assert.Equal(ConnectionState.Connected, _manager.Status.State);
    }

    [Fact]
    public async Task Loss_backs_off_and_announces_only_after_the_first_failed_attempt()
    {
        _adb.AddDevice(Endpoint, "abc123");
        await Tick();
        _adb.Devices.Clear();

        var wait = await Tick();
        Assert.Equal(ConnectionState.Reconnecting, _manager.Status.State);
        Assert.Equal(2, wait.TotalSeconds);
        Assert.Empty(_adb.Connects);
        Assert.DoesNotContain(ConnectionNoticeKind.Lost, _notices);

        _time.Advance(2);
        wait = await Tick();
        Assert.Single(_adb.Connects);
        Assert.Equal(5, wait.TotalSeconds);
        Assert.Contains(ConnectionNoticeKind.Lost, _notices);

        _time.Advance(5);
        await Tick();
        Assert.Equal(2, _adb.Connects.Count);
        Assert.Single(_notices, ConnectionNoticeKind.Lost);

        _adb.AddDevice(Endpoint, "abc123");
        await Tick();
        Assert.Equal(ConnectionState.Connected, _manager.Status.State);
        Assert.Equal(ConnectionNoticeKind.Reconnected, _notices[^1]);
    }

    [Fact]
    public async Task Reconnect_uses_the_new_port_found_by_mdns_for_this_phone_only()
    {
        _adb.Services.Add(new("adb-other999-zz", MdnsService.ConnectType, "192.168.137.40", 1111));
        _adb.Services.Add(new("adb-abc123-Qx", MdnsService.ConnectType, "192.168.137.31", 45555));
        _adb.OnConnect = endpoint =>
        {
            _adb.AddDevice(endpoint, "abc123");
            return new(ConnectOutcome.Connected, "ok");
        };
        await Tick();
        Assert.Equal(["192.168.137.31:45555"], _adb.Connects);
        Assert.Equal("192.168.137.31:45555", _settings.Current.LastDevice!.LastEndpoint);
    }

    [Fact]
    public async Task A_different_phone_at_the_old_address_is_disconnected()
    {
        _adb.OnConnect = endpoint =>
        {
            _adb.AddDevice(endpoint, "stranger");
            return new(ConnectOutcome.Connected, "ok");
        };
        await Tick();
        Assert.Equal([Endpoint], _adb.Disconnects);
        Assert.NotEqual(ConnectionState.Connected, _manager.Status.State);
    }

    [Fact]
    public async Task Disconnect_drops_only_this_phone_and_stops_reconnecting()
    {
        _adb.AddDevice(Endpoint, "abc123");
        _adb.AddDevice("USB999", "other");
        await Tick();
        _manager.Disconnect();
        await Tick();
        _time.Advance(300);
        await Tick();
        Assert.Equal([Endpoint], _adb.Disconnects);
        Assert.Empty(_adb.Connects);
        Assert.Equal(ConnectionState.NoDevice, _manager.Status.State);

        _manager.ReconnectNow();
        await Tick();
        Assert.Single(_adb.Connects);
    }

    [Fact]
    public async Task Unauthorized_asks_the_user_and_does_not_connect()
    {
        _adb.AddDevice(Endpoint, "abc123", AdbDeviceState.Unauthorized);
        await Tick();
        Assert.Equal(ConnectionState.Unauthorized, _manager.Status.State);
        Assert.Equal([ConnectionNoticeKind.ActionNeeded], _notices);
        Assert.Empty(_adb.Connects);
    }

    [Fact]
    public async Task Usb_unplug_waits_without_connecting()
    {
        _settings.Update(s => s with { LastDevice = new SelectedDevice("USB1", "Pixel", null) });
        _adb.AddDevice("USB1", "USB1");
        await Tick();
        _adb.Devices.Clear();
        _time.Advance(100);
        await Tick();
        Assert.Equal(ConnectionState.NoDevice, _manager.Status.State);
        Assert.Empty(_adb.Connects);
    }

    [Fact]
    public async Task Several_devices_without_a_choice_are_not_picked_automatically()
    {
        _settings.Update(s => s with { LastDevice = null });
        _adb.AddDevice("USB1", "one");
        _adb.AddDevice("USB2", "two");
        await Tick();
        Assert.Equal(ConnectionState.NoDevice, _manager.Status.State);
        _manager.SelectDevice("two");
        await Tick();
        Assert.Equal("USB2", _manager.Status.Serial);
    }

    [Fact]
    public async Task Suspend_stops_work_and_resume_verifies_again_after_the_debounce()
    {
        _adb.AddDevice(Endpoint, "abc123");
        await Tick();
        _manager.Suspend();
        await Tick();
        Assert.Equal(ConnectionState.Suspended, _manager.Status.State);
        _manager.Resume();
        await Tick();
        Assert.Equal(ConnectionState.Suspended, _manager.Status.State);
        _time.Advance(3);
        await Tick();
        Assert.Equal(ConnectionState.Connected, _manager.Status.State);
    }

    [Fact]
    public async Task Missing_adb_is_a_state_not_a_crash()
    {
        _locator.Current = new(null, "ADB not found.");
        await Tick();
        Assert.Equal(ConnectionState.AdbNotFound, _manager.Status.State);
    }
}
