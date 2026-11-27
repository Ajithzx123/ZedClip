namespace ZedPhoneShot.Core.Configuration;

/// <summary>
/// The single home of every default. Persisted as settings.json; any value there overrides the default.
/// An empty <see cref="SaveFolder"/> means "Pictures\ZedPhoneShot", resolved at runtime.
/// </summary>
public sealed record AppSettings
{
    public string SaveFolder { get; init; } = "";

    public IReadOnlyList<string> PhoneFolders { get; init; } =
        ["/sdcard/DCIM/Screenshots", "/sdcard/Pictures/Screenshots"];

    public double PollIntervalSeconds { get; init; } = 1;
    public bool AutoCopyToClipboard { get; init; } = true;
    public bool NotificationsEnabled { get; init; } = true;
    public bool DownloadExistingOnFirstConnect { get; init; }

    /// <summary>Search the phone's last address for its new port when discovery announces nothing.</summary>
    public bool FindChangedPort { get; init; } = true;
    public string AdbPathOverride { get; init; } = "";
    public SelectedDevice? LastDevice { get; init; }
    public bool StartWithWindows { get; init; }
    public AdvancedSettings Advanced { get; init; } = new();
}

/// <summary>The device the user monitors, remembered by stable identity rather than IP:PORT.</summary>
public sealed record SelectedDevice(string Id, string Model, string? LastEndpoint);

public sealed record AdvancedSettings
{
    public double DevicesTimeoutSeconds { get; init; } = 5;
    public double ShellTimeoutSeconds { get; init; } = 5;
    public double PullTimeoutSeconds { get; init; } = 60;
    public double PairTimeoutSeconds { get; init; } = 30;
    public double ConnectTimeoutSeconds { get; init; } = 15;
    public double VersionTimeoutSeconds { get; init; } = 10;

    /// <summary>Extra time allowed when a command may first have to start the ADB server.</summary>
    public double ServerStartTimeoutSeconds { get; init; } = 20;

    public IReadOnlyList<double> ReconnectBackoffSeconds { get; init; } = [2, 5, 10, 30, 60];
    public double PairingSessionTimeoutSeconds { get; init; } = 120;
    public double PairingPollSeconds { get; init; } = 1;
    public double DevicePollFallbackSeconds { get; init; } = 3;

    /// <summary>How long the app's own mDNS query listens when adb's discovery lists nothing.</summary>
    public double MdnsFallbackListenSeconds { get; init; } = 1;

    /// <summary>Safety re-check of the device list even while device tracking is healthy.</summary>
    public double DeviceRefreshSeconds { get; init; } = 30;

    public double MissingFolderRecheckSeconds { get; init; } = 30;
    public int ProcessedEntriesPerDevice { get; init; } = 5000;
    public double NetworkDebounceSeconds { get; init; } = 3;
    public int AdbServerPort { get; init; } = 5037;
    public double RepeatedNotificationWindowSeconds { get; init; } = 60;
    public int ClipboardRetryCount { get; init; } = 10;
    public int ClipboardRetryDelayMilliseconds { get; init; } = 100;

    // Android picks wireless debugging ports from the Linux ephemeral range.
    public int PortSearchFirstPort { get; init; } = 30000;
    public int PortSearchLastPort { get; init; } = 61000;
    public int PortSearchConcurrency { get; init; } = 256;
    public int PortSearchProbeMilliseconds { get; init; } = 1000;
    public double PortSearchMaxSeconds { get; init; } = 45;

    /// <summary>Waits between searches for the same lost phone; the last one repeats.</summary>
    public IReadOnlyList<double> PortSearchRepeatSeconds { get; init; } = [60, 300, 900];
}
