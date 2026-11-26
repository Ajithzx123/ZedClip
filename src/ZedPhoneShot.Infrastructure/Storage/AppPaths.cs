using ZedPhoneShot.Core.Configuration;
using ZedPhoneShot.Core.Screenshots;

namespace ZedPhoneShot.Infrastructure.Storage;

/// <summary>Where ZedPhoneShot keeps its files. Everything is per user.</summary>
public sealed record AppPaths(string DataDirectory, string LogDirectory, string DefaultSaveFolder) : ISaveLocation
{
    private const string AppName = "ZedPhoneShot";

    public string SettingsFile => Path.Combine(DataDirectory, "settings.json");
    public string ProcessedFile => Path.Combine(DataDirectory, "processed.json");

    public static AppPaths ForCurrentUser() => new(
        Path.Combine(Folder(Environment.SpecialFolder.ApplicationData), AppName),
        Path.Combine(Folder(Environment.SpecialFolder.LocalApplicationData), AppName, "logs"),
        Path.Combine(Folder(Environment.SpecialFolder.MyPictures), AppName));

    public string Resolve(AppSettings settings) => settings.SaveFolder.Length == 0
        ? DefaultSaveFolder
        : Environment.ExpandEnvironmentVariables(settings.SaveFolder);

    private static string Folder(Environment.SpecialFolder folder) =>
        Environment.GetFolderPath(folder, Environment.SpecialFolderOption.Create);
}
