using Microsoft.Extensions.Logging;
using ZedPhoneShot.Core.Configuration;
using ZedPhoneShot.Core.Notifications;

namespace ZedPhoneShot.Core.Screenshots;

public interface IClipboardService
{
    /// <summary>Puts the image on the clipboard. False if it could not, after retrying.</summary>
    Task<bool> CopyImageAsync(string path, CancellationToken cancellationToken);
}

/// <summary>What happens after screenshots are saved: the newest goes to the clipboard and each gets a toast.</summary>
public sealed class ArrivalHandler(
    IClipboardService clipboard, INotificationService notifications, ISettingsService settings, ILogger<ArrivalHandler> logger)
{
    public async Task HandleAsync(IReadOnlyList<SavedScreenshot> saved, CancellationToken cancellationToken)
    {
        if (saved.Count == 0) return;
        var newest = saved.MaxBy(s => s.Source.ModifiedUnixSeconds)!;
        var copied = false;
        if (settings.Current.AutoCopyToClipboard)
        {
            copied = await clipboard.CopyImageAsync(newest.LocalPath, cancellationToken).ConfigureAwait(false);
            if (!copied)
                notifications.Show(NotificationLevel.Error, "Clipboard unavailable",
                    $"{Path.GetFileName(newest.LocalPath)} was saved but could not be copied. Use \"Copy latest screenshot again\".");
        }

        foreach (var screenshot in saved)
            notifications.ScreenshotSaved(screenshot.LocalPath, copied && screenshot == newest);
    }

    public async Task<bool> CopyAgainAsync(string? path, CancellationToken cancellationToken)
    {
        if (path is null || !File.Exists(path))
        {
            logger.LogInformation("No downloaded screenshot available to copy again");
            return false;
        }

        return await clipboard.CopyImageAsync(path, cancellationToken).ConfigureAwait(false);
    }
}
