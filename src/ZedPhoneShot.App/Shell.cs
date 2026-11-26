using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace ZedPhoneShot.App;

/// <summary>Opens files and folders with Windows.</summary>
public sealed class Shell(ILogger<Shell> logger)
{
    public void OpenFolder(string folder) => Run(() =>
    {
        Directory.CreateDirectory(folder);
        Start(new ProcessStartInfo(folder) { UseShellExecute = true });
    }, folder);

    public void OpenFile(string path) => Run(() => Start(new ProcessStartInfo(path) { UseShellExecute = true }), path);

    /// <summary>Opens the containing folder with the file selected.</summary>
    public void ShowInFolder(string path)
    {
        if (!File.Exists(path))
        {
            if (Path.GetDirectoryName(path) is { } folder) OpenFolder(folder);
            return;
        }

        Run(() => Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")), path);
    }

    private static void Start(ProcessStartInfo info)
    {
        using var process = Process.Start(info);
    }

    private void Run(Action action, string target)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Could not open {Target}", target);
        }
    }
}
