using Microsoft.Extensions.Logging;
using ZedPhoneShot.Core.Configuration;
using ZedPhoneShot.Core.Connection;
using ZedPhoneShot.Core.Screenshots;
using ZedPhoneShot.Core.State;
using ZedPhoneShot.Infrastructure.Storage;

namespace ZedPhoneShot.App.Tray;

/// <summary>The tray icon and its menu. Create and dispose it on the UI thread.</summary>
public sealed class TrayApplication : ApplicationContext
{
    private readonly DeviceConnectionManager _connection;
    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu = new();
    private readonly ToolStripMenuItem _status = new() { Enabled = false };
    private readonly Control _dispatcher = new();

    public TrayApplication(
        DeviceConnectionManager connection, ScreenshotSyncService sync, ArrivalHandler arrivals,
        ISettingsService settings, AppPaths paths, Shell shell, ILogger<TrayApplication> logger)
    {
        _connection = connection;
        _ = _dispatcher.Handle;

        void OpenScreenshots() => shell.OpenFolder(paths.Resolve(settings.Current));

        _menu.Items.AddRange(
        [
            _status,
            new ToolStripSeparator(),
            new ToolStripMenuItem("Open screenshots folder", null, (_, _) => OpenScreenshots()),
            new ToolStripMenuItem("Copy latest screenshot again", null, async (_, _) =>
            {
                try
                {
                    await arrivals.CopyAgainAsync(sync.LatestScreenshot, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Could not copy the latest screenshot");
                }
            }),
            new ToolStripMenuItem("Open logs folder", null, (_, _) => shell.OpenFolder(paths.LogDirectory)),
            new ToolStripSeparator(),
            new ToolStripMenuItem("Exit", null, (_, _) => ExitThread()),
        ]);

        _icon = new NotifyIcon { Icon = SystemIcons.Application, ContextMenuStrip = _menu, Visible = true };
        _icon.DoubleClick += (_, _) => OpenScreenshots();
        _connection.StatusChanged += OnStatusChanged;
        Show(_connection.Status);
    }

    /// <summary>Safe to call from any thread.</summary>
    public void RequestExit() => Post(ExitThread);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _connection.StatusChanged -= OnStatusChanged;
            _icon.Visible = false; // Otherwise a ghost icon stays until the mouse passes over it.
            _icon.Dispose();
            _menu.Dispose();
            _dispatcher.Dispose();
        }

        base.Dispose(disposing);
    }

    private void OnStatusChanged(ConnectionStatus previous, ConnectionStatus next) => Post(() => Show(next));

    private void Show(ConnectionStatus status)
    {
        var text = status.State switch
        {
            ConnectionState.Connected => $"Connected to {status.Model}",
            ConnectionState.AdbNotFound => "ADB not found",
            ConnectionState.NoDevice => "Disconnected",
            ConnectionState.Reconnecting => "Reconnecting…",
            ConnectionState.Connecting => "Connecting…",
            ConnectionState.Pairing => "Pairing…",
            ConnectionState.Unauthorized => "Accept the prompt on the phone",
            ConnectionState.Offline => "Phone offline",
            ConnectionState.Suspended => "Suspended",
            _ => "Error – see the log",
        };
        _status.Text = "Status: " + text;
        var tooltip = "ZedPhoneShot – " + text;
        _icon.Text = tooltip.Length <= 127 ? tooltip : tooltip[..127];
    }

    private void Post(Action action)
    {
        if (!_dispatcher.IsDisposed) _dispatcher.BeginInvoke(action);
    }
}
