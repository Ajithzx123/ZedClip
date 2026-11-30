using Microsoft.Extensions.Logging.Abstractions;
using ZedClip.Core.Adb;
using ZedClip.Core.Configuration;
using ZedClip.Core.Diagnostics;
using ZedClip.Core.Pairing;
using ZedClip.Infrastructure.Network;
using ZedClip.Tests.Fakes;

namespace ZedClip.Tests;

public class PairingTests
{
    private const string Guid = "adb-abc123-Qx";
    private readonly FakeAdb _adb = new();
    private readonly Host _host = new();
    private readonly Progress _progress = new();
    private readonly List<FailureFacts> _diagnosed = [];
    private readonly FakeLocator _locator = new();

    private PairingService Create(double sessionSeconds = 30)
    {
        // Real time with short delays: the session timeout is a real timer.
        var settings = new FakeSettings(new AppSettings
        {
            Advanced = new AdvancedSettings
            {
                PairingPollSeconds = 0.01,
                PairingSessionTimeoutSeconds = sessionSeconds,
                ConnectTimeoutSeconds = 0.3,
            },
        });
        var diagnostics = new Diagnostics(_diagnosed);
        return new PairingService(_adb, _locator, _host, diagnostics, settings, TimeProvider.System,
            NullLogger<PairingService>.Instance);
    }

    private PairingCredentials Scanned(PairingCredentials credentials)
    {
        _adb.Services.Add(new(credentials.ServiceName, MdnsService.PairingType, "10.0.0.5", 41000));
        _adb.Services.Add(new(Guid, MdnsService.ConnectType, "10.0.0.5", 42000));
        return credentials;
    }

    private void PairingSucceeds() => _adb.OnPair = (_, _) => new(PairOutcome.Paired, "Successfully paired", Guid);

    private void ConnectSucceeds() => _adb.OnConnect = endpoint =>
    {
        _adb.AddDevice(endpoint, "abc123");
        return new(ConnectOutcome.Connected, "connected");
    };

    private static PairingCredentials Credentials() => new PairingCredentialGenerator().Create();

    [Fact]
    public void Credentials_are_random_well_formed_and_hidden_from_text()
    {
        var first = Credentials();
        var second = Credentials();
        Assert.Matches("^studio-[A-Za-z0-9]{10}$", first.ServiceName);
        Assert.Matches("^[A-Za-z0-9]{12}$", first.Password);
        Assert.NotEqual(first.ServiceName, second.ServiceName);
        Assert.NotEqual(first.Password, second.Password);
        Assert.Equal($"WIFI:T:ADB;S:{first.ServiceName};P:{first.Password};;", first.QrPayload);
        Assert.DoesNotContain(first.Password, first.ToString());
    }

    [Fact]
    public async Task Qr_pairing_succeeds_connects_by_guid_and_discards_the_password()
    {
        var credentials = Scanned(Credentials());
        var password = credentials.Password;
        PairingSucceeds();
        ConnectSucceeds();

        var outcome = await Create().PairWithQrAsync(credentials, _progress, default);

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal([("10.0.0.5:41000", password)], _adb.Pairs);
        Assert.Equal(["10.0.0.5:42000"], _adb.Connects);
        Assert.Equal("abc123", _host.Paired!.Id);
        Assert.Equal("10.0.0.5:42000", _host.Paired.LastEndpoint);
        Assert.Equal("", credentials.Password);
        Assert.Equal(
            [PairingStage.WaitingForScan, PairingStage.PhoneFound, PairingStage.Pairing, PairingStage.Connecting, PairingStage.Connected],
            _progress.Stages);
        Assert.DoesNotContain(_progress.Messages, m => m.Contains(password));
    }

    [Fact]
    public async Task A_phone_adb_connected_by_itself_is_not_connected_again()
    {
        var credentials = Scanned(Credentials());
        _adb.OnPair = (_, _) =>
        {
            _adb.AddDevice(Guid + "._adb-tls-connect._tcp", "abc123");
            return new(PairOutcome.Paired, "ok", Guid);
        };

        var outcome = await Create().PairWithQrAsync(credentials, _progress, default);

        Assert.True(outcome.Succeeded);
        Assert.Empty(_adb.Connects);
        Assert.Null(_host.Paired!.LastEndpoint);
    }

    [Fact]
    public async Task Without_a_guid_the_connect_service_is_matched_by_address()
    {
        var credentials = Scanned(Credentials());
        _adb.Services.Insert(0, new("adb-other", MdnsService.ConnectType, "10.0.0.99", 1));
        _adb.OnPair = (_, _) => new(PairOutcome.Paired, "ok");
        ConnectSucceeds();

        Assert.True((await Create().PairWithQrAsync(credentials, _progress, default)).Succeeded);
        Assert.Equal(["10.0.0.5:42000"], _adb.Connects);
    }

    [Fact]
    public async Task Another_devices_pairing_service_is_ignored_until_the_session_expires()
    {
        _adb.Services.Add(new("studio-SomeoneElse", MdnsService.PairingType, "10.0.0.8", 40000));

        var outcome = await Create(sessionSeconds: 0.3).PairWithQrAsync(Credentials(), _progress, default);

        Assert.Equal(PairingStage.Expired, outcome.Stage);
        Assert.Contains("expired", outcome.Message);
        Assert.Empty(_adb.Pairs);
        Assert.Empty(_adb.Connects);
        Assert.Equal(1, _diagnosed.Single().MdnsServiceCount);
        // Nobody scanned the code, so connection management was never paused.
        Assert.Equal(0, _host.Begun);
        Assert.Equal(0, _host.Ended);
    }

    [Fact]
    public async Task Pairing_takes_over_only_once_the_code_has_been_scanned()
    {
        var service = Create();
        var credentials = Credentials();
        var running = service.PairWithQrAsync(credentials, _progress, default);
        await Task.Delay(50);
        Assert.Equal(0, _host.Begun);

        PairingSucceeds();
        ConnectSucceeds();
        Scanned(credentials);

        Assert.True((await running).Succeeded);
        Assert.Equal(1, _host.Begun);
        Assert.Equal(1, _host.Ended);
    }

    [Fact]
    public async Task Wrong_code_is_reported_and_nothing_is_connected()
    {
        _adb.OnPair = (_, _) => new(PairOutcome.WrongCodeOrRejected, "Failed: Wrong password");

        var outcome = await Create().PairWithQrAsync(Scanned(Credentials()), _progress, default);

        Assert.Equal(PairingStage.Failed, outcome.Stage);
        Assert.Equal(FailureKind.PairingRejected, outcome.Failure);
        Assert.Empty(_adb.Connects);
        Assert.Null(_host.Paired);
    }

    [Fact]
    public async Task A_paired_phone_whose_connect_service_never_appears_fails_clearly()
    {
        var credentials = Credentials();
        _adb.Services.Add(new(credentials.ServiceName, MdnsService.PairingType, "10.0.0.5", 41000));
        PairingSucceeds();

        var outcome = await Create().PairWithQrAsync(credentials, _progress, default);

        Assert.Equal(PairingStage.Failed, outcome.Stage);
        Assert.Equal(FailureKind.DeviceNotFound, outcome.Failure);
        Assert.Null(_host.Paired);
    }

    [Fact]
    public async Task Cancelling_ends_the_session_and_discards_the_password()
    {
        var service = Create();
        var credentials = Credentials();
        var running = service.PairWithQrAsync(credentials, _progress, default);
        await Task.Delay(50);
        service.Cancel();

        Assert.Equal(PairingStage.Cancelled, (await running).Stage);
        Assert.Equal("", credentials.Password);
        Assert.Equal(_host.Begun, _host.Ended);
    }

    [Fact]
    public async Task Only_one_session_runs_at_a_time()
    {
        var service = Create();
        using var cancel = new CancellationTokenSource();
        var first = service.PairWithQrAsync(Credentials(), _progress, cancel.Token);

        var second = await service.PairWithQrAsync(Credentials(), _progress, default);
        Assert.Equal(PairingStage.Busy, second.Stage);
        Assert.Equal(0, _host.Begun);

        await cancel.CancelAsync();
        Assert.Equal(PairingStage.Cancelled, (await first).Stage);

        // The guard is released for the next attempt.
        PairingSucceeds();
        ConnectSucceeds();
        Assert.True((await service.PairWithQrAsync(Scanned(Credentials()), _progress, default)).Succeeded);
    }

    [Fact]
    public async Task Old_platform_tools_disable_pairing_but_still_connect()
    {
        _locator.Current = new(new AdbInstallation("adb", new Version(29, 0, 6), AdbSource.Path));
        var refused = await Create().PairWithQrAsync(Credentials(), _progress, default);
        Assert.Equal(PairingStage.Failed, refused.Stage);
        Assert.Contains("30.0.0", refused.Message);

        ConnectSucceeds();
        var connected = await Create().PairManuallyAsync(new(null, null, "10.0.0.5:42000"), _progress, default);
        Assert.True(connected.Succeeded);
        Assert.Empty(_adb.Pairs);
    }

    [Fact]
    public async Task Manual_pairing_pairs_then_connects_to_the_typed_address()
    {
        PairingSucceeds();
        ConnectSucceeds();

        var outcome = await Create().PairManuallyAsync(
            new("10.0.0.5:41000", "123456", "10.0.0.5:42000"), _progress, default);

        Assert.True(outcome.Succeeded);
        Assert.Equal([("10.0.0.5:41000", "123456")], _adb.Pairs);
        Assert.Equal(["10.0.0.5:42000"], _adb.Connects);
        Assert.DoesNotContain(_progress.Messages, m => m.Contains("123456"));
    }

    [Fact]
    public async Task Manual_connection_refused_is_classified()
    {
        var outcome = await Create().PairManuallyAsync(new(null, null, "10.0.0.5:1"), _progress, default);
        Assert.Equal(FailureKind.ConnectionRefused, outcome.Failure);
        Assert.Single(_adb.Connects);
    }

    [Theory]
    [InlineData("192.168.1.2:37000", "123456", "192.168.1.2:38000", true)]
    [InlineData("", "", "192.168.1.2:38000", true)]
    [InlineData("[fe80::1]:37000", "123 456", "[fe80::1]:38000", true)]
    [InlineData("192.168.1.2:37000", "", "192.168.1.2:38000", false)]
    [InlineData("", "123456", "192.168.1.2:38000", false)]
    [InlineData("192.168.1.2:37000", "12345a", "192.168.1.2:38000", false)]
    [InlineData("", "", "", false)]
    [InlineData("", "", "192.168.1.2", false)]
    [InlineData("", "", "192.168.1.2:0", false)]
    [InlineData("", "", "192.168.1.2:70000", false)]
    [InlineData("", "", "10.1:5555", false)]
    [InlineData("", "", "phone.local:5555", false)]
    [InlineData("", "", "-s:5555", false)]
    public void Manual_input_is_validated(string pair, string code, string connect, bool valid)
    {
        var (request, errors) = ManualPairingInput.Validate(pair, code, connect);
        Assert.Equal(valid, request is not null);
        Assert.Equal(valid, errors.Count == 0);
    }

    [Fact]
    public void Mdns_reply_yields_the_service_with_the_senders_address()
    {
        var services = MdnsPacket.ParseServices(Reply("adb-abc123-Qx", "_adb-tls-connect", 38041, ttl: 120), "10.0.0.5");
        Assert.Equal(new MdnsService("adb-abc123-Qx", MdnsService.ConnectType, "10.0.0.5", 38041), Assert.Single(services));
    }

    [Fact]
    public void Mdns_ignores_goodbyes_other_services_queries_and_damaged_packets()
    {
        Assert.Empty(MdnsPacket.ParseServices(Reply("x", "_adb-tls-connect", 1, ttl: 0), "10.0.0.5"));
        Assert.Empty(MdnsPacket.ParseServices(Reply("x", "_http", 1, ttl: 120), "10.0.0.5"));
        Assert.Empty(MdnsPacket.ParseServices(MdnsPacket.BuildQuery(MdnsService.ConnectType), "10.0.0.5"));

        var full = Reply("adb-abc", "_adb-tls-pairing", 5, ttl: 120);
        for (var length = 0; length < full.Length; length++)
            Assert.Empty(MdnsPacket.ParseServices(full.AsSpan(0, length), "10.0.0.5"));

        // A name that points at itself must not loop.
        byte[] loop = [0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0xC0, 12, 0, 33, 0, 1, 0, 0, 0, 1, 0, 0];
        Assert.Empty(MdnsPacket.ParseServices(loop, "10.0.0.5"));

        var random = new Random(1);
        var noise = new byte[200];
        for (var i = 0; i < 2000; i++)
        {
            random.NextBytes(noise);
            noise[2] |= 0x80;
            MdnsPacket.ParseServices(noise, "10.0.0.5");
        }
    }

    /// <summary>A reply with a PTR answer and an SRV additional record that uses name compression.</summary>
    private static byte[] Reply(string instance, string type, int port, int ttl)
    {
        var packet = new List<byte> { 0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 1 };
        void Label(string text)
        {
            packet.Add((byte)text.Length);
            packet.AddRange(System.Text.Encoding.ASCII.GetBytes(text));
        }

        void Number(int value) => packet.AddRange([(byte)(value >> 8), (byte)value]);

        var typeOffset = packet.Count;
        Label(type);
        Label("_tcp");
        Label("local");
        packet.Add(0);
        Number(12);
        Number(1);
        Number(0);
        Number(ttl);
        Number(instance.Length + 3);
        var instanceOffset = packet.Count;
        Label(instance);
        packet.AddRange([0xC0, (byte)typeOffset]);

        packet.AddRange([0xC0, (byte)instanceOffset]);
        Number(33);
        Number(1);
        Number(0);
        Number(ttl);
        Number(8);
        Number(0);
        Number(0);
        Number(port);
        packet.AddRange([1, (byte)'h']);
        return [.. packet];
    }

    private sealed class Host : IPairingHost
    {
        public int Begun { get; private set; }
        public int Ended { get; private set; }
        public SelectedDevice? Paired { get; private set; }
        public void BeginPairing() => Begun++;

        public void EndPairing(SelectedDevice? paired)
        {
            Ended++;
            Paired = paired;
        }
    }

    private sealed class Progress : IProgress<PairingProgress>
    {
        private readonly List<PairingProgress> _reports = [];
        public IEnumerable<PairingStage> Stages { get { lock (_reports) return _reports.Select(r => r.Stage).ToList(); } }
        public IEnumerable<string> Messages { get { lock (_reports) return _reports.Select(r => r.Message).ToList(); } }
        public void Report(PairingProgress value) { lock (_reports) _reports.Add(value); }
    }

    private sealed class Diagnostics(List<FailureFacts> seen) : IConnectionDiagnostics
    {
        public Task<Diagnosis> DiagnoseAsync(FailureFacts facts, CancellationToken cancellationToken)
        {
            seen.Add(facts);
            return Task.FromResult(FailureClassifier.Classify(facts, []));
        }
    }
}
