using Microsoft.Extensions.Logging;
using ZedClip.App.Dialogs;
using ZedClip.App.Panel;
using ZedClip.Core.Configuration;
using ZedClip.Core.Connection;
using ZedClip.Core.Notifications;
using ZedClip.Core.Screenshots;
using ZedClip.Core.Startup;
using ZedClip.Core.State;
using ZedClip.Infrastructure.Storage;

namespace ZedClip.App.Tray;

/// <summary>The tray icon, its menu and the windows it opens. Create and dispose it on the UI thread.</summary>
public sealed class TrayApplication : ApplicationContext
{
    private readonly DeviceConnectionManager _connection;
    private readonly ScreenshotSyncService _sync;
    private readonly ISettingsService _settings;
    private readonly IStartupRegistration _startup;
    private readonly INotificationService _notifications;
    private readonly Func<ConnectDialog> _newConnectDialog;
    private readonly Func<SettingsDialog> _newSettingsDialog;
    private readonly ILogger<TrayApplication> _logger;

    private readonly Control _dispatcher = new();
    private readonly TrayIcons _icons = new();
    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu = new();
    private readonly ToolStripMenuItem _status = new();
    private readonly ToolStripMenuItem _device = new();
    private readonly ToolStripMenuItem _disconnect = new("Disconnect");
    private readonly ToolStripMenuItem _pause = new();
    private readonly ToolStripMenuItem _startWithWindows = new("Start with Windows");

    private readonly Func<TrayPanel> _newPanel;

    private ConnectDialog? _connectDialog;
    private SettingsDialog? _settingsDialog;
    private TrayPanel? _panel;

    public TrayApplication(
        DeviceConnectionManager connection, ScreenshotSyncService sync, ArrivalHandler arrivals,
        ISettingsService settings, IStartupRegistration startup, INotificationService notifications, AppPaths paths,
        Shell shell, Func<ConnectDialog> newConnectDialog, Func<SettingsDialog> newSettingsDialog,
        Func<TrayPanel> newPanel, ILogger<TrayApplication> logger)
    {
        _newPanel = newPanel;
        _connection = connection;
        _sync = sync;
        _settings = settings;
        _startup = startup;
        _notifications = notifications;
        _newConnectDialog = newConnectDialog;
        _newSettingsDialog = newSettingsDialog;
        _logger = logger;
        _ = _dispatcher.Handle;

        void OpenScreenshots() => shell.OpenFolder(paths.Resolve(settings.Current));

        _status.Click += (_, _) => _connection.ReconnectNow();
        _disconnect.Click += (_, _) => _connection.Disconnect();
        _pause.Click += (_, _) =>
        {
            if (_sync.Paused) _sync.Resume();
            else _sync.Pause();
        };
        _startWithWindows.Click += (_, _) => ToggleStartWithWindows();
        _device.DropDownItems.Add(new ToolStripMenuItem()); // So that the submenu arrow is shown.

        _menu.Items.AddRange(
        [
            _status,
            _device,
            new ToolStripSeparator(),
            new ToolStripMenuItem("Connect device…", null, (_, _) => ShowConnect(manual: false)),
            _disconnect,
            _pause,
            new ToolStripSeparator(),
            new ToolStripMenuItem("Open screenshots folder", null, (_, _) => OpenScreenshots()),
            new ToolStripMenuItem("Copy latest screenshot again", null, async (_, _) =>
            {
                try
                {
                    if (!await arrivals.CopyAgainAsync(sync.LatestScreenshot, CancellationToken.None))
                        notifications.Show(NotificationLevel.Info, "Nothing copied", "No saved screenshot could be copied.");
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Could not copy the latest screenshot");
                }
            }),
            new ToolStripSeparator(),
            _startWithWindows,
            new ToolStripMenuItem("Settings…", null, (_, _) => ShowSettings()),
            new ToolStripMenuItem("Open logs folder", null, (_, _) => shell.OpenFolder(paths.LogDirectory)),
            new ToolStripSeparator(),
            new ToolStripMenuItem("Exit", null, (_, _) => ExitThread()),
        ]);
        _menu.Opening += (_, _) => RefreshMenu();

        _icon = new NotifyIcon { Icon = _icons[TrayIconKind.Idle], ContextMenuStrip = _menu };
        // Left click opens the panel; right click shows the menu.
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) TogglePanel();
        };
        _connection.StatusChanged += OnStatusChanged;
        _settings.Changed += OnSettingsChanged;
        ShowStatus(_connection.Status);
        _icon.Visible = true;
        ApplyStartup(_settings.Current);
    }

    /// <summary>Safe to call from any thread.</summary>
    public void RequestExit() => Post(ExitThread);

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_dispatcher.IsDisposed)
        {
            _connection.StatusChanged -= OnStatusChanged;
            _settings.Changed -= OnSettingsChanged;
            _panel?.CloseForExit();
            _connectDialog?.Close(); // Cancels a pairing session in progress.
            _connectDialog?.Dispose();
            _settingsDialog?.Dispose();
            _icon.Visible = false; // Otherwise a ghost icon stays until the mouse passes over it.
            _icon.Dispose();
            _menu.Dispose();
            _icons.Dispose();
            _dispatcher.Dispose();
        }

        base.Dispose(disposing);
    }

    private void TogglePanel()
    {
        try
        {
            if (_panel is null)
            {
                _panel = _newPanel();
                _panel.SettingsRequested += ShowSettings;
                _panel.ManualPairingRequested += () => ShowConnect(manual: true);
            }

            _panel.Toggle();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not open the tray panel");
            _notifications.Show(NotificationLevel.Error, "ZedClip", "The panel could not open. Use the right-click menu.");
        }
    }

    private void ShowConnect(bool manual = false)
    {
        if (_connectDialog is null or { IsDisposed: true })
        {
            _connectDialog = _newConnectDialog();
            _connectDialog.FormClosed += (sender, _) => (sender as Form)?.Dispose();
        }

        if (manual) _connectDialog.SelectManualTab();
        Bring(_connectDialog);
    }

    private void ShowSettings()
    {
        if (_settingsDialog is null or { IsDisposed: true })
        {
            _settingsDialog = _newSettingsDialog();
            _settingsDialog.FormClosed += (sender, _) => (sender as Form)?.Dispose();
        }

        Bring(_settingsDialog);
    }

    private static void Bring(Form form)
    {
        form.Show();
        if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
        form.Activate();
    }

    private void ToggleStartWithWindows()
    {
        var enable = !_settings.Current.StartWithWindows;
        _settings.Update(s => s with { StartWithWindows = enable });
    }

    private void ApplyStartup(AppSettings settings)
    {
        if (Environment.ProcessPath is { } executable && !_startup.Apply(settings.StartWithWindows, executable))
            _notifications.Show(NotificationLevel.Error, "Start with Windows",
                "The startup entry could not be changed. See the log.");
    }

    private void OnSettingsChanged(AppSettings settings) => Post(() => ApplyStartup(settings));

    private void OnStatusChanged(ConnectionStatus previous, ConnectionStatus next) => Post(() => ShowStatus(next));

    private void RefreshMenu()
    {
        var last = _settings.Current.LastDevice;
        ShowStatus(_connection.Status);
        _disconnect.Enabled = last is not null && !_connection.IsDisconnectedByUser;
        _pause.Text = _sync.Paused ? "Resume monitoring" : "Pause monitoring";
        _startWithWindows.Checked = _settings.Current.StartWithWindows;

        _device.Text = "Device: " + (last?.Model ?? "none");
        var old = _device.DropDownItems.Cast<ToolStripItem>().ToList();
        _device.DropDownItems.Clear();
        foreach (var item in old) item.Dispose();

        foreach (var available in _connection.AvailableDevices)
        {
            var id = available.Id;
            _device.DropDownItems.Add(new ToolStripMenuItem(
                $"{available.Model} ({available.Serial})", null, (_, _) => _connection.SelectDevice(id))
            {
                Checked = id == last?.Id,
            });
        }

        if (_device.DropDownItems.Count == 0)
            _device.DropDownItems.Add(new ToolStripMenuItem("No phones connected") { Enabled = false });
    }

    private void ShowStatus(ConnectionStatus status)
    {
        var canReconnect = _settings.Current.LastDevice is not null &&
                           status.State is ConnectionState.Reconnecting or ConnectionState.NoDevice
                               or ConnectionState.Offline or ConnectionState.Error;
        var (kind, text) = status.State switch
        {
            ConnectionState.Connected => (TrayIconKind.Connected, $"Connected to {status.Model}"),
            ConnectionState.Reconnecting => (TrayIconKind.Working, "Disconnected – click to reconnect"),
            ConnectionState.Connecting => (TrayIconKind.Working, "Connecting…"),
            ConnectionState.Pairing => (TrayIconKind.Working, "Pairing…"),
            ConnectionState.Suspended => (TrayIconKind.Idle, "Suspended"),
            ConnectionState.NoDevice => (TrayIconKind.Idle,
                canReconnect ? "Disconnected – click to reconnect" : "Disconnected"),
            ConnectionState.Offline => (TrayIconKind.Problem, "Phone offline – click to reconnect"),
            ConnectionState.Unauthorized => (TrayIconKind.Problem, "Accept the prompt on the phone"),
            ConnectionState.AdbNotFound => (TrayIconKind.Problem, "ADB not found"),
            _ => (TrayIconKind.Problem, "Error – see the log"),
        };
        if (_sync.Paused && status.State == ConnectionState.Connected)
            (kind, text) = (TrayIconKind.Idle, "Monitoring paused");

        _status.Text = "Status: " + text;
        _status.ToolTipText = status.Detail ?? "";
        _status.Enabled = canReconnect;
        _icon.Icon = _icons[kind];
        var tooltip = "ZedClip – " + text;
        _icon.Text = tooltip.Length <= 127 ? tooltip : tooltip[..127];
    }

    private void Post(Action action)
    {
        if (_dispatcher.IsDisposed) return;
        try
        {
            _dispatcher.BeginInvoke(action);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogDebug(ex, "The tray is shutting down");
        }
    }
}
