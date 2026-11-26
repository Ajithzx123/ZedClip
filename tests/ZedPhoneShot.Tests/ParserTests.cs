using ZedPhoneShot.Core.Adb;
using ZedPhoneShot.Infrastructure.Adb.Parsing;

namespace ZedPhoneShot.Tests;

/// <summary>Fixtures are real output captured from this project's test machine and phone; other cases are variants.</summary>
public class ParserTests
{
    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Theory]
    [InlineData("version-37.txt", 37)]
    [InlineData("version-34.txt", 34)]
    public void Version_is_the_platform_tools_version_not_the_protocol(string fixture, int major) =>
        Assert.Equal(major, AdbOutputParser.ParseVersion(Fixture(fixture))!.Major);

    [Fact]
    public void Version_of_very_old_or_foreign_output()
    {
        Assert.Equal(new Version(0, 0, 0), AdbOutputParser.ParseVersion("Android Debug Bridge version 1.0.32\n"));
        Assert.Null(AdbOutputParser.ParseVersion("something else"));
    }

    [Fact]
    public void Real_device_list()
    {
        var device = Assert.Single(AdbOutputParser.ParseDevices(Fixture("devices-l-37.txt")));
        Assert.Equal("192.168.137.31:38041", device.Serial);
        Assert.Equal(AdbDeviceState.Device, device.State);
        Assert.Equal("RMX2170", device.Model);
        Assert.Equal("1", device.TransportId);
    }

    [Fact]
    public void Device_list_variants()
    {
        const string output = """
            * daemon not running; starting now at tcp:5037
            * daemon started successfully
            List of devices attached
            ecf039d5	unauthorized usb:1-4 transport_id:3
            192.168.1.9:5555     offline
            adb-ecf039d5-AbC (2)._adb-tls-connect._tcp	device model:Pixel_8
            0123456789ABCDEF	no permissions (user in plugdev group); see [http://developer.android.com]
            emulator-5554 device

            """;
        var devices = AdbOutputParser.ParseDevices(output);
        Assert.Equal(
            [AdbDeviceState.Unauthorized, AdbDeviceState.Offline, AdbDeviceState.Device, AdbDeviceState.Other, AdbDeviceState.Device],
            devices.Select(d => d.State));
        Assert.Equal("adb-ecf039d5-AbC (2)._adb-tls-connect._tcp", devices[2].Serial);
        Assert.Null(devices[1].Model);
    }

    [Fact]
    public void Empty_real_mdns_output()
    {
        Assert.Empty(AdbOutputParser.ParseMdnsServices(Fixture("mdns-services-empty-37.txt")));
        Assert.Contains("mdns daemon version", Fixture("mdns-check-37.txt"));
    }

    [Fact]
    public void Real_mdns_connect_service()
    {
        var service = Assert.Single(AdbOutputParser.ParseMdnsServices(Fixture("mdns-services-connect-37.txt")));
        Assert.Equal("adb-ecf039d5-Ql5PZX", service.InstanceName);
        Assert.Equal(MdnsService.ConnectType, service.ServiceType);
        Assert.Equal("192.168.137.31:38041", service.Endpoint);
        Assert.True(ZedPhoneShot.Core.Connection.DeviceIdentity.InstanceMatches(service.InstanceName, "ecf039d5"));
    }

    [Fact]
    public void Real_device_list_with_an_mdns_serial()
    {
        var device = Assert.Single(AdbOutputParser.ParseDevices(Fixture("devices-l-mdns-37.txt")));
        Assert.Equal("adb-ecf039d5-Ql5PZX._adb-tls-connect._tcp", device.Serial);
        Assert.Equal(AdbTransport.Mdns, device.Transport);
        Assert.Equal("ecf039d5", ZedPhoneShot.Core.Connection.DeviceIdentity.FromSerial(device.Serial));
    }

    /// <summary>Captured while the phone showed "Pair device with pairing code": its own port, same instance name.</summary>
    [Fact]
    public void Real_mdns_pairing_service()
    {
        var services = AdbOutputParser.ParseMdnsServices(Fixture("mdns-services-pairing-37.txt"));
        var pairing = Assert.Single(services, s => s.ServiceType == MdnsService.PairingType);
        var connect = Assert.Single(services, s => s.ServiceType == MdnsService.ConnectType);
        Assert.Equal("192.168.137.31:42253", pairing.Endpoint);
        Assert.Equal("192.168.137.31:38041", connect.Endpoint);
        Assert.Equal(connect.InstanceName, pairing.InstanceName);
    }

    // Variants of the "instance<tab>type<tab>address:port" layout.
    [Theory]
    [InlineData("adb-abc-XyZ\t_adb-tls-connect._tcp\t192.168.1.4:37011")]
    [InlineData("adb-abc-XyZ   _adb-tls-connect._tcp.   192.168.1.4:37011  ")]
    [InlineData("adb-abc-XyZ _adb-tls-connect._tcp.local. 192.168.1.4:37011")]
    public void Mdns_service_line_variants(string line)
    {
        var service = Assert.Single(AdbOutputParser.ParseMdnsServices("List of discovered mdns services\n" + line + "\r\n"));
        Assert.Equal("adb-abc-XyZ", service.InstanceName);
        Assert.Equal(MdnsService.ConnectType, service.ServiceType);
        Assert.Equal("192.168.1.4:37011", service.Endpoint);
    }

    [Fact]
    public void Mdns_pairing_service_and_bad_lines()
    {
        const string output = "List of discovered mdns services\nstudio-Ab12 _adb-tls-pairing._tcp 10.0.0.7:41111\n" +
                              "junk line\nx _adb-tls-pairing._tcp 10.0.0.7:99999\n";
        Assert.Equal("studio-Ab12", Assert.Single(AdbOutputParser.ParseMdnsServices(output)).InstanceName);
    }

    [Theory]
    [InlineData("connect-already-37.txt", ConnectOutcome.AlreadyConnected)]
    [InlineData("connect-refused-37.txt", ConnectOutcome.Refused)]
    public void Real_connect_output(string fixture, ConnectOutcome outcome) =>
        Assert.Equal(outcome, AdbOutputParser.ParseConnect(Fixture(fixture)).Outcome);

    [Theory]
    [InlineData("connected to 10.0.0.2:5555", ConnectOutcome.Connected)]
    [InlineData("failed to connect to '10.0.0.2:5555': Connection timed out", ConnectOutcome.TimedOut)]
    [InlineData("cannot connect to 10.0.0.2:5555: A socket operation was attempted to an unreachable network. (10051)", ConnectOutcome.Unreachable)]
    [InlineData("failed to authenticate to 10.0.0.2:5555", ConnectOutcome.AuthenticationFailed)]
    [InlineData("failed to connect to 10.0.0.2:5555", ConnectOutcome.Failed)]
    [InlineData("", ConnectOutcome.Failed)]
    public void Connect_variants(string output, ConnectOutcome outcome) =>
        Assert.Equal(outcome, AdbOutputParser.ParseConnect(output).Outcome);

    [Theory]
    [InlineData("Successfully paired to 10.0.0.2:37000 [guid=adb-ecf039d5-AbC]", PairOutcome.Paired, "adb-ecf039d5-AbC")]
    [InlineData("Enter pairing code: Successfully paired to 10.0.0.2:37000", PairOutcome.Paired, null)]
    [InlineData("Failed: Wrong password or connection was dropped.", PairOutcome.WrongCodeOrRejected, null)]
    [InlineData("Failed: Unable to start pairing client.", PairOutcome.Unreachable, null)]
    [InlineData("error: unknown", PairOutcome.Failed, null)]
    public void Pair_variants(string output, PairOutcome outcome, string? guid)
    {
        var result = AdbOutputParser.ParsePair(output);
        Assert.Equal(outcome, result.Outcome);
        Assert.Equal(guid, result.Guid);
    }

    [Fact]
    public void Real_pair_output_for_a_closed_port() => Assert.Equal(
        PairOutcome.Refused, AdbOutputParser.ParsePair(Fixture("pair-closed-port-37.txt")).Outcome);

    private static readonly string[] Folders = ["/sdcard/DCIM/Screenshots", "/sdcard/Pictures/Screenshots"];

    [Fact]
    public void Real_listing()
    {
        var listings = ShellListing.Parse(Fixture("listing-realme-android12.txt"), Folders);
        Assert.False(listings[0].Exists);
        Assert.True(listings[1].Exists);
        Assert.True(listings[1].Complete);
        Assert.Equal(3, listings[1].Files.Count);
        Assert.All(listings[1].Files, f => Assert.True(f.Size > 0 && f.Name.EndsWith(".jpg", StringComparison.Ordinal)));
    }

    [Fact]
    public void Listing_keeps_odd_names_and_flags_errors_as_incomplete()
    {
        const string output = "D|/a\r\nF|5|100|/a/x|y z.png\r\nstat: '/a/gone.png': No such file or directory\r\nZ|end\r\n";
        var listing = Assert.Single(ShellListing.Parse(output, ["/a"]));
        Assert.False(listing.Complete);
        Assert.Equal("x|y z.png", Assert.Single(listing.Files).Name);
    }

    [Theory]
    [InlineData("D|/a\nF|5|100|/a/x.png\n")] // cut off
    [InlineData("Z|end\n")] // folder missing from the answer
    [InlineData("X|storage\nM|/a\nZ|end\n")] // storage not readable
    public void Unreliable_listing_is_an_error(string output) =>
        Assert.Throws<AdbException>(() => ShellListing.Parse(output, ["/a"]));

    [Fact]
    public void Listing_command_quotes_folders()
    {
        var command = ShellListing.BuildCommand(["/sdcard/My Shots", "/sdcard/it's"]);
        Assert.Contains("'/sdcard/My Shots' '/sdcard/it'\\''s'", command);
    }
}
