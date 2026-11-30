using Microsoft.Extensions.Logging;
using ZedClip.Core.Adb;
using ZedClip.Core.Configuration;
using ZedClip.Core.Pairing;

namespace ZedClip.App.Dialogs;

/// <summary>
/// Pairs and connects a phone, by QR code or by hand. Minimising hides the window and keeps the session;
/// closing it cancels the session.
/// </summary>
public sealed class ConnectDialog : Form
{
    private const string PlatformToolsPage = "https://developer.android.com/tools/releases/platform-tools";
    private const int TextWidth = 400;

    private readonly PairingService _pairing;
    private readonly PairingCredentialGenerator _credentials;
    private readonly IAdbLocator _locator;
    private readonly ISettingsService _settings;
    private readonly ILogger<ConnectDialog> _logger;

    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
    private readonly TabPage _qrPage = new("Pair with QR code") { UseVisualStyleBackColor = true };
    private readonly TabPage _manualPage = new("Manual") { UseVisualStyleBackColor = true };
    private readonly PictureBox _code = new()
    {
        Size = new Size(260, 260), SizeMode = PictureBoxSizeMode.Zoom, Anchor = AnchorStyles.None, BackColor = Color.White,
    };
    private readonly Label _qrStatus = Ui.Text("", TextWidth);
    private readonly Button _retry;
    private readonly TextBox _pairAddress = new() { Width = 220, PlaceholderText = "192.168.1.20:37123" };
    private readonly TextBox _pairCode = new() { Width = 220, PlaceholderText = "6 digits", MaxLength = 7 };
    private readonly TextBox _connectAddress = new() { Width = 220, PlaceholderText = "192.168.1.20:41234" };
    private readonly Label _manualStatus = Ui.Text("", TextWidth);
    private readonly Button _connect;
    private readonly Button _close;
    private readonly FlowLayoutPanel _adbPanel = new()
    {
        Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false,
        Padding = new Padding(12, 8, 12, 4), Visible = false,
    };
    private readonly Label _adbMessage = Ui.Text("", TextWidth);

    private CancellationTokenSource? _cancellation;
    private Task _session = Task.CompletedTask;
    private int _generation;
    private bool _manualRunning;

    public ConnectDialog(
        PairingService pairing, PairingCredentialGenerator credentials, IAdbLocator locator,
        ISettingsService settings, Shell shell, ILogger<ConnectDialog> logger)
    {
        _pairing = pairing;
        _credentials = credentials;
        _locator = locator;
        _settings = settings;
        _logger = logger;

        Ui.Prepare(this, "Connect a phone – ZedClip");
        ClientSize = new Size(460, 560);
        MinimizeBox = true;

        _retry = Ui.Button("Retry", (_, _) => Observe(StartQrAsync()));
        _retry.Anchor = AnchorStyles.None;
        _retry.Visible = false;
        _connect = Ui.Button("Connect", (_, _) => Observe(StartManualAsync()));
        _close = Ui.Button("Close", (_, _) => Close());
        CancelButton = _close;

        var qr = Ui.Table(1);
        qr.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        qr.AddRow(Ui.Text(
            "On your phone: Developer options → Wireless debugging → Pair device with QR code.\n" +
            "Phone and PC must be on the same Wi-Fi.", TextWidth));
        qr.AddRow(_code);
        qr.AddRow(_qrStatus);
        qr.AddRow(_retry);
        _qrPage.Controls.Add(qr);

        var manual = Ui.Table(2);
        manual.AddRow(Ui.Text(
            "First time only: on the phone choose \"Pair device with pairing code\" and copy the address and code " +
            "from that popup.", TextWidth));
        manual.SetColumnSpan(manual.GetControlFromPosition(0, 0)!, 2);
        manual.AddRow(Ui.Text("Pairing IP:PORT"), _pairAddress);
        manual.AddRow(Ui.Text("Pairing code"), _pairCode);
        var connectHelp = Ui.Text(
            "Then enter the IP address and port shown on the Wireless debugging screen itself. It differs from the " +
            "pairing port.", TextWidth);
        manual.AddRow(connectHelp);
        manual.SetColumnSpan(connectHelp, 2);
        manual.AddRow(Ui.Text("Connection IP:PORT"), _connectAddress);
        manual.AddRow(Ui.Text(""), _connect);
        manual.AddRow(_manualStatus);
        manual.SetColumnSpan(_manualStatus, 2);
        _manualPage.Controls.Add(manual);

        var download = new LinkLabel { Text = "Download Android platform-tools", AutoSize = true };
        download.LinkClicked += (_, _) => shell.OpenFile(PlatformToolsPage);
        _adbPanel.Controls.AddRange([_adbMessage, download, Ui.Button("Browse for adb.exe…", (_, _) => Observe(BrowseAdbAsync()))]);

        _tabs.TabPages.AddRange([_qrPage, _manualPage]);
        _tabs.Selecting += (_, e) => e.Cancel = _manualRunning;
        _tabs.SelectedIndexChanged += (_, _) => Observe(_tabs.SelectedTab == _qrPage ? StartQrAsync() : StopAsync());

        Controls.Add(_tabs);
        Controls.Add(_adbPanel);
        Controls.Add(Ui.ButtonBar(_close));
        ResumeLayout(performLayout: true);
    }

    /// <summary>Opens, or switches to, pairing by typed address and code.</summary>
    public void SelectManualTab() => _tabs.SelectedTab = _manualPage;

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _connectAddress.Text = _settings.Current.LastDevice?.LastEndpoint ?? "";
        Observe(InitialiseAsync());
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (WindowState == FormWindowState.Minimized) Hide();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _generation++;
        _cancellation?.Cancel();
        SetCode(null);
        base.OnFormClosed(e);
    }

    private async Task InitialiseAsync()
    {
        var selection = await _locator.RefreshAsync(CancellationToken.None);
        if (IsDisposed) return;
        _adbPanel.Visible = selection.Selected is null;
        _adbMessage.Text = selection.Error ?? "";
        _tabs.Enabled = selection.Selected is not null;
        if (selection.Selected is not null && _tabs.SelectedTab == _qrPage) await StartQrAsync();
    }

    private async Task BrowseAdbAsync()
    {
        using var picker = new OpenFileDialog { Filter = "adb.exe|adb.exe", Title = "Choose adb.exe" };
        if (picker.ShowDialog(this) != DialogResult.OK) return;

        var problem = await _locator.CheckOverrideAsync(picker.FileName, CancellationToken.None);
        if (IsDisposed) return;
        if (problem is not null)
        {
            MessageBox.Show(this, problem, "ZedClip", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _settings.Update(s => s with { AdbPathOverride = picker.FileName });
        await InitialiseAsync();
    }

    private async Task StartQrAsync()
    {
        var generation = ++_generation;
        await StopAsync();
        // Another start, a tab change or closing may have happened while waiting.
        if (generation != _generation || IsDisposed || _tabs.SelectedTab != _qrPage) return;

        _retry.Visible = false;
        if (_locator.Current?.Selected is { SupportsWirelessPairing: false } old)
        {
            SetCode(null);
            _qrStatus.Text = $"QR pairing needs platform-tools {AdbInstallation.MinimumPairingVersion} or later; " +
                             $"this adb is {old.Version}. Update platform-tools, or connect an already paired phone " +
                             "from the Manual tab.";
            return;
        }

        var credentials = _credentials.Create();
        SetCode(QrCodeRenderer.Render(credentials.QrPayload));
        var outcome = await RunAsync(
            token => _pairing.PairWithQrAsync(credentials, Progress(generation, _qrStatus), token));
        if (generation != _generation || IsDisposed) return;

        SetCode(null); // The code holds the password; do not leave it on screen.
        _qrStatus.Text = outcome.Message;
        _retry.Visible = !outcome.Succeeded;
        _close.Text = "Close";
    }

    private async Task StartManualAsync()
    {
        if (_manualRunning) return;
        var (request, errors) = ManualPairingInput.Validate(_pairAddress.Text, _pairCode.Text, _connectAddress.Text);
        if (request is null)
        {
            _manualStatus.Text = string.Join(Environment.NewLine, errors);
            return;
        }

        var generation = ++_generation;
        _manualRunning = true;
        _connect.Enabled = false;
        try
        {
            await StopAsync();
            var outcome = await RunAsync(
                token => _pairing.PairManuallyAsync(request, Progress(generation, _manualStatus), token));
            if (IsDisposed) return;
            _manualStatus.Text = outcome.Message;
            if (outcome.Succeeded) _pairCode.Clear();
        }
        finally
        {
            _manualRunning = false;
            if (!IsDisposed)
            {
                _connect.Enabled = true;
                _close.Text = "Close";
            }
        }
    }

    private async Task<PairingOutcome> RunAsync(Func<CancellationToken, Task<PairingOutcome>> start)
    {
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        _close.Text = "Cancel";
        var session = start(cancellation.Token);
        _session = session;
        try
        {
            return await session;
        }
        finally
        {
            if (_cancellation == cancellation) _cancellation = null;
        }
    }

    private async Task StopAsync()
    {
        _cancellation?.Cancel();
        try
        {
            await _session;
        }
        catch (Exception ex)
        {
            // Its own caller reports it; here it only needs to have finished.
            _logger.LogDebug(ex, "The previous pairing session ended with an error");
        }
    }

    private Progress<PairingProgress> Progress(int generation, Label target) => new(p =>
    {
        if (generation == _generation && !IsDisposed) target.Text = p.Message;
    });

    private void SetCode(Bitmap? image)
    {
        var old = _code.Image;
        _code.Image = image;
        old?.Dispose();
    }

    /// <summary>Observes a task started by a UI event.</summary>
    private async void Observe(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The Connect window hit an error");
            if (IsDisposed) return;
            var message = "Something went wrong. See the log for details.";
            _qrStatus.Text = _manualStatus.Text = message;
            _retry.Visible = true;
        }
    }
}
