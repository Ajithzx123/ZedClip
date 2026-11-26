namespace ZedPhoneShot.Core.Configuration;

public static class SettingsValidator
{
    /// <summary>Replaces invalid values with defaults and reports each correction.</summary>
    public static (AppSettings Settings, IReadOnlyList<string> Problems) Validate(AppSettings input)
    {
        var problems = new List<string>();
        var defaults = new AppSettings();
        var a = input.Advanced ?? new AdvancedSettings();
        var d = defaults.Advanced;

        double InRange(double value, double fallback, string name, double minimum)
        {
            if (double.IsFinite(value) && value >= minimum && value <= 86400) return value;
            problems.Add($"{name} must be between {minimum} and 86400; using {fallback}.");
            return fallback;
        }

        var given = input.PhoneFolders ?? [];
        var folders = given
            .Select(f => (f ?? "").Trim().TrimEnd('/'))
            .Where(f => f.StartsWith('/') && f.IndexOfAny(['\r', '\n', '\0', '|']) < 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (folders.Count != given.Count)
            problems.Add("Some phone folders were invalid or duplicated and were ignored.");
        if (folders.Count == 0) folders = [.. defaults.PhoneFolders];

        var saveFolder = (input.SaveFolder ?? "").Trim();
        if (saveFolder.Length > 0 && !Path.IsPathFullyQualified(Environment.ExpandEnvironmentVariables(saveFolder)))
        {
            problems.Add("The save folder must be a full path; using the default.");
            saveFolder = "";
        }

        var givenBackoff = a.ReconnectBackoffSeconds ?? [];
        var backoff = givenBackoff.Where(s => double.IsFinite(s) && s >= 1 && s <= 86400).ToList();
        if (backoff.Count == 0 || backoff.Count != givenBackoff.Count)
            problems.Add("Reconnect backoff values must be at least 1 second.");
        if (backoff.Count == 0) backoff = [.. d.ReconnectBackoffSeconds];

        var entries = a.ProcessedEntriesPerDevice;
        if (entries < 100)
        {
            problems.Add("ProcessedEntriesPerDevice must be at least 100.");
            entries = d.ProcessedEntriesPerDevice;
        }

        var port = a.AdbServerPort;
        if (port is < 1 or > 65535)
        {
            problems.Add("AdbServerPort is out of range.");
            port = d.AdbServerPort;
        }

        var advanced = a with
        {
            DevicesTimeoutSeconds = InRange(a.DevicesTimeoutSeconds, d.DevicesTimeoutSeconds, nameof(a.DevicesTimeoutSeconds), 1),
            ShellTimeoutSeconds = InRange(a.ShellTimeoutSeconds, d.ShellTimeoutSeconds, nameof(a.ShellTimeoutSeconds), 1),
            PullTimeoutSeconds = InRange(a.PullTimeoutSeconds, d.PullTimeoutSeconds, nameof(a.PullTimeoutSeconds), 5),
            PairTimeoutSeconds = InRange(a.PairTimeoutSeconds, d.PairTimeoutSeconds, nameof(a.PairTimeoutSeconds), 5),
            ConnectTimeoutSeconds = InRange(a.ConnectTimeoutSeconds, d.ConnectTimeoutSeconds, nameof(a.ConnectTimeoutSeconds), 1),
            VersionTimeoutSeconds = InRange(a.VersionTimeoutSeconds, d.VersionTimeoutSeconds, nameof(a.VersionTimeoutSeconds), 1),
            ServerStartTimeoutSeconds = InRange(a.ServerStartTimeoutSeconds, d.ServerStartTimeoutSeconds, nameof(a.ServerStartTimeoutSeconds), 1),
            ReconnectBackoffSeconds = backoff,
            PairingSessionTimeoutSeconds = InRange(a.PairingSessionTimeoutSeconds, d.PairingSessionTimeoutSeconds, nameof(a.PairingSessionTimeoutSeconds), 10),
            PairingPollSeconds = InRange(a.PairingPollSeconds, d.PairingPollSeconds, nameof(a.PairingPollSeconds), 0.5),
            DevicePollFallbackSeconds = InRange(a.DevicePollFallbackSeconds, d.DevicePollFallbackSeconds, nameof(a.DevicePollFallbackSeconds), 1),
            MdnsFallbackListenSeconds = InRange(a.MdnsFallbackListenSeconds, d.MdnsFallbackListenSeconds, nameof(a.MdnsFallbackListenSeconds), 0.2),
            DeviceRefreshSeconds = InRange(a.DeviceRefreshSeconds, d.DeviceRefreshSeconds, nameof(a.DeviceRefreshSeconds), 5),
            MissingFolderRecheckSeconds = InRange(a.MissingFolderRecheckSeconds, d.MissingFolderRecheckSeconds, nameof(a.MissingFolderRecheckSeconds), 1),
            ProcessedEntriesPerDevice = entries,
            NetworkDebounceSeconds = InRange(a.NetworkDebounceSeconds, d.NetworkDebounceSeconds, nameof(a.NetworkDebounceSeconds), 0.5),
            AdbServerPort = port,
            ClipboardRetryCount = Math.Clamp(a.ClipboardRetryCount, 0, 100),
            ClipboardRetryDelayMilliseconds = Math.Clamp(a.ClipboardRetryDelayMilliseconds, 10, 2000),
            RepeatedNotificationWindowSeconds = InRange(a.RepeatedNotificationWindowSeconds, d.RepeatedNotificationWindowSeconds, nameof(a.RepeatedNotificationWindowSeconds), 1),
        };

        return (input with
        {
            SaveFolder = saveFolder,
            PhoneFolders = folders,
            PollIntervalSeconds = InRange(input.PollIntervalSeconds, defaults.PollIntervalSeconds, nameof(input.PollIntervalSeconds), 1),
            AdbPathOverride = (input.AdbPathOverride ?? "").Trim().Trim('"'),
            LastDevice = string.IsNullOrWhiteSpace(input.LastDevice?.Id) ? null : input.LastDevice,
            Advanced = advanced,
        }, problems);
    }
}
