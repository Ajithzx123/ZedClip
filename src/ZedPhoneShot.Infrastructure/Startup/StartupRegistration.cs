using System.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using ZedPhoneShot.Core.Startup;

namespace ZedPhoneShot.Infrastructure.Startup;

/// <summary>A value under the current user's Run key. No administrator rights are needed.</summary>
public sealed class StartupRegistration(
    ILogger<StartupRegistration> logger, string keyPath = StartupRegistration.RunKey) : IStartupRegistration
{
    public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "ZedPhoneShot";

    public static string Command(string executablePath) => $"\"{executablePath}\" --minimized";

    public bool Apply(bool enabled, string executablePath)
    {
        try
        {
            if (!enabled)
            {
                using var existing = Registry.CurrentUser.OpenSubKey(keyPath, writable: true);
                existing?.DeleteValue(ValueName, throwOnMissingValue: false);
                return true;
            }

            using var key = Registry.CurrentUser.CreateSubKey(keyPath);
            var command = Command(executablePath);
            if (!command.Equals(key.GetValue(ValueName) as string, StringComparison.Ordinal))
                key.SetValue(ValueName, command, RegistryValueKind.String);
            return true;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            logger.LogError(ex, "Could not change the Start with Windows entry (enabled: {Enabled})", enabled);
            return false;
        }
    }
}
