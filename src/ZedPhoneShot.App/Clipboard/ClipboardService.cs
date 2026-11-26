using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using ZedPhoneShot.Core.Configuration;
using ZedPhoneShot.Core.Screenshots;

namespace ZedPhoneShot.App.Clipboard;

/// <summary>Writes images to the clipboard from a dedicated STA thread with its own message loop.</summary>
public sealed class ClipboardService : IClipboardService, IDisposable
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47];

    private readonly ISettingsService _settings;
    private readonly ILogger<ClipboardService> _logger;
    private readonly Thread _thread;
    private readonly Control _dispatcher;
    private bool _disposed;

    public ClipboardService(ISettingsService settings, ILogger<ClipboardService> logger)
    {
        _settings = settings;
        _logger = logger;

        var ready = new TaskCompletionSource<Control>();
        _thread = new Thread(() =>
        {
            try
            {
                using var control = new Control();
                _ = control.Handle; // Create the window on this thread.
                ready.SetResult(control);
                Application.Run();
            }
            catch (Exception ex)
            {
                if (!ready.TrySetException(ex)) _logger.LogError(ex, "The clipboard thread failed");
            }
        })
        { IsBackground = true, Name = "Clipboard" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _dispatcher = ready.Task.GetAwaiter().GetResult();
    }

    public Task<bool> CopyImageAsync(string path, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (cancellationToken.IsCancellationRequested) completion.SetCanceled(cancellationToken);
                else completion.SetResult(Copy(path));
            });
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "The clipboard thread is not available");
            completion.SetResult(false);
        }

        return completion.Task.WaitAsync(cancellationToken);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (!_dispatcher.IsDisposed) _dispatcher.BeginInvoke(Application.ExitThread);
        if (!_thread.Join(TimeSpan.FromSeconds(5))) _logger.LogWarning("The clipboard thread did not stop in time");
    }

    private bool Copy(string path)
    {
        try
        {
            // Read everything first so that the file is never left locked.
            var bytes = File.ReadAllBytes(path);
            using var source = new MemoryStream(bytes);
            using var image = Image.FromStream(source);
            using var bitmap = new Bitmap(image);
            using var png = new MemoryStream();
            if (bytes.AsSpan().StartsWith(PngSignature)) png.Write(bytes);
            else bitmap.Save(png, ImageFormat.Png);
            png.Position = 0;

            var data = new DataObject();
            data.SetImage(bitmap); // CF_BITMAP and CF_DIB for most applications.
            data.SetData("PNG", autoConvert: false, png); // Full quality for those that prefer PNG.

            var advanced = _settings.Current.Advanced;
            // copy: true renders the data now, so it outlives these objects and this process.
            System.Windows.Forms.Clipboard.SetDataObject(
                data, copy: true, advanced.ClipboardRetryCount, advanced.ClipboardRetryDelayMilliseconds);
            _logger.LogInformation("Copied {File} to the clipboard", path);
            return true;
        }
        catch (ExternalException ex)
        {
            _logger.LogWarning(ex, "The clipboard stayed locked; {File} was not copied", path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or OutOfMemoryException)
        {
            // GDI+ reports an unreadable image as ArgumentException or OutOfMemoryException.
            _logger.LogError(ex, "Could not load {File} for the clipboard", path);
        }

        return false;
    }
}
