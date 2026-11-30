using System.ComponentModel;
using System.Security;
using System.Windows.Forms.Integration;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using ZedClip.App.Dialogs;
using ZedClip.Core.Adb;
using ZedClip.Core.Configuration;
using ZedClip.Core.Connection;
using ZedClip.Core.Pairing;
using ZedClip.Core.Screenshots;
using ZedClip.Core.State;
using Visibility = System.Windows.Visibility;

namespace ZedClip.App.Panel;

/// <summary>
/// The small window that opens from the tray icon. It shows a QR code while no phone is connected and the
/// available features once one is. It closes when the user clicks elsewhere. Use it on the UI thread.
/// </summary>
public partial class TrayPanel : System.Windows.Window
{
    /// <summary>Clicking the tray icon first deactivates the panel; that same click must not reopen it.</summary>
    private static readonly TimeSpan ReopenGuard = TimeSpan.FromMilliseconds(300);

    private readonly DeviceConnectionManager _connection;
    private readonly ScreenshotSyncService _sync;
    private readonly ArrivalHandler _arrivals;
    private readonly PairingService _pairing;
    private readonly PairingCredentialGenerator _credentials;
    private readonly IAdbLocator _locator;
    private readonly ISettingsService _settings;
    private readonly ILogger<TrayPanel> _logger;

    private CancellationTokenSource? _codeCancellation;
    private Task _codeSession = Task.CompletedTask;
    private PairingStage _codeStage;
    private bool _codeRunning;
    private bool _codeFinished;
    private bool _codeSucceeded;
    private bool _syncing;
    private bool _exiting;
    private long _hiddenAt;
    private System.Drawing.Point _anchor;

    public TrayPanel(
        DeviceConnectionManager connection, ScreenshotSyncService sync, ArrivalHandler arrivals,
        PairingService pairing, PairingCredentialGenerator credentials, IAdbLocator locator,
        ISettingsService settings, ILogger<TrayPanel> logger)
    {
        _connection = connection;
        _sync = sync;
        _arrivals = arrivals;
        _pairing = pairing;
        _credentials = credentials;
        _locator = locator;
        _settings = settings;
        _logger = logger;

        InitializeComponent();
        ElementHost.EnableModelessKeyboardInterop(this);

        SettingsButton.Click += (_, _) => Leave(SettingsRequested);
        ManualButton.Click += (_, _) => Leave(ManualPairingRequested);
        ReconnectButton.Click += (_, _) => _connection.ReconnectNow();
        NewCodeButton.Click += (_, _) =>
        {
            _codeFinished = false;
            Refresh();
        };
        SyncButton.Click += async (_, _) => await SyncLatestAsync();
        MessageButton.Click += (_, _) =>
        {
            if (_connection.Status.State == ConnectionState.AdbNotFound) Leave(ManualPairingRequested);
            else if (_connection.Status.State == ConnectionState.Error) Leave(SettingsRequested);
            else _connection.ReconnectNow();
        };

        Deactivated += (_, _) => HidePanel();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape) HidePanel();
        };
        SizeChanged += (_, _) =>
        {
            if (IsVisible) Place();
        };
        _connection.StatusChanged += OnStatusChanged;
    }

    public event Action? SettingsRequested;
    public event Action? ManualPairingRequested;

    /// <summary>Opens the panel beside the pointer, or closes it if it is open.</summary>
    public void Toggle()
    {
        if (IsVisible)
        {
            HidePanel();
            return;
        }

        if (_hiddenAt != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(_hiddenAt) < ReopenGuard) return;
        Open();
    }

    public void Open()
    {
        ApplyTheme(UsesDarkTheme());
        _anchor = System.Windows.Forms.Cursor.Position;
        _codeFinished = _codeSucceeded = false; // Every opening offers a fresh code.
        SyncMessage.Visibility = Visibility.Collapsed;

        Opacity = 0; // Until it is in place.
        Show();
        Refresh();
        UpdateLayout();
        Place();
        Opacity = 1;
        Activate();
    }

    /// <summary>Closes the panel for good, cancelling a code that is still waiting.</summary>
    public void CloseForExit()
    {
        _exiting = true;
        _connection.StatusChanged -= OnStatusChanged;
        _codeCancellation?.Cancel();
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting)
        {
            e.Cancel = true; // Alt+F4 only hides it.
            HidePanel();
        }

        base.OnClosing(e);
    }

    internal void ApplyTheme(bool dark)
    {
        void Set(string key, string colour) =>
            Resources[key] = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(colour));

        Set("Surface", dark ? "#1F2126" : "#FFFFFF");
        Set("Card", dark ? "#2B2E35" : "#F3F4F6");
        Set("CardHover", dark ? "#373B44" : "#E8EAEE");
        Set("Line", dark ? "#3A3E47" : "#D9DCE1");
        Set("Ink", dark ? "#F2F3F5" : "#17191D");
        Set("Muted", dark ? "#A9AFBB" : "#5C6370");
    }

    private void HidePanel()
    {
        if (!IsVisible) return;
        _hiddenAt = System.Diagnostics.Stopwatch.GetTimestamp();
        Hide();
        StopWaitingCode();
    }

    private void Leave(Action? next)
    {
        HidePanel();
        next?.Invoke();
    }

    private void OnStatusChanged(ConnectionStatus previous, ConnectionStatus next)
    {
        if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(Refresh);
    }

    private void Refresh()
    {
        if (_exiting) return;
        var status = _connection.Status;
        var (colour, text) = status.State switch
        {
            ConnectionState.Connected => ("#2ECC71", $"Connected to {status.Model}"),
            ConnectionState.Connecting => ("#F39C12", "Connecting…"),
            ConnectionState.Reconnecting => ("#F39C12", "Trying to reconnect…"),
            ConnectionState.Pairing => ("#F39C12", "Pairing…"),
            ConnectionState.Unauthorized => ("#E74C3C", "Waiting for permission"),
            ConnectionState.AdbNotFound => ("#E74C3C", "ADB not found"),
            ConnectionState.Error => ("#E74C3C", "Something needs attention"),
            ConnectionState.Suspended => ("#95A5A6", "Suspended"),
            _ => ("#95A5A6", "Not connected"),
        };
        StatusDot.Fill = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(colour));
        StatusText.Text = status.State == ConnectionState.Connected && _sync.Paused
            ? text + " (monitoring paused)"
            : text;

        var connected = status.State == ConnectionState.Connected;
        if (connected) _codeFinished = _codeSucceeded = false;
        var message = status.State switch
        {
            ConnectionState.Unauthorized => ("Unlock your phone and accept the debugging prompt.", "Try again"),
            ConnectionState.AdbNotFound => ("ZedClip needs Android platform-tools.", "Set up ADB"),
            ConnectionState.Error => (status.Detail ?? "See the log for details.", "Open settings"),
            ConnectionState.Suspended => ("Windows is resuming.", "Reconnect"),
            _ => ((string, string)?)null,
        };
        var pair = !connected && message is null;

        ConnectedView.Visibility = Show(connected);
        PairView.Visibility = Show(pair);
        MessageView.Visibility = Show(message is not null);
        if (message is var (body, action))
        {
            MessageText.Text = body;
            MessageButton.Content = action;
        }

        ReconnectButton.Visibility = Show(_settings.Current.LastDevice is not null);
        NewCodeButton.Visibility = Show(_codeFinished && !_codeSucceeded);

        if (pair && IsVisible) Observe(StartCodeAsync());
        else StopWaitingCode();

        static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task StartCodeAsync()
    {
        if (_codeRunning || _codeFinished) return;
        if (_locator.Current?.Selected is { SupportsWirelessPairing: false } old)
        {
            SetCode(null);
            PairStatus.Text = $"QR pairing needs platform-tools {AdbInstallation.MinimumPairingVersion} or later; " +
                              $"this adb is {old.Version}.";
            return;
        }

        _codeRunning = true;
        try
        {
            // A cancelled session may still be unwinding.
            await _codeSession;
            if (!IsVisible || PairView.Visibility != Visibility.Visible) return;

            var credentials = _credentials.Create();
            using var cancellation = new CancellationTokenSource();
            _codeCancellation = cancellation;
            _codeStage = PairingStage.WaitingForScan;
            SetCode(QrCodeRenderer.RenderPng(credentials.QrPayload));
            PairStatus.Text = "Waiting for you to scan the code…";

            var progress = new WindowProgress(this, p =>
            {
                if (_codeCancellation != cancellation) return;
                _codeStage = p.Stage;
                PairStatus.Text = p.Message;
                if (p.Stage != PairingStage.WaitingForScan) SetCode(null);
            });
            var session = _pairing.PairWithQrAsync(credentials, progress, cancellation.Token);
            _codeSession = session;
            try
            {
                var outcome = await session;
                SetCode(null); // The code holds the password; do not leave it on screen.
                if (outcome.Stage != PairingStage.Cancelled)
                {
                    PairStatus.Text = outcome.Message;
                    // Also after success: no new code while the connection state catches up.
                    _codeFinished = true;
                    _codeSucceeded = outcome.Succeeded;
                }
            }
            finally
            {
                _codeCancellation = null;
            }
        }
        catch
        {
            _codeFinished = true; // Do not retry in a loop.
            _codeSucceeded = false;
            _codeSession = Task.CompletedTask;
            SetCode(null);
            PairStatus.Text = "Pairing could not start. See the log.";
            throw;
        }
        finally
        {
            _codeRunning = false;
            if (!_exiting) Refresh();
        }
    }

    /// <summary>
    /// Cancels a code nobody has scanned. Once the phone has been found the pairing carries on, even if the panel
    /// is closed.
    /// </summary>
    private void StopWaitingCode()
    {
        if (_codeCancellation is null || _codeStage != PairingStage.WaitingForScan) return;
        _codeCancellation.Cancel();
    }

    private void SetCode(byte[]? png)
    {
        if (png is null)
        {
            CodeImage.Source = null;
            CodeFrame.Visibility = Visibility.Collapsed;
            return;
        }

        using var stream = new MemoryStream(png);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        CodeImage.Source = image;
        CodeFrame.Visibility = Visibility.Visible;
    }

    private async Task SyncLatestAsync()
    {
        if (_syncing) return;
        _syncing = true;
        SyncButton.IsEnabled = false;
        SyncTitle.Text = "Syncing…";
        SyncMessage.Visibility = Visibility.Collapsed;
        try
        {
            var result = await _sync.GetLatestFromPhoneAsync(CancellationToken.None);
            SyncMessage.Text = result.Outcome != LatestOutcome.Ready
                ? result.Message
                : await _arrivals.CopyAgainAsync(result.LocalPath, CancellationToken.None)
                    ? "Copied. Press Ctrl+V to paste."
                    : "Saved, but the clipboard was busy. Try again.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not sync the latest screenshot");
            SyncMessage.Text = "Something went wrong. See the log.";
        }
        finally
        {
            SyncMessage.Visibility = Visibility.Visible;
            SyncTitle.Text = "Sync mobile screenshot";
            SyncButton.IsEnabled = true;
            _syncing = false;
        }
    }

    /// <summary>Puts the panel at the screen edge nearest to where the tray icon was clicked.</summary>
    private void Place()
    {
        if (System.Windows.PresentationSource.FromVisual(this) is not HwndSource { CompositionTarget: { } target }) return;
        var area = Screen.FromPoint(_anchor).WorkingArea;
        var transform = target.TransformFromDevice;
        var topLeft = transform.Transform(new System.Windows.Point(area.Left, area.Top));
        var bottomRight = transform.Transform(new System.Windows.Point(area.Right, area.Bottom));
        var pointer = transform.Transform(new System.Windows.Point(_anchor.X, _anchor.Y));

        Left = Math.Clamp(pointer.X - ActualWidth / 2, topLeft.X, Math.Max(topLeft.X, bottomRight.X - ActualWidth));
        var lowerHalf = pointer.Y > (topLeft.Y + bottomRight.Y) / 2;
        Top = lowerHalf ? Math.Max(topLeft.Y, bottomRight.Y - ActualHeight) : topLeft.Y;
    }

    private bool UsesDarkTheme()
    {
        try
        {
            return Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1) is 0;
        }
        catch (Exception ex) when (ex is SecurityException or IOException)
        {
            _logger.LogDebug(ex, "Could not read the Windows theme");
            return false;
        }
    }

    /// <summary>
    /// Delivers progress on the window's own thread, whichever thread reports it and whatever synchronisation
    /// context happened to be current.
    /// </summary>
    private sealed class WindowProgress(System.Windows.Window window, Action<PairingProgress> show)
        : IProgress<PairingProgress>
    {
        public void Report(PairingProgress value)
        {
            if (!window.Dispatcher.HasShutdownStarted) window.Dispatcher.BeginInvoke(() => show(value));
        }
    }

    /// <summary>Observes a task started by the window.</summary>
    private async void Observe(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The tray panel hit an error");
        }
    }
}
