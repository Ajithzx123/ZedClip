using Microsoft.Extensions.Logging;
using ZedClip.Core.Adb;
using ZedClip.Core.Configuration;
using ZedClip.Core.Diagnostics;

namespace ZedClip.Core.Pairing;

/// <summary>
/// Runs one pairing session at a time, by QR code or by hand: discover, pair, connect, verify.
/// It knows nothing about the UI, and only ever pairs with the service it was asked to.
/// </summary>
public sealed class PairingService(
    IAdbService adb,
    IAdbLocator locator,
    IPairingHost host,
    IConnectionDiagnostics diagnostics,
    ISettingsService settings,
    TimeProvider time,
    ILogger<PairingService> logger) : IDisposable
{
    private readonly SemaphoreSlim _session = new(1, 1);
    private readonly object _gate = new();
    private CancellationTokenSource? _current;

    /// <summary>Cancels the running session, if any, for example when the app exits or Windows sleeps.</summary>
    public void Cancel()
    {
        lock (_gate) _current?.Cancel();
    }

    public Task<PairingOutcome> PairWithQrAsync(
        PairingCredentials credentials, IProgress<PairingProgress> progress, CancellationToken cancellationToken) =>
        RunSessionAsync(progress, session => QrAsync(credentials, session), cancellationToken);

    public Task<PairingOutcome> PairManuallyAsync(
        ManualPairingRequest request, IProgress<PairingProgress> progress, CancellationToken cancellationToken) =>
        RunSessionAsync(progress, session => ManualAsync(request, session), cancellationToken);

    /// <summary>
    /// Cancels the session. The semaphore is left alone: a session that is still unwinding releases it, and it
    /// holds nothing that needs disposing.
    /// </summary>
    public void Dispose() => Cancel();

    private async Task<PairingOutcome> RunSessionAsync(
        IProgress<PairingProgress> progress, Func<Session, Task<PairingOutcome>> run, CancellationToken cancellationToken)
    {
        if (!await _session.WaitAsync(0, CancellationToken.None).ConfigureAwait(false))
            return new(PairingStage.Busy, "Another pairing session is already running.");

        var started = time.GetTimestamp();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var timeout = TimeSpan.FromSeconds(settings.Current.Advanced.PairingSessionTimeoutSeconds);
        using var expiry = new CancellationTokenSource(timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token, expiry.Token);
        var session = new Session(progress, linked.Token);
        lock (_gate) _current = cancel;
        PairingOutcome outcome;
        try
        {
            var selection = locator.Current?.Selected is null
                ? await locator.RefreshAsync(linked.Token).ConfigureAwait(false)
                : locator.Current;
            if (selection.Selected is not { } adbInUse)
            {
                outcome = new(PairingStage.Failed, selection.Error ?? "ADB not found.");
            }
            else
            {
                session.CanPair = adbInUse.SupportsWirelessPairing;
                session.AdbVersion = adbInUse.Version;

                try
                {
                    outcome = await run(session).ConfigureAwait(false);
                }
                finally
                {
                    if (session.Began) host.EndPairing(session.Paired);
                }
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            outcome = new(PairingStage.Cancelled, "Pairing cancelled.");
        }
        catch (OperationCanceledException) when (expiry.IsCancellationRequested)
        {
            outcome = await ExpiredAsync(session, cancel.Token).ConfigureAwait(false);
        }
        catch (AdbException ex)
        {
            logger.LogWarning(ex, "Pairing failed: {Failure}", ex.Failure);
            outcome = new(PairingStage.Failed, ex.Message);
        }
        finally
        {
            lock (_gate) _current = null;
            _session.Release();
        }

        logger.LogInformation("Pairing session ended: {Stage} ({Failure}) after {DurationMs}ms: {Message}",
            outcome.Stage, outcome.Failure, (long)time.GetElapsedTime(started).TotalMilliseconds, outcome.Message);
        progress.Report(new(outcome.Stage, outcome.Message));
        return outcome;
    }

    private async Task<PairingOutcome> QrAsync(PairingCredentials credentials, Session session)
    {
        try
        {
            if (!session.CanPair) return TooOld(session);

            var note = "Waiting for you to scan the code…";
            if (!await adb.IsMdnsAvailableAsync(session.Token).ConfigureAwait(false))
                note += " ADB's discovery is unavailable; if nothing happens, use the Manual tab.";
            session.Report(PairingStage.WaitingForScan, note);

            MdnsService? service = null;
            while (service is null)
            {
                var services = await adb.GetMdnsServicesAsync(session.Token).ConfigureAwait(false);
                session.ServicesSeen = Math.Max(session.ServicesSeen, services.Count);
                // Only the service named in our QR code; every other device on the network is ignored.
                service = services.FirstOrDefault(s =>
                    s.ServiceType == MdnsService.PairingType && s.InstanceName == credentials.ServiceName);
                if (service is null) await DelayAsync(session.Token).ConfigureAwait(false);
            }

            // Only now does pairing take over: while the code merely waits to be scanned, a phone that is
            // already paired can still reconnect and sync.
            Begin(session);
            session.PhoneAddress = service.Address;
            session.Report(PairingStage.PhoneFound, "Phone found.");
            session.Report(PairingStage.Pairing, "Pairing…");
            var pair = await adb.PairAsync(service.Endpoint, credentials.Password, session.Token).ConfigureAwait(false);
            if (!pair.Succeeded) return await PairFailedAsync(pair, session).ConfigureAwait(false);

            return await ConnectAsync(pair.Guid, endpoint: null, session).ConfigureAwait(false);
        }
        finally
        {
            credentials.Clear();
        }
    }

    private void Begin(Session session)
    {
        session.Began = true;
        host.BeginPairing();
    }

    private async Task<PairingOutcome> ManualAsync(ManualPairingRequest request, Session session)
    {
        Begin(session);
        session.PhoneAddress = ManualPairingInput.HostOf(request.ConnectEndpoint);
        string? guid = null;
        if (request is { PairEndpoint: { } pairEndpoint, Code: { } code })
        {
            if (!session.CanPair) return TooOld(session);
            session.Report(PairingStage.Pairing, "Pairing…");
            var pair = await adb.PairAsync(pairEndpoint, code, session.Token).ConfigureAwait(false);
            if (!pair.Succeeded) return await PairFailedAsync(pair, session).ConfigureAwait(false);
            guid = pair.Guid;
        }

        return await ConnectAsync(guid, request.ConnectEndpoint, session).ConfigureAwait(false);
    }

    /// <summary>
    /// Connects the phone that was just paired. adb may connect it on its own through mDNS, so the device list
    /// is checked before every attempt and the phone is never connected twice.
    /// </summary>
    private async Task<PairingOutcome> ConnectAsync(string? guid, string? endpoint, Session session)
    {
        session.Report(PairingStage.Connecting, "Connecting…");
        var deadline = time.GetUtcNow() + TimeSpan.FromSeconds(settings.Current.Advanced.ConnectTimeoutSeconds);
        ConnectResult? failure = null;
        int? serviceCount = null;

        while (true)
        {
            var devices = await adb.GetDevicesAsync(session.Token).ConfigureAwait(false);
            var device = devices.FirstOrDefault(d => Matches(d.Serial, guid, endpoint, session.PhoneAddress));
            if (device is { State: AdbDeviceState.Device })
                return await VerifiedAsync(device, session).ConfigureAwait(false);
            if (device is { State: AdbDeviceState.Unauthorized })
                return new(PairingStage.Failed, "Accept the debugging prompt on the phone, then try again.",
                    FailureKind.Unauthorized);

            var target = endpoint;
            if (endpoint is not null)
            {
                // The typed address may belong to a phone adb already connected under its mDNS name.
                var services = await adb.GetMdnsServicesAsync(session.Token).ConfigureAwait(false);
                var name = services.FirstOrDefault(s =>
                    s.ServiceType == MdnsService.ConnectType && s.Endpoint == endpoint)?.InstanceName;
                var existing = devices.FirstOrDefault(d =>
                    name is not null && d.State == AdbDeviceState.Device && Matches(d.Serial, name, endpoint, null));
                if (existing is not null) return await VerifiedAsync(existing, session).ConfigureAwait(false);
            }
            else
            {
                var services = await adb.GetMdnsServicesAsync(session.Token).ConfigureAwait(false);
                serviceCount = services.Count;
                var connect = services.Where(s => s.ServiceType == MdnsService.ConnectType).ToList();
                // By the identifier reported while pairing first, then by the address that was paired.
                target = (connect.FirstOrDefault(s => s.InstanceName == guid) ??
                          connect.FirstOrDefault(s => s.Address == session.PhoneAddress))?.Endpoint;
            }

            if (target is not null)
            {
                var result = await adb.ConnectAsync(target, session.Token).ConfigureAwait(false);
                if (result.Succeeded)
                {
                    devices = await adb.GetDevicesAsync(session.Token).ConfigureAwait(false);
                    device = devices.FirstOrDefault(d => d.Serial == target && d.State == AdbDeviceState.Device);
                    if (device is not null) return await VerifiedAsync(device, session).ConfigureAwait(false);
                }
                else
                {
                    failure = result;
                    // A typed address will not start working by retrying a rejected key or a closed port.
                    if (endpoint is not null) break;
                }
            }

            if (time.GetUtcNow() >= deadline) break;
            await DelayAsync(session.Token).ConfigureAwait(false);
        }

        var diagnosis = await diagnostics.DiagnoseAsync(
            new FailureFacts(
                failure is null ? FailedOperation.Discover : FailedOperation.Connect,
                Connect: failure?.Outcome, PhoneAddress: session.PhoneAddress, MdnsServiceCount: serviceCount),
            session.Token).ConfigureAwait(false);
        return new(PairingStage.Failed, diagnosis.Message, diagnosis.Kind);
    }

    private async Task<PairingOutcome> VerifiedAsync(AdbDevice device, Session session)
    {
        var id = await adb.GetStableIdAsync(device.Serial, session.Token).ConfigureAwait(false);
        var model = device.Model ?? id;
        session.Paired = new SelectedDevice(
            id, model, device.Transport == AdbTransport.Tcp ? device.Serial : null);
        return new(PairingStage.Connected, $"Connected to {model}.");
    }

    private async Task<PairingOutcome> PairFailedAsync(PairResult pair, Session session)
    {
        logger.LogWarning("adb pair failed: {Outcome} {Output}", pair.Outcome, pair.Message);
        var diagnosis = await diagnostics.DiagnoseAsync(
            new FailureFacts(FailedOperation.Pair, Pair: pair.Outcome, PhoneAddress: session.PhoneAddress),
            session.Token).ConfigureAwait(false);
        return new(PairingStage.Failed, diagnosis.Message, diagnosis.Kind);
    }

    private async Task<PairingOutcome> ExpiredAsync(Session session, CancellationToken cancellationToken)
    {
        const string expired = "Pairing session expired.";
        try
        {
            var diagnosis = await diagnostics.DiagnoseAsync(
                new FailureFacts(
                    session.PhoneAddress is null ? FailedOperation.PairingDiscovery : FailedOperation.Connect,
                    Connect: session.PhoneAddress is null ? null : ConnectOutcome.TimedOut,
                    PhoneAddress: session.PhoneAddress,
                    MdnsServiceCount: session.ServicesSeen),
                cancellationToken).ConfigureAwait(false);
            return new(PairingStage.Expired, $"{expired} {diagnosis.Message}", diagnosis.Kind);
        }
        catch (OperationCanceledException)
        {
            return new(PairingStage.Cancelled, "Pairing cancelled.");
        }
    }

    private static PairingOutcome TooOld(Session session) => new(PairingStage.Failed,
        $"Wireless pairing needs platform-tools {AdbInstallation.MinimumPairingVersion} or later; this adb is " +
        $"{session.AdbVersion}. Update Android platform-tools. USB and already paired phones still work.");

    private static bool Matches(string serial, string? guid, string? endpoint, string? address)
    {
        if (guid is not null && serial.StartsWith(guid + ".", StringComparison.Ordinal)) return true;
        if (endpoint is not null) return serial == endpoint;
        return address is not null && AdbSerial.Classify(serial) == AdbTransport.Tcp &&
               ManualPairingInput.HostOf(serial) == address;
    }

    private Task DelayAsync(CancellationToken cancellationToken) =>
        Task.Delay(TimeSpan.FromSeconds(settings.Current.Advanced.PairingPollSeconds), time, cancellationToken);

    private sealed class Session(IProgress<PairingProgress> progress, CancellationToken token)
    {
        public CancellationToken Token { get; } = token;
        public bool Began { get; set; }
        public bool CanPair { get; set; }
        public Version? AdbVersion { get; set; }
        public string? PhoneAddress { get; set; }
        public int ServicesSeen { get; set; }
        public SelectedDevice? Paired { get; set; }

        public void Report(PairingStage stage, string message) => progress.Report(new(stage, message));
    }
}
