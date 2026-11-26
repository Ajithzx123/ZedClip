using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Toolkit.Uwp.Notifications;
using ZedPhoneShot.Core.Common;
using ZedPhoneShot.Core.Configuration;
using ZedPhoneShot.Core.Notifications;
using ZedPhoneShot.Core.Screenshots;

namespace ZedPhoneShot.App.Notifications;

public sealed class ToastNotificationService : INotificationService, IDisposable
{
    private const string ActionKey = "action";
    private const string PathKey = "path";
    private const string OpenImage = "open";
    private const string OpenFolder = "folder";

    /// <summary>Windows does not show larger local images in a toast.</summary>
    private const long MaxThumbnailBytes = 3 * 1024 * 1024;

    private readonly ISettingsService _settings;
    private readonly Shell _shell;
    private readonly ILogger<ToastNotificationService> _logger;
    private readonly RepeatLimiter _repeats;

    public ToastNotificationService(
        ISettingsService settings, Shell shell, TimeProvider time, ILogger<ToastNotificationService> logger)
    {
        _settings = settings;
        _shell = shell;
        _logger = logger;
        _repeats = new RepeatLimiter(time,
            () => TimeSpan.FromSeconds(settings.Current.Advanced.RepeatedNotificationWindowSeconds));
        Try(() => ToastNotificationManagerCompat.OnActivated += OnActivated);
    }

    public void ScreenshotSaved(string path, bool copiedToClipboard)
    {
        if (!_settings.Current.NotificationsEnabled) return;
        Try(() =>
        {
            var toast = new ToastContentBuilder()
                .AddArgument(ActionKey, OpenImage)
                .AddArgument(PathKey, path)
                .AddText(Path.GetFileName(path))
                .AddText(copiedToClipboard ? "Copied to clipboard" : "Screenshot saved")
                .AddButton(new ToastButton()
                    .SetContent("Open folder")
                    .AddArgument(ActionKey, OpenFolder)
                    .AddArgument(PathKey, path));
            if (new FileInfo(path) is { Exists: true, Length: <= MaxThumbnailBytes })
                toast.AddInlineImage(new Uri(path));
            toast.Show();
        });
    }

    public void Show(NotificationLevel level, string title, string message)
    {
        if (!_settings.Current.NotificationsEnabled) return;
        if (!_repeats.ShouldEmit($"{title}\n{message}", out _)) return;
        _logger.LogDebug("Notification ({Level}): {Title}: {Message}", level, title, message);
        Try(() => new ToastContentBuilder().AddText(title).AddText(message).Show());
    }

    public void Dispose() => Try(() => ToastNotificationManagerCompat.OnActivated -= OnActivated);

    private void OnActivated(ToastNotificationActivatedEventArgsCompat e) => Try(() =>
    {
        var arguments = ToastArguments.Parse(e.Argument);
        if (!arguments.TryGetValue(ActionKey, out var action) || !arguments.TryGetValue(PathKey, out var path)) return;
        // Only ever open an existing screenshot or the folder around it.
        if (!ScreenshotRules.IsScreenshot(new(path.Replace('\\', '/'), 1, 0))) return;

        if (action == OpenFolder) _shell.ShowInFolder(path);
        else if (action == OpenImage && File.Exists(path)) _shell.OpenFile(path);
    });

    /// <summary>Notifications are a convenience: a failure is logged and never stops syncing.</summary>
    private void Try(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or IOException
                                       or UnauthorizedAccessException or UriFormatException or ArgumentException)
        {
            _logger.LogWarning(ex, "Windows notification failed");
        }
    }
}
