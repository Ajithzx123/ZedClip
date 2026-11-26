using ZedPhoneShot.Core.Adb;

namespace ZedPhoneShot.Core.Screenshots;

/// <param name="Baseline">Files that already existed, to be recorded as handled without downloading.</param>
/// <param name="Ready">New files that have finished being written, oldest first.</param>
public sealed record Detection(IReadOnlyList<RemoteFile> Baseline, IReadOnlyList<RemoteFile> Ready);

/// <summary>
/// Decides which files are new. One instance per device for one run of the app. Each folder is baselined
/// the first time it is seen completely; afterwards every unhandled file in it is new, including files
/// created while the phone was disconnected. Phone and PC clocks are never compared.
/// </summary>
/// <param name="downloadExisting">Treat the files found by the baseline as new.</param>
public sealed class ScreenshotDetector(bool downloadExisting)
{
    private readonly HashSet<string> _baselined = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long Size, long Modified)> _candidates = new(StringComparer.Ordinal);

    public Detection Observe(IReadOnlyList<FolderListing> listings, Func<RemoteFile, bool> isHandled)
    {
        var baseline = new List<RemoteFile>();
        var ready = new List<RemoteFile>();

        foreach (var listing in listings)
        {
            var files = listing.Files.Where(ScreenshotRules.IsScreenshot).ToList();

            if (!_baselined.Contains(listing.Folder))
            {
                // A partial first listing would make the unlisted files look new later.
                if (!listing.Complete) continue;
                _baselined.Add(listing.Folder);
                if (!downloadExisting)
                {
                    baseline.AddRange(files.Where(f => !isHandled(f)));
                    continue;
                }
            }

            foreach (var file in files)
            {
                if (isHandled(file))
                {
                    _candidates.Remove(file.Path);
                    continue;
                }

                // Complete when non-empty and unchanged across two consecutive polls.
                var stamp = (file.Size, file.ModifiedUnixSeconds);
                if (file.Size > 0 && _candidates.TryGetValue(file.Path, out var previous) && previous == stamp)
                    ready.Add(file);
                _candidates[file.Path] = stamp;
            }

            if (listing.Complete)
            {
                var present = files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
                var prefix = listing.Folder + "/";
                foreach (var gone in _candidates.Keys
                             .Where(p => p.StartsWith(prefix, StringComparison.Ordinal) &&
                                         p.IndexOf('/', prefix.Length) < 0 && !present.Contains(p))
                             .ToList())
                    _candidates.Remove(gone);
            }
        }

        return new(baseline, ready.OrderBy(f => f.ModifiedUnixSeconds).ThenBy(f => f.Path, StringComparer.Ordinal).ToList());
    }

    /// <summary>Forgets half-observed files, so stability is judged only across consecutive polls.</summary>
    public void ResetCandidates() => _candidates.Clear();
}
