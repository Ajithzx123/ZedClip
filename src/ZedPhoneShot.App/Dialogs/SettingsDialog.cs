using System.Globalization;
using Microsoft.Extensions.Logging;
using ZedPhoneShot.Core.Adb;
using ZedPhoneShot.Core.Configuration;
using ZedPhoneShot.Infrastructure.Storage;

namespace ZedPhoneShot.App.Dialogs;

/// <summary>Edits the settings. Saved changes apply at once, without restarting.</summary>
public sealed class SettingsDialog : Form
{
    private const int FieldWidth = 250;

    private readonly ISettingsService _settings;
    private readonly IAdbLocator _locator;
    private readonly ILogger<SettingsDialog> _logger;

    private readonly TextBox _saveFolder = new() { Width = FieldWidth };
    private readonly TextBox _phoneFolders = new()
    {
        Width = FieldWidth, Multiline = true, Height = 64, ScrollBars = ScrollBars.Vertical, AcceptsReturn = true,
    };
    private readonly NumericUpDown _pollInterval = new() { Minimum = 1, Maximum = 3600, DecimalPlaces = 1, Width = 80 };
    private readonly CheckBox _autoCopy = new() { Text = "Copy new screenshots to the clipboard", AutoSize = true };
    private readonly CheckBox _notifications = new() { Text = "Show notifications", AutoSize = true };
    private readonly CheckBox _downloadExisting = new()
    {
        Text = "Download existing screenshots on first connect", AutoSize = true,
    };
    private readonly CheckBox _startWithWindows = new() { Text = "Start with Windows", AutoSize = true };
    private readonly CheckBox _findPort = new()
    {
        Text = "Find the phone's new port if it is not announced", AutoSize = true,
    };
    private readonly TextBox _adbPath = new() { Width = FieldWidth, PlaceholderText = "Detected automatically" };
    private readonly Button _save;
    private readonly List<(string Label, TextBox Box, Func<AdvancedSettings, string, AdvancedSettings?> Apply)> _advanced = [];

    public SettingsDialog(ISettingsService settings, IAdbLocator locator, AppPaths paths, ILogger<SettingsDialog> logger)
    {
        _settings = settings;
        _locator = locator;
        _logger = logger;

        Ui.Prepare(this, "Settings – ZedPhoneShot");
        ClientSize = new Size(580, 520);
        MinimizeBox = true;
        _saveFolder.PlaceholderText = paths.DefaultSaveFolder;

        var current = settings.Current;
        _saveFolder.Text = current.SaveFolder;
        _phoneFolders.Text = string.Join(Environment.NewLine, current.PhoneFolders);
        _pollInterval.Value = (decimal)Math.Clamp(current.PollIntervalSeconds, 1, 3600);
        _autoCopy.Checked = current.AutoCopyToClipboard;
        _notifications.Checked = current.NotificationsEnabled;
        _downloadExisting.Checked = current.DownloadExistingOnFirstConnect;
        _startWithWindows.Checked = current.StartWithWindows;
        _adbPath.Text = current.AdbPathOverride;
        _findPort.Checked = current.FindChangedPort;

        var general = Ui.Table(3);
        general.AddRow(Ui.Text("Save folder"), _saveFolder, Ui.Button("Browse…", (_, _) => BrowseFolder()));
        general.AddRow(Ui.Text("Phone folders\n(one per line)"), _phoneFolders);
        general.AddRow(Ui.Text("Check every (seconds)"), _pollInterval);
        foreach (var box in new[] { _autoCopy, _notifications, _downloadExisting, _findPort, _startWithWindows })
            general.AddRow(box);
        general.AddRow(Ui.Text("adb.exe"), _adbPath, Ui.Button("Browse…", (_, _) => BrowseAdb()));
        var adbHelp = Ui.Text(
            "Leave empty to detect it. While an ADB server is running, only a copy with the same version is accepted.", 440);
        general.AddRow(adbHelp);

        BuildAdvanced(current.Advanced);
        var advanced = Ui.Table(2);
        foreach (var field in _advanced) advanced.AddRow(Ui.Text(field.Label), field.Box);

        var tabs = new TabControl { Dock = DockStyle.Fill };
        foreach (var (title, content) in new[] { ("General", general), ("Advanced", advanced) })
        {
            var page = new TabPage(title) { UseVisualStyleBackColor = true };
            page.Controls.Add(content);
            tabs.TabPages.Add(page);
        }

        _save = Ui.Button("Save", async (_, _) => await SaveAsync());
        var cancel = Ui.Button("Cancel", (_, _) => Close());
        AcceptButton = null;
        CancelButton = cancel;
        Controls.Add(tabs);
        Controls.Add(Ui.ButtonBar(cancel, _save));
        ResumeLayout(performLayout: true);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (WindowState == FormWindowState.Minimized) Hide();
    }

    private void BuildAdvanced(AdvancedSettings a)
    {
        void Number(string label, double value, Func<AdvancedSettings, double, AdvancedSettings> set) =>
            _advanced.Add((label, new TextBox { Width = 120, Text = Format(value) },
                (settings, text) => TryNumber(text, out var number) ? set(settings, number) : null));

        void Whole(string label, int value, Func<AdvancedSettings, int, AdvancedSettings> set) =>
            _advanced.Add((label, new TextBox { Width = 120, Text = value.ToString(CultureInfo.CurrentCulture) },
                (settings, text) => int.TryParse(text, out var number) ? set(settings, number) : null));

        // Comma separated, with a dot as the decimal separator so that the comma is unambiguous.
        void List(string label, IReadOnlyList<double> values, Func<AdvancedSettings, List<double>, AdvancedSettings> set) =>
            _advanced.Add((label,
                new TextBox { Width = 200, Text = string.Join(", ", values.Select(v => v.ToString(CultureInfo.InvariantCulture))) },
                (settings, text) =>
                {
                    var parsed = new List<double>();
                    foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return null;
                        parsed.Add(value);
                    }

                    return set(settings, parsed);
                }));

        Number("Device list timeout (s)", a.DevicesTimeoutSeconds, (s, v) => s with { DevicesTimeoutSeconds = v });
        Number("File listing timeout (s)", a.ShellTimeoutSeconds, (s, v) => s with { ShellTimeoutSeconds = v });
        Number("Download timeout (s)", a.PullTimeoutSeconds, (s, v) => s with { PullTimeoutSeconds = v });
        Number("Pair command timeout (s)", a.PairTimeoutSeconds, (s, v) => s with { PairTimeoutSeconds = v });
        Number("Connect timeout (s)", a.ConnectTimeoutSeconds, (s, v) => s with { ConnectTimeoutSeconds = v });
        Number("adb version timeout (s)", a.VersionTimeoutSeconds, (s, v) => s with { VersionTimeoutSeconds = v });
        Number("Extra time to start ADB (s)", a.ServerStartTimeoutSeconds, (s, v) => s with { ServerStartTimeoutSeconds = v });
        List("Reconnect delays (s)", a.ReconnectBackoffSeconds, (s, v) => s with { ReconnectBackoffSeconds = v });
        Number("Pairing session timeout (s)", a.PairingSessionTimeoutSeconds, (s, v) => s with { PairingSessionTimeoutSeconds = v });
        Number("Pairing check interval (s)", a.PairingPollSeconds, (s, v) => s with { PairingPollSeconds = v });
        Number("Own discovery listen time (s)", a.MdnsFallbackListenSeconds, (s, v) => s with { MdnsFallbackListenSeconds = v });
        Number("Device polling fallback (s)", a.DevicePollFallbackSeconds, (s, v) => s with { DevicePollFallbackSeconds = v });
        Number("Device re-check interval (s)", a.DeviceRefreshSeconds, (s, v) => s with { DeviceRefreshSeconds = v });
        Number("Missing folder re-check (s)", a.MissingFolderRecheckSeconds, (s, v) => s with { MissingFolderRecheckSeconds = v });
        Whole("Remembered files per phone", a.ProcessedEntriesPerDevice, (s, v) => s with { ProcessedEntriesPerDevice = v });
        Number("Network change delay (s)", a.NetworkDebounceSeconds, (s, v) => s with { NetworkDebounceSeconds = v });
        Whole("ADB server port", a.AdbServerPort, (s, v) => s with { AdbServerPort = v });
        Number("Repeat notification window (s)", a.RepeatedNotificationWindowSeconds, (s, v) => s with { RepeatedNotificationWindowSeconds = v });
        Whole("Port search: first port", a.PortSearchFirstPort, (s, v) => s with { PortSearchFirstPort = v });
        Whole("Port search: last port", a.PortSearchLastPort, (s, v) => s with { PortSearchLastPort = v });
        Whole("Port search: at once", a.PortSearchConcurrency, (s, v) => s with { PortSearchConcurrency = v });
        Whole("Port search: wait per port (ms)", a.PortSearchProbeMilliseconds, (s, v) => s with { PortSearchProbeMilliseconds = v });
        Number("Port search: time limit (s)", a.PortSearchMaxSeconds, (s, v) => s with { PortSearchMaxSeconds = v });
        List("Port search: repeat after (s)", a.PortSearchRepeatSeconds, (s, v) => s with { PortSearchRepeatSeconds = v });
        Whole("Clipboard retries", a.ClipboardRetryCount, (s, v) => s with { ClipboardRetryCount = v });
        Whole("Clipboard retry delay (ms)", a.ClipboardRetryDelayMilliseconds, (s, v) => s with { ClipboardRetryDelayMilliseconds = v });
    }

    private async Task SaveAsync()
    {
        _save.Enabled = false;
        try
        {
            var advanced = _settings.Current.Advanced;
            foreach (var field in _advanced)
            {
                if (field.Apply(advanced, field.Box.Text.Trim()) is not { } updated)
                {
                    Warn($"\"{field.Label}\" is not a valid number.");
                    return;
                }

                advanced = updated;
            }

            AppSettings Edit(AppSettings current) => current with
            {
                SaveFolder = _saveFolder.Text.Trim(),
                PhoneFolders = _phoneFolders.Lines.Select(l => l.Trim()).Where(l => l.Length > 0).ToList(),
                PollIntervalSeconds = (double)_pollInterval.Value,
                AutoCopyToClipboard = _autoCopy.Checked,
                NotificationsEnabled = _notifications.Checked,
                DownloadExistingOnFirstConnect = _downloadExisting.Checked,
                StartWithWindows = _startWithWindows.Checked,
                FindChangedPort = _findPort.Checked,
                AdbPathOverride = _adbPath.Text.Trim(),
                Advanced = advanced,
            };

            var (valid, problems) = SettingsValidator.Validate(Edit(_settings.Current));
            if (problems.Count > 0)
            {
                Warn(string.Join(Environment.NewLine, problems));
                return;
            }

            if (valid.SaveFolder.Length > 0)
                Directory.CreateDirectory(Environment.ExpandEnvironmentVariables(valid.SaveFolder));

            if (valid.AdbPathOverride.Length > 0 && valid.AdbPathOverride != _settings.Current.AdbPathOverride &&
                await _locator.CheckOverrideAsync(valid.AdbPathOverride, CancellationToken.None) is { } problem)
            {
                Warn(problem);
                return;
            }

            if (IsDisposed) return;
            // Edit the settings as they are now, keeping anything changed elsewhere, such as the chosen phone.
            _settings.Update(Edit);
            Close();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not save the settings");
            Warn("The settings could not be saved: " + ex.Message);
        }
        finally
        {
            if (!IsDisposed) _save.Enabled = true;
        }
    }

    private void BrowseFolder()
    {
        using var picker = new FolderBrowserDialog { UseDescriptionForTitle = true, Description = "Save screenshots to" };
        if (picker.ShowDialog(this) == DialogResult.OK) _saveFolder.Text = picker.SelectedPath;
    }

    private void BrowseAdb()
    {
        using var picker = new OpenFileDialog { Filter = "adb.exe|adb.exe", Title = "Choose adb.exe" };
        if (picker.ShowDialog(this) == DialogResult.OK) _adbPath.Text = picker.FileName;
    }

    private void Warn(string message)
    {
        if (!IsDisposed) MessageBox.Show(this, message, "ZedPhoneShot", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private static string Format(double value) => value.ToString(CultureInfo.CurrentCulture);

    private static bool TryNumber(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value);
}
