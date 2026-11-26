using ZedPhoneShot.Core.Adb;

namespace ZedPhoneShot.Core.Screenshots;

public interface IFileStore
{
    void CreateDirectory(string path);

    /// <summary>The file's size, or null if it does not exist.</summary>
    long? GetLength(string path);

    /// <summary>Renames without overwriting. False when the destination already exists.</summary>
    bool TryMove(string source, string destination);

    void DeleteIfExists(string path);

    /// <summary>Deletes files matching a pattern, used to clear leftovers of an interrupted download.</summary>
    void DeleteMatching(string directory, string pattern);
}

public sealed class ScreenshotDownloader(IAdbService adb, IFileStore files)
{
    private const string TempPrefix = ".zedphoneshot-";
    private const string TempSuffix = ".part";

    /// <summary>
    /// Pulls an exact copy to a temporary file, checks its size, then renames it into place without
    /// overwriting. Nothing on the phone is changed.
    /// </summary>
    public async Task<string> DownloadAsync(string serial, RemoteFile file, string folder, CancellationToken cancellationToken)
    {
        files.CreateDirectory(folder);
        var temp = Path.Combine(folder, TempPrefix + Guid.NewGuid().ToString("N") + TempSuffix);
        try
        {
            await adb.PullAsync(serial, file.Path, temp, cancellationToken).ConfigureAwait(false);

            var length = files.GetLength(temp);
            if (length != file.Size)
                throw new IOException($"Downloaded {length?.ToString() ?? "no"} bytes of {file.Name}; expected {file.Size}.");

            var name = LocalFileNaming.Sanitize(file.Name);
            for (var attempt = 0; attempt < 10_000; attempt++)
            {
                var destination = Path.Combine(folder, LocalFileNaming.Candidate(name, attempt));
                if (files.TryMove(temp, destination)) return destination;
            }

            throw new IOException($"No free file name for {name}.");
        }
        finally
        {
            files.DeleteIfExists(temp);
        }
    }

    public void CleanUp(string folder) => files.DeleteMatching(folder, TempPrefix + "*" + TempSuffix);
}
