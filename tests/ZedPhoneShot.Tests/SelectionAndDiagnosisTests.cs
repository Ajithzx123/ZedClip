using ZedPhoneShot.Core.Adb;
using ZedPhoneShot.Core.Configuration;
using ZedPhoneShot.Core.Connection;
using ZedPhoneShot.Core.Diagnostics;

namespace ZedPhoneShot.Tests;

public class SelectionAndDiagnosisTests
{
    private static readonly AdbCandidate Sdk = new(@"C:\Sdk\platform-tools\adb.exe", new(37, 0, 0), AdbSource.AndroidSdk);
    private static readonly AdbCandidate OnPath = new(@"D:\platform-tools\adb.exe", new(34, 0, 0), AdbSource.Path);

    [Fact]
    public void Running_server_wins_over_override_and_discovery()
    {
        var server = new AdbServerProcess(1, OnPath.Path, OnPath.Version);
        var result = AdbSelector.Select(server, Sdk.Path, Sdk, [Sdk, OnPath]);
        Assert.Equal(OnPath.Path, result.Selected!.Path);
        Assert.Equal(AdbSource.RunningServer, result.Selected.Source);
        Assert.Contains("37.0.0", result.Warning);
        Assert.Contains("34.0.0", result.Warning);
    }

    [Fact]
    public void Override_matching_the_server_version_is_silent()
    {
        var server = new AdbServerProcess(1, @"E:\copy\adb.exe", new(37, 0, 0));
        Assert.Null(AdbSelector.Select(server, Sdk.Path, Sdk, []).Warning);
    }

    [Fact]
    public void Unreadable_server_blocks_everything()
    {
        var result = AdbSelector.Select(new(5, null, null), Sdk.Path, Sdk, [Sdk]);
        Assert.Null(result.Selected);
        Assert.True(result.Conflict);
    }

    [Fact]
    public void Without_a_server_the_override_comes_first()
    {
        var result = AdbSelector.Select(null, OnPath.Path, OnPath with { Source = AdbSource.SettingsOverride }, [Sdk, OnPath]);
        Assert.Equal(OnPath.Path, result.Selected!.Path);
    }

    [Fact]
    public void Without_an_override_the_sdk_beats_a_newer_path_copy_and_newest_sdk_wins()
    {
        var newerPath = OnPath with { Version = new(99, 0, 0) };
        var olderSdk = Sdk with { Path = @"C:\Old\adb.exe", Version = new(31, 0, 0) };
        var result = AdbSelector.Select(null, "", null, [newerPath, olderSdk, Sdk]);
        Assert.Equal(Sdk.Path, result.Selected!.Path);
    }

    [Fact]
    public void Missing_override_falls_back_with_a_warning()
    {
        var result = AdbSelector.Select(null, @"Z:\gone\adb.exe", null, [OnPath]);
        Assert.Equal(OnPath.Path, result.Selected!.Path);
        Assert.NotNull(result.Warning);
    }

    [Fact]
    public void Nothing_found_is_reported()
    {
        var result = AdbSelector.Select(null, "", null, []);
        Assert.Null(result.Selected);
        Assert.Contains("ADB not found", result.Error);
        Assert.False(result.Conflict);
    }

    [Theory]
    [InlineData("29.0.6", false)]
    [InlineData("30.0.0", true)]
    public void Pairing_needs_platform_tools_30(string version, bool supported) =>
        Assert.Equal(supported, new AdbInstallation("x", Version.Parse(version), AdbSource.Path).SupportsWirelessPairing);

    [Theory]
    [InlineData("192.168.137.31:38041", AdbTransport.Tcp)]
    [InlineData("adb-ecf039d5-AbC._adb-tls-connect._tcp", AdbTransport.Mdns)]
    [InlineData("ecf039d5", AdbTransport.Usb)]
    [InlineData("emulator-5554", AdbTransport.Emulator)]
    public void Serials_are_classified(string serial, AdbTransport transport) =>
        Assert.Equal(transport, AdbSerial.Classify(serial));

    [Fact]
    public void Identity_is_read_from_usb_and_mdns_serials()
    {
        Assert.Equal("ecf039d5", DeviceIdentity.FromSerial("adb-ecf039d5-AbC._adb-tls-connect._tcp"));
        Assert.Equal("ecf039d5", DeviceIdentity.FromSerial("ecf039d5"));
        Assert.Null(DeviceIdentity.FromSerial("1.2.3.4:5"));
        Assert.False(DeviceIdentity.InstanceMatches("adb-ecf039d55-x", "ecf039d5"));
    }

    private static readonly LocalNetwork Wifi = new("Wi-Fi", "192.168.0.197", 24, NetworkCategory.Private, false, false);
    private static readonly LocalNetwork Hotspot = new("Local Area Connection* 2", "192.168.137.1", 24, NetworkCategory.Unknown, false, true);

    [Fact]
    public void A_hotspot_client_counts_as_on_a_local_network()
    {
        var result = FailureClassifier.Classify(
            new(FailedOperation.Connect, Connect: ConnectOutcome.TimedOut, PhoneAddress: "192.168.137.31"), [Wifi, Hotspot]);
        Assert.Equal(FailureKind.ConnectionTimedOutSameSubnet, result.Kind);
    }

    [Fact]
    public void Other_subnet_is_reported_and_names_the_vpn()
    {
        var vpn = new LocalNetwork("WireGuard", "10.8.0.2", 24, NetworkCategory.Unknown, true, false);
        var result = FailureClassifier.Classify(
            new(FailedOperation.Connect, Connect: ConnectOutcome.TimedOut, PhoneAddress: "172.20.1.4"), [Wifi, vpn]);
        Assert.Equal(FailureKind.DifferentSubnet, result.Kind);
        Assert.Contains("WireGuard", result.Message);
    }

    [Fact]
    public void Blind_mdns_on_a_hotspot_points_to_manual_pairing()
    {
        var result = FailureClassifier.Classify(
            new(FailedOperation.PairingDiscovery, MdnsServiceCount: 0), [Wifi, Hotspot]);
        Assert.Equal(FailureKind.MdnsBlind, result.Kind);
        Assert.Contains("Mobile Hotspot", result.Message);
        Assert.Contains("manual pairing", result.Message);
    }

    [Fact]
    public void Refused_rejected_and_unauthorized_are_distinct()
    {
        Assert.Equal(FailureKind.ConnectionRefused,
            FailureClassifier.Classify(new(FailedOperation.Connect, Connect: ConnectOutcome.Refused), [Wifi]).Kind);
        Assert.Equal(FailureKind.PairingRejected,
            FailureClassifier.Classify(new(FailedOperation.Pair, Pair: PairOutcome.WrongCodeOrRejected), [Wifi]).Kind);
        Assert.Equal(FailureKind.Unauthorized,
            FailureClassifier.Classify(new(FailedOperation.Connect, DeviceState: AdbDeviceState.Unauthorized), [Wifi]).Kind);
    }

    [Fact]
    public void Public_profile_is_mentioned()
    {
        var result = FailureClassifier.Classify(
            new(FailedOperation.Connect, Connect: ConnectOutcome.Refused), [Wifi with { Category = NetworkCategory.Public }]);
        Assert.Contains("Public", result.Message);
    }

    [Fact]
    public void Invalid_settings_fall_back_to_defaults_with_problems()
    {
        var (settings, problems) = SettingsValidator.Validate(new AppSettings
        {
            PollIntervalSeconds = 0.1,
            PhoneFolders = ["relative", ""],
            SaveFolder = "not\\absolute",
            Advanced = new AdvancedSettings { ReconnectBackoffSeconds = [], AdbServerPort = 0 },
        });
        Assert.Equal(1, settings.PollIntervalSeconds);
        Assert.Equal(2, settings.PhoneFolders.Count);
        Assert.Equal("", settings.SaveFolder);
        Assert.Equal([2, 5, 10, 30, 60], settings.Advanced.ReconnectBackoffSeconds);
        Assert.Equal(5037, settings.Advanced.AdbServerPort);
        Assert.NotEmpty(problems);
    }

    [Fact]
    public void Default_settings_are_valid() => Assert.Empty(SettingsValidator.Validate(new AppSettings()).Problems);
}
