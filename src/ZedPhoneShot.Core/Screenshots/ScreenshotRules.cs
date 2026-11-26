using ZedPhoneShot.Core.Adb;

namespace ZedPhoneShot.Core.Screenshots;

public static class ScreenshotRules
{
    /// <summary>Images only. Hidden files, including Android's ".pending-" and ".trashed-", are ignored.</summary>
    public static bool IsScreenshot(RemoteFile file)
    {
        var name = file.Name;
        if (name.Length == 0 || name[0] == '.') return false;
        return name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
    }
}
