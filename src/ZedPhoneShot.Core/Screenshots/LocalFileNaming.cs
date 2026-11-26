namespace ZedPhoneShot.Core.Screenshots;

public static class LocalFileNaming
{
    private static readonly char[] Invalid = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    private static readonly HashSet<string> Reserved = new(
        new[] { "CON", "PRN", "AUX", "NUL" }
            .Concat(Enumerable.Range(1, 9).SelectMany(i => new[] { $"COM{i}", $"LPT{i}" })),
        StringComparer.OrdinalIgnoreCase);

    /// <summary>Makes a phone file name valid on Windows.</summary>
    public static string Sanitize(string name)
    {
        var cleaned = new string(name.Select(c => c < ' ' || Invalid.Contains(c) ? '_' : c).ToArray()).TrimEnd('.', ' ');
        if (cleaned.Length == 0) return "screenshot";
        var stem = cleaned.Split('.')[0];
        if (Reserved.Contains(stem)) cleaned = "_" + cleaned;
        if (cleaned.Length <= 180) return cleaned;
        var extension = Path.GetExtension(cleaned);
        return cleaned[..(180 - extension.Length)] + extension;
    }

    /// <summary>"name.png", "name (1).png", "name (2).png", and so on.</summary>
    public static string Candidate(string name, int attempt) =>
        attempt == 0 ? name : $"{Path.GetFileNameWithoutExtension(name)} ({attempt}){Path.GetExtension(name)}";
}
