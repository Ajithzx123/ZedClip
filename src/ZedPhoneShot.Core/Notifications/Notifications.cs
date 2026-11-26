using ZedPhoneShot.Core.Connection;

namespace ZedPhoneShot.Core.Notifications;

public enum NotificationLevel { Info, Error }

/// <summary>Shows toasts. Implementations honour the "notifications off" setting and rate-limit repeats.</summary>
public interface INotificationService
{
    void ScreenshotSaved(string path, bool copiedToClipboard);

    void Show(NotificationLevel level, string title, string message);
}

public static class ConnectionNotifications
{
    public static (NotificationLevel Level, string Title) Describe(ConnectionNoticeKind kind) => kind switch
    {
        ConnectionNoticeKind.Connected => (NotificationLevel.Info, "Phone connected"),
        ConnectionNoticeKind.Lost => (NotificationLevel.Info, "Connection lost"),
        ConnectionNoticeKind.Reconnected => (NotificationLevel.Info, "Phone reconnected"),
        _ => (NotificationLevel.Error, "ZedPhoneShot needs your attention"),
    };
}
