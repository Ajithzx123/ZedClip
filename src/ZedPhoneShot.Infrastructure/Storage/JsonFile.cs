using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace ZedPhoneShot.Infrastructure.Storage;

/// <summary>Atomic JSON persistence that sets a corrupt file aside instead of losing it.</summary>
internal static class JsonFile
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Null when the file is missing, unreadable or corrupt. A corrupt file is renamed.</summary>
    public static T? Read<T>(string path, ILogger logger) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<T>(json, Options) ?? throw new JsonException("The file contains null.");
        }
        catch (JsonException ex)
        {
            var backup = $"{path}.corrupt-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}";
            try
            {
                File.Move(path, backup, overwrite: true);
                logger.LogError(ex, "{File} is corrupt; saved as {Backup} and using defaults", path, backup);
            }
            catch (Exception move) when (move is IOException or UnauthorizedAccessException)
            {
                logger.LogError(move, "{File} is corrupt and could not be backed up; using defaults", path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Could not read {File}; using defaults", path);
        }

        return null;
    }

    /// <summary>Writes to a temporary file, flushes it to disk, then replaces the target.</summary>
    public static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, value, Options);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temp, path, overwrite: true);
    }
}
