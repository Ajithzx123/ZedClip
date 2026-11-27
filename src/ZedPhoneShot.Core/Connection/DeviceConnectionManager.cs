using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using ZedPhoneShot.Core.Adb;
using ZedPhoneShot.Core.Common;
using ZedPhoneShot.Core.Configuration;
using ZedPhoneShot.Core.Diagnostics;
using ZedPhoneShot.Core.Pairing;
using ZedPhoneShot.Core.State;

namespace ZedPhoneShot.Core.Connection;

/// <summary>
/// The single owner of the connection state. Public methods only queue a command; all state is changed by
/// <see cref="TickAsync"/>, which one loop calls sequentially. Reconnection never pairs.
/// </summary>
public sealed class DeviceConnectionManager : IPairingHost
{
    private bool _pairing;
    private readonly IAdbService _adb;
    private readonly IAdbLocator _locator;
    private readonly IDeviceTracker _tracker;
    private readonly ISettingsService _settings;
    private readonly IConnectionDiagnostics _diagnostics;
    private readonly TimeProvider _time;
    private readonly ILogger<DeviceConnectionManager> _logger;
    private readonly ConnectionStateMachine _machine;
    private readonly Channel<Action> _commands = Channel.CreateUnbounded<Action>();
    private readonly Dictionary<string, (string? TransportId, string Id)> _ids = new(StringComparer.Ordinal);
    private readonly object _operationGate = new();
    private readonly RepeatLimiter _failureLog;
    private readonly IPortFinder _portFinder;

    private CancellationTokenSource? _operation;
    private CancellationTokenSource? _search;
    private Backoff? _searchBackoff;
    private DateTimeOffset? _nextSearch;
    private CancellationTokenSource? _trackerCancellation;
    private Task _trackerTask = Task.CompletedTask;
    private Backoff _backoff;
    private DateTimeOffset? _nextAttempt;
    private DateTimeOffset? _resumeDue;
    private DateTimeOffset? _networkDue;
    private volatile bool _suspendRequested;
    private bool _suspended;
    private bool _wasConnected;
    private bool _lossAnnounced;
    private string? _userDisconnectedId;
    private string? _pendingDisconnectId;
    private string? _lastDetail;

    public DeviceConnectionManager(
        IAdbService adb, IAdbLocator locator, IDeviceTracker tracker, ISettingsService settings,
        IConnectionDiagnostics diagnostics, IPortFinder portFinder, TimeProvider time,
        ILogger<DeviceConnectionManager> logger)
    {
        _portFinder = portFinder;
        _adb = adb;
        _locator = locator;
        _tracker = tracker;
        _settings = settings;
        _diagnostics = diagnostics;
        _time = time;
        _logger = logger;
        _failureLog = new RepeatLimiter(time, () => TimeSpan.FromMinutes(10));
        _machine = new ConnectionStateMachine(logger);
        _machine.Changed += (previous, next) => StatusChanged?.Invoke(previous, next);
        _backoff = new Backoff(settings.Current.Advanced.ReconnectBackoffSeconds);
    }

    public ConnectionStatus Status => _machine.Current;

    public IReadOnlyList<AvailableDevice> AvailableDevices { get; private set; } = [];

    public event Action<ConnectionStatus, ConnectionStatus>? StatusChanged;
    public event Action<ConnectionNotice>? Notice;

    /// <summary>True after <see cref="Disconnect"/>, until the user reconnects or chooses a device.</summary>
    public bool IsDisconnectedByUser =>
        _userDisconnectedId is { } id && id == _settings.Current.LastDevice?.Id;

    public void DevicesChanged() => Post(() => { });

    public void BeginPairing()
    {
        Post(() => _pairing = true);
        CancelSearch();
    }

    public void EndPairing(SelectedDevice? paired) => Post(() =>
    {
        _pairing = false;
        if (paired is null) return;
        _settings.Update(s => s with { LastDevice = paired });
        _userDisconnectedId = null;
        _wasConnected = false;
        ResetReconnect();
    });

    public void SelectDevice(string id) => Interrupt(() =>
    {
        var device = AvailableDevices.FirstOrDefault(d => d.Id == id);
        if (device is null && _settings.Current.LastDevice?.Id != id) return;
        if (device is not null)
        {
            var endpoint = AdbSerial.Classify(device.Serial) == AdbTransport.Tcp ? device.Serial : null;
            _settings.Update(s => s with { LastDevice = new SelectedDevice(id, device.Model, endpoint) });
        }

        _userDisconnectedId = null;
        _wasConnected = false;
        ResetReconnect();
    });

    /// <summary>Stops monitoring and auto-reconnect for the selected device until the user reconnects.</summary>
    public void Disconnect() => Interrupt(() =>
    {
        _userDisconnectedId = _pendingDisconnectId = _settings.Current.LastDevice?.Id;
        ResetReconnect();
    });

    public void ReconnectNow() => Interrupt(() =>
    {
        _userDisconnectedId = null;
        ResetReconnect();
        _nextAttempt = _time.GetUtcNow();
    });

    /// <summary>Windows is going to sleep: cancel running adb calls at once.</summary>
    public void Suspend()
    {
        _suspendRequested = true;
        lock (_operationGate) _operation?.Cancel();
        Post(() =>
        {
            _suspended = true;
            _resumeDue = null;
        });
    }

    public void Resume() => Post(() =>
    {
        if (_suspended)
            _resumeDue = _time.GetUtcNow() + Seconds(_settings.Current.Advanced.NetworkDebounceSeconds);
        else
            _suspendRequested = false;
    });

    /// <summary>Debounced: the device is re-verified once the network has been quiet for a moment.</summary>
    public void NetworkChanged() => Post(() =>
        _networkDue = _time.GetUtcNow() + Seconds(_settings.Current.Advanced.NetworkDebounceSeconds));

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                var wait = await TickAsync(cancellationToken).ConfigureAwait(false);
                if (!_suspended) StartTracker(cancellationToken);
                using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var delay = Task.Delay(wait, _time, timer.Token);
                var command = _commands.Reader.WaitToReadAsync(timer.Token).AsTask();
                await Task.WhenAny(delay, command).ConfigureAwait(false);
                await timer.CancelAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            await StopTrackerAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Applies queued commands, verifies the device state and returns how long to wait before the next tick.</summary>
    public async Task<TimeSpan> TickAsync(CancellationToken cancellationToken)
    {
        while (_commands.Reader.TryRead(out var command)) command();

        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_operationGate) _operation = operation;
        try
        {
            if (_suspendRequested && !_suspended) return TimeSpan.Zero;
            await EvaluateAsync(operation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("Connection check cancelled");
            return TimeSpan.Zero;
        }
        catch (AdbException ex)
        {
            await HandleAdbFailureAsync(ex, operation.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Connection check failed");
            Transition(new(ConnectionState.Error, "Unexpected error while checking the phone. See the log."));
        }
        finally
        {
            lock (_operationGate) _operation = null;
        }

        return NextWait();
    }

    private async Task EvaluateAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();

        if (_suspended)
        {
            if (_resumeDue is null || now < _resumeDue)
            {
                await StopTrackerAsync().ConfigureAwait(false);
                Transition(new(ConnectionState.Suspended, "Windows is asleep"));
                return;
            }

            // Waking up: adb or its server may have changed while asleep.
            _suspended = _suspendRequested = false;
            _resumeDue = null;
            ResetReconnect();
            _nextAttempt = now;
            Transition(new(_settings.Current.LastDevice is null ? ConnectionState.NoDevice : ConnectionState.Connecting, "Resuming"));
            await _locator.RefreshAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_networkDue is { } due && now >= due)
        {
            _networkDue = null;
            _logger.LogInformation("Network changed; re-verifying the device");
            if (Status.State != ConnectionState.Connected)
            {
                _backoff.Reset();
                _nextAttempt = now;
                _searchBackoff = null;
                _nextSearch = null;
            }
        }

        var selection = _locator.Current;
        if (selection?.Selected is null)
            selection = await _locator.RefreshAsync(cancellationToken).ConfigureAwait(false);
        if (selection.Selected is null)
        {
            AvailableDevices = [];
            var state = selection.Conflict ? ConnectionState.Error : ConnectionState.AdbNotFound;
            if (Status.State != state) Announce(ConnectionNoticeKind.ActionNeeded, selection.Error ?? "ADB not found.");
            Transition(new(state, selection.Error));
            return;
        }

        if (_pairing)
        {
            // Pairing owns adb for now: no reconnect attempts.
            Transition(new(ConnectionState.Pairing, "Pairing a phone", Status.DeviceId, Status.Model));
            return;
        }

        var devices = await _adb.GetDevicesAsync(cancellationToken).ConfigureAwait(false);
        var identified = await IdentifyAsync(devices, cancellationToken).ConfigureAwait(false);
        AvailableDevices = identified
            .Where(d => d.Device.State == AdbDeviceState.Device && d.Id is not null)
            .GroupBy(d => d.Id!)
            .Select(g => Preferred(g.Select(d => d.Device), Status.Serial))
            .Select(d => new AvailableDevice(identified.First(i => i.Device == d).Id!, d.Model ?? d.Serial, d.Serial))
            .ToList();

        var target = _settings.Current.LastDevice;
        if (target is null)
        {
            if (AvailableDevices.Count != 1)
            {
                Transition(new(ConnectionState.NoDevice, AvailableDevices.Count == 0
                    ? "No phone connected"
                    : "Several phones are connected. Choose one from the tray menu."));
                return;
            }

            var only = AvailableDevices[0];
            var endpoint = AdbSerial.Classify(only.Serial) == AdbTransport.Tcp ? only.Serial : null;
            target = new SelectedDevice(only.Id, only.Model, endpoint);
            _settings.Update(s => s with { LastDevice = target });
        }

        var mine = identified
            .Where(d => d.Id == target.Id || (d.Id is null && d.Device.Serial == target.LastEndpoint))
            .Select(d => d.Device)
            .ToList();

        if (_userDisconnectedId == target.Id)
        {
            if (_pendingDisconnectId == target.Id)
            {
                _pendingDisconnectId = null;
                foreach (var device in mine.Where(d => AdbSerial.IsWireless(d.Serial)))
                    await TryDisconnectAsync(device.Serial, cancellationToken).ConfigureAwait(false);
            }

            _wasConnected = false;
            Transition(new(ConnectionState.NoDevice, "Disconnected. Choose Connect to resume.", target.Id, target.Model));
            return;
        }

        var ready = mine.Where(d => d.State == AdbDeviceState.Device).ToList();
        if (ready.Count > 0)
        {
            OnConnected(target, Preferred(ready, Status.Serial));
            return;
        }

        if (mine.Any(d => d.State is AdbDeviceState.Unauthorized or AdbDeviceState.Authorizing))
        {
            const string message = "Accept the debugging prompt on the phone.";
            if (Status.State != ConnectionState.Unauthorized) Announce(ConnectionNoticeKind.ActionNeeded, message);
            Transition(new(ConnectionState.Unauthorized, message, target.Id, target.Model));
            return;
        }

        var wireless = target.LastEndpoint is not null || mine.Any(d => AdbSerial.IsWireless(d.Serial));
        if (!wireless)
        {
            // USB needs no reconnecting; wait for the cable.
            if (_wasConnected) Announce(ConnectionNoticeKind.Lost, $"Lost connection to {target.Model}.");
            _wasConnected = false;
            Transition(new(mine.Count > 0 ? ConnectionState.Offline : ConnectionState.NoDevice,
                $"Waiting for {target.Model}", target.Id, target.Model));
            return;
        }

        var firstContact = !_wasConnected && _backoff.Attempts == 0 &&
                           Status.State is not (ConnectionState.Reconnecting or ConnectionState.Connected);
        if (firstContact) _nextAttempt ??= now;
        _nextAttempt ??= now + _backoff.Next();

        var attemptState = _wasConnected || Status.State == ConnectionState.Reconnecting
            ? ConnectionState.Reconnecting
            : ConnectionState.Connecting;

        if (now < _nextAttempt)
        {
            var waiting = attemptState == ConnectionState.Connecting ? ConnectionState.Reconnecting : attemptState;
            Transition(new(waiting, _lastDetail ?? "Disconnected. Click to reconnect.", target.Id, target.Model));
            return;
        }

        Transition(new(attemptState, $"Connecting to {target.Model}", target.Id, target.Model));
        await AttemptReconnectAsync(target, mine, cancellationToken).ConfigureAwait(false);
    }

    private async Task AttemptReconnectAsync(SelectedDevice target, List<AdbDevice> mine, CancellationToken cancellationToken)
    {
        // A stale "offline" entry blocks a fresh connect to the same address.
        foreach (var stale in mine.Where(d => d.State == AdbDeviceState.Offline && AdbSerial.IsWireless(d.Serial)))
            await TryDisconnectAsync(stale.Serial, cancellationToken).ConfigureAwait(false);

        int? serviceCount = null;
        var endpoints = new List<string>();
        try
        {
            var services = await _adb.GetMdnsServicesAsync(cancellationToken).ConfigureAwait(false);
            serviceCount = services.Count;
            endpoints.AddRange(services
                .Where(s => s.ServiceType == MdnsService.ConnectType && DeviceIdentity.InstanceMatches(s.InstanceName, target.Id))
                .Select(s => s.Endpoint));
        }
        catch (AdbException ex) when (ex.Failure is not (AdbFailure.NotFound or AdbFailure.VersionConflict))
        {
            _logger.LogDebug(ex, "mDNS lookup failed");
        }

        var announced = endpoints.Count > 0;

        // Discovery found nothing: try the last known address.
        if (endpoints.Count == 0 && target.LastEndpoint is not null) endpoints.Add(target.LastEndpoint);

        var (connected, failure) = await TryEndpointsAsync(target, endpoints.Distinct(), searched: false, cancellationToken)
            .ConfigureAwait(false);
        if (connected) return;

        var phone = target.LastEndpoint?[..Math.Max(0, target.LastEndpoint.LastIndexOf(':'))];

        // The phone answers but nothing listens on the old port, and nothing announces a new one.
        if (!announced && failure?.Outcome == ConnectOutcome.Refused && phone is not null &&
            _settings.Current.FindChangedPort && (_nextSearch is null || _time.GetUtcNow() >= _nextSearch))
        {
            Transition(new(Status.State, $"Looking for {target.Model}'s new port", target.Id, target.Model));
            if (await SearchPortsAsync(phone, cancellationToken).ConfigureAwait(false) is not { } ports)
                return; // The user did something else meanwhile; the next check handles it.

            var found = ports.Select(p => $"{phone}:{p}").Where(e => e != target.LastEndpoint).ToList();
            (connected, _) = await TryEndpointsAsync(target, found, searched: true, cancellationToken).ConfigureAwait(false);
            if (connected) return;
        }

        var diagnosis = await _diagnostics.DiagnoseAsync(
            new FailureFacts(
                failure is null ? FailedOperation.Discover : FailedOperation.Connect,
                Connect: failure?.Outcome, PhoneAddress: phone, MdnsServiceCount: serviceCount),
            cancellationToken).ConfigureAwait(false);

        _lastDetail = $"Disconnected. Click to reconnect. {diagnosis.Message}";
        var delay = _backoff.Next();
        _nextAttempt = _time.GetUtcNow() + delay;
        // The first failure of each kind is logged, then only a count now and then.
        if (_failureLog.ShouldEmit($"{target.Id}|{diagnosis.Kind}", out var suppressed))
        {
            _logger.LogInformation(
                "Reconnect attempt {Attempt} for {DeviceId} failed ({Kind}); next in {DelaySeconds}s. {Output} " +
                "({Suppressed} similar failures not logged)",
                _backoff.Attempts, target.Id, diagnosis.Kind, delay.TotalSeconds, failure?.Message, suppressed);
        }

        if (_wasConnected && !_lossAnnounced)
        {
            _lossAnnounced = true;
            Announce(ConnectionNoticeKind.Lost, $"Lost connection to {target.Model}. {diagnosis.Message}");
        }

        Transition(new(ConnectionState.Reconnecting, _lastDetail, target.Id, target.Model));
    }

    /// <summary>
    /// Connects to each address in turn and keeps the first that proves to be the selected phone.
    /// </summary>
    /// <param name="searched">The addresses are open ports found by searching, so any of them may be something else.</param>
    private async Task<(bool Connected, ConnectResult? Failure)> TryEndpointsAsync(
        SelectedDevice target, IEnumerable<string> endpoints, bool searched, CancellationToken cancellationToken)
    {
        ConnectResult? failure = null;
        foreach (var endpoint in endpoints)
        {
            var connected = false;
            try
            {
                var result = await _adb.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
                _logger.Log(result.Succeeded ? LogLevel.Information : LogLevel.Debug,
                    "Reconnect to {Serial}: {Outcome} {Output}", endpoint, result.Outcome, result.Message);
                if (!result.Succeeded)
                {
                    failure = result;
                    continue;
                }

                var devices = await _adb.GetDevicesAsync(cancellationToken).ConfigureAwait(false);
                var device = devices.FirstOrDefault(d => d.Serial == endpoint);
                if (device is not { State: AdbDeviceState.Device }) continue;

                var id = await _adb.GetStableIdAsync(endpoint, cancellationToken).ConfigureAwait(false);
                if (id == target.Id)
                {
                    connected = true;
                    _ids[endpoint] = (device.TransportId, id);
                    OnConnected(target, device);
                    return (true, null);
                }

                _logger.LogWarning("Device at {Serial} is not the selected phone", endpoint);
                // Only undo what this attempt did.
                if (!searched && result.Outcome == ConnectOutcome.Connected)
                    await TryDisconnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
            }
            catch (AdbException ex) when (searched && ex.Failure is not (AdbFailure.NotFound or AdbFailure.VersionConflict))
            {
                _logger.LogDebug(ex, "{Serial} is not usable", endpoint);
            }
            finally
            {
                // A searched port may be something else entirely, and adb then keeps retrying it several times a
                // second until told to stop. So every such attempt that did not succeed is removed, even if the
                // check was interrupted.
                if (searched && !connected)
                    await TryDisconnectAsync(endpoint, CancellationToken.None).ConfigureAwait(false);
            }
        }

        return (false, failure);
    }

    /// <summary>Null when the search was interrupted by a user action.</summary>
    private async Task<IReadOnlyList<int>?> SearchPortsAsync(string host, CancellationToken cancellationToken)
    {
        // Searching is cheap enough once, but not every minute for as long as debugging stays off.
        _searchBackoff ??= new Backoff(_settings.Current.Advanced.PortSearchRepeatSeconds);
        _nextSearch = _time.GetUtcNow() + _searchBackoff.Next();

        using var search = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_operationGate) _search = search;
        try
        {
            return await _portFinder.FindOpenPortsAsync(host, search.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("Port search interrupted");
            return null;
        }
        finally
        {
            lock (_operationGate) _search = null;
        }
    }

    private void CancelSearch()
    {
        lock (_operationGate) _search?.Cancel();
    }

    private void OnConnected(SelectedDevice target, AdbDevice device)
    {
        // The next loss is news again.
        if (Status.State != ConnectionState.Connected) _failureLog.Reset();

        var model = device.Model ?? target.Model;
        var endpoint = device.Transport == AdbTransport.Tcp ? device.Serial : target.LastEndpoint;
        if (endpoint != target.LastEndpoint || model != target.Model)
            _settings.Update(s => s with { LastDevice = new SelectedDevice(target.Id, model, endpoint) });

        if (Status.State != ConnectionState.Connected)
        {
            if (!_wasConnected) Announce(ConnectionNoticeKind.Connected, $"Connected to {model}.");
            else if (_lossAnnounced) Announce(ConnectionNoticeKind.Reconnected, $"Reconnected to {model}.");
        }

        ResetReconnect();
        _wasConnected = true;
        Transition(new(ConnectionState.Connected, null, target.Id, model, device.Serial));
    }

    private async Task<List<(AdbDevice Device, string? Id)>> IdentifyAsync(
        IReadOnlyList<AdbDevice> devices, CancellationToken cancellationToken)
    {
        // Identities of recently seen serials are kept (an offline entry has no other way to be recognised),
        // but bounded so that weeks of changing ports do not accumulate.
        if (_ids.Count > 32)
        {
            foreach (var gone in _ids.Keys.Except(devices.Select(d => d.Serial)).ToList()) _ids.Remove(gone);
        }

        var result = new List<(AdbDevice, string?)>();
        foreach (var device in devices)
        {
            var known = _ids.TryGetValue(device.Serial, out var cached);
            if (device.State == AdbDeviceState.Device && (!known || cached.TransportId != device.TransportId))
            {
                try
                {
                    var id = await _adb.GetStableIdAsync(device.Serial, cancellationToken).ConfigureAwait(false);
                    _ids[device.Serial] = cached = (device.TransportId, id);
                    known = true;
                }
                catch (AdbException ex) when (ex.Failure is not (AdbFailure.NotFound or AdbFailure.VersionConflict))
                {
                    _logger.LogWarning(ex, "Could not identify device {Serial}", device.Serial);
                    known = false;
                }
            }

            // A reused IP:PORT must not inherit an identity once it is live again and could not be verified.
            result.Add((device, known ? cached.Id : DeviceIdentity.FromSerial(device.Serial)));

        }

        return result;
    }

    private static AdbDevice Preferred(IEnumerable<AdbDevice> transports, string? current) =>
        transports
            .OrderBy(d => d.Serial == current ? 0 : 1)
            .ThenBy(d => d.Transport switch { AdbTransport.Usb => 0, AdbTransport.Tcp => 1, _ => 2 })
            .First();

    private async Task TryDisconnectAsync(string serial, CancellationToken cancellationToken)
    {
        try
        {
            await _adb.DisconnectAsync(serial, cancellationToken).ConfigureAwait(false);
        }
        catch (AdbException ex)
        {
            _logger.LogWarning(ex, "Could not disconnect {Serial}", serial);
        }
    }

    private async Task HandleAdbFailureAsync(AdbException ex, CancellationToken cancellationToken)
    {
        _logger.LogWarning(ex, "adb failed during the connection check: {Failure}", ex.Failure);
        if (ex.Failure is AdbFailure.NotFound or AdbFailure.VersionConflict)
        {
            try { await _locator.RefreshAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception inner) when (inner is AdbException or OperationCanceledException)
            {
                _logger.LogWarning(inner, "Could not re-detect adb");
            }
        }

        var state = ex.Failure == AdbFailure.NotFound ? ConnectionState.AdbNotFound : ConnectionState.Error;
        if (_nextAttempt is null || _nextAttempt <= _time.GetUtcNow()) _nextAttempt = _time.GetUtcNow() + _backoff.Next();
        Transition(new(state, ex.Message, _settings.Current.LastDevice?.Id, _settings.Current.LastDevice?.Model));
    }

    private TimeSpan NextWait()
    {
        var advanced = _settings.Current.Advanced;
        var now = _time.GetUtcNow();
        if (_suspended) return _resumeDue is { } resume ? Positive(resume - now) : Timeout.InfiniteTimeSpan;

        var refresh = Status.State is ConnectionState.Connected or ConnectionState.NoDevice
            ? advanced.DeviceRefreshSeconds
            : Math.Min(advanced.DeviceRefreshSeconds, 10);
        var wait = Seconds(refresh);
        if (_nextAttempt is { } attempt) wait = Min(wait, Positive(attempt - now));
        if (_networkDue is { } network) wait = Min(wait, Positive(network - now));
        return wait;

        static TimeSpan Positive(TimeSpan value) => value > TimeSpan.FromMilliseconds(100) ? value : TimeSpan.FromMilliseconds(100);
        static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
    }

    private void ResetReconnect()
    {
        _backoff = new Backoff(_settings.Current.Advanced.ReconnectBackoffSeconds);
        _nextAttempt = null;
        _lossAnnounced = false;
        _lastDetail = null;
        _searchBackoff = null;
        _nextSearch = null;
    }

    private void Transition(ConnectionStatus status) => _machine.TryTransition(status);

    private void Announce(ConnectionNoticeKind kind, string message) => Notice?.Invoke(new(kind, message));

    private void Post(Action command) => _commands.Writer.TryWrite(command);

    /// <summary>A user action: queue it and stop a port search, so that it takes effect at once.</summary>
    private void Interrupt(Action command)
    {
        Post(command);
        CancelSearch();
    }

    private void StartTracker(CancellationToken cancellationToken)
    {
        if (_trackerCancellation is not null) return;
        _trackerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _trackerCancellation.Token;
        _trackerTask = Task.Run(() => Supervisor.RunAsync(
            "device tracker", t => _tracker.RunAsync(DevicesChanged, t), _logger, _time, token), CancellationToken.None);
    }

    private async Task StopTrackerAsync()
    {
        if (_trackerCancellation is null) return;
        await _trackerCancellation.CancelAsync().ConfigureAwait(false);
        await _trackerTask.ConfigureAwait(false);
        _trackerCancellation.Dispose();
        _trackerCancellation = null;
    }

    private static TimeSpan Seconds(double seconds) => TimeSpan.FromSeconds(seconds);
}
