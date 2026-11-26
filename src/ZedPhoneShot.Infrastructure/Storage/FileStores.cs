using Microsoft.Extensions.Logging;
using ZedPhoneShot.Core.Screenshots;

namespace ZedPhoneShot.Infrastructure.Storage;

public sealed class JsonProcessedStore(AppPaths paths, ILogger<JsonProcessedStore> logger) : IProcessedStore
{
    public ProcessedData Load()
    {
        var data = JsonFile.Read<ProcessedData>(paths.ProcessedFile, logger);
        if (data?.Devices is null) return new ProcessedData();

        // Drop anything a hand edit may have broken.
        return data with
        {
            Devices = data.Devices
                .Where(d => d.Value is not null)
                .ToDictionary(d => d.Key, d => d.Value.Where(e => e?.Path is not null).ToList()),
        };
    }

    public void Save(ProcessedData data) => JsonFile.Write(paths.ProcessedFile, data);
}

public sealed class FileStore(ILogger<FileStore> logger) : IFileStore
{
    public void CreateDirectory(string path) => Directory.CreateDirectory(path);

    public long? GetLength(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? file.Length : null;
    }

    public bool TryMove(string source, string destination)
    {
        try
        {
            File.Move(source, destination, overwrite: false);
            return true;
        }
        catch (IOException) when (File.Exists(destination) || Directory.Exists(destination))
        {
            return false;
        }
    }

    public void DeleteIfExists(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (DirectoryNotFoundException)
        {
            // Nothing to delete.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not delete temporary file {File}", path);
        }
    }

    public void DeleteMatching(string directory, string pattern)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var file in Directory.EnumerateFiles(directory, pattern)) DeleteIfExists(file);
    }
}
