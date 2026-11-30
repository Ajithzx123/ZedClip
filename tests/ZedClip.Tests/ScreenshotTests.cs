using Microsoft.Extensions.Logging.Abstractions;
using ZedClip.Core.Adb;
using ZedClip.Core.Configuration;
using ZedClip.Core.Connection;
using ZedClip.Core.Screenshots;
using ZedClip.Tests.Fakes;

namespace ZedClip.Tests;

public class ScreenshotTests
{
    private const string Folder = "/sdcard/Pictures/Screenshots";

    private static RemoteFile File_(string name, long size = 10, long modified = 100) => new($"{Folder}/{name}", size, modified);
    private static FolderListing[] Listing(params RemoteFile[] files) => [new(Folder, true, true, files)];

    [Theory]
    [InlineData("a.jpg", true)]
    [InlineData("a.JPEG", true)]
    [InlineData("a.PnG", true)]
    [InlineData("a.gif", false)]
    [InlineData("a.mp4", false)]
    [InlineData(".pending-123-a.jpg", false)]
    [InlineData(".trashed-123-a.png", false)]
    [InlineData(".hidden.png", false)]
    public void Only_visible_images_count(string name, bool expected) =>
        Assert.Equal(expected, ScreenshotRules.IsScreenshot(File_(name)));

    [Fact]
    public void Existing_files_are_baselined_and_new_ones_wait_until_stable()
    {
        var detector = new ScreenshotDetector(downloadExisting: false);
        var handled = new HashSet<RemoteFile>();

        var first = detector.Observe(Listing(File_("old.png")), handled.Contains);
        Assert.Single(first.Baseline);
        Assert.Empty(first.Ready);
        handled.UnionWith(first.Baseline);

        var old = File_("old.png");
        Assert.Empty(detector.Observe(Listing(old, File_("new.png", 0)), handled.Contains).Ready);
        Assert.Empty(detector.Observe(Listing(old, File_("new.png", 0)), handled.Contains).Ready);
        Assert.Empty(detector.Observe(Listing(old, File_("new.png", 5)), handled.Contains).Ready);
        Assert.Empty(detector.Observe(Listing(old, File_("new.png", 9)), handled.Contains).Ready);
        Assert.Equal(File_("new.png", 9), Assert.Single(detector.Observe(Listing(old, File_("new.png", 9)), handled.Contains).Ready));
    }

    [Fact]
    public void Pending_file_is_picked_up_only_under_its_final_name()
    {
        var detector = new ScreenshotDetector(false);
        detector.Observe(Listing(), _ => false);
        var pending = Listing(File_(".pending-1-shot.png"));
        detector.Observe(pending, _ => false);
        Assert.Empty(detector.Observe(pending, _ => false).Ready);
        detector.Observe(Listing(File_("shot.png")), _ => false);
        Assert.Single(detector.Observe(Listing(File_("shot.png")), _ => false).Ready);
    }

    [Fact]
    public void Incomplete_listing_never_forms_a_baseline()
    {
        var detector = new ScreenshotDetector(false);
        var partial = new FolderListing[] { new(Folder, true, false, [File_("a.png")]) };
        Assert.Empty(detector.Observe(partial, _ => false).Baseline);
        Assert.Equal(2, detector.Observe(Listing(File_("a.png"), File_("b.png")), _ => false).Baseline.Count);
    }

    [Fact]
    public void A_folder_created_after_the_baseline_contains_new_files()
    {
        var detector = new ScreenshotDetector(false);
        detector.Observe([new(Folder, false, true, [])], _ => false);
        detector.Observe(Listing(File_("first.png")), _ => false);
        Assert.Single(detector.Observe(Listing(File_("first.png")), _ => false).Ready);
    }

    [Fact]
    public void Download_existing_treats_the_first_listing_as_new()
    {
        var detector = new ScreenshotDetector(true);
        Assert.Empty(detector.Observe(Listing(File_("a.png")), _ => false).Baseline);
        Assert.Single(detector.Observe(Listing(File_("a.png")), _ => false).Ready);
    }

    [Fact]
    public void Reset_candidates_requires_two_new_consecutive_polls()
    {
        var detector = new ScreenshotDetector(false);
        detector.Observe(Listing(), _ => false);
        detector.Observe(Listing(File_("a.png")), _ => false);
        detector.ResetCandidates();
        Assert.Empty(detector.Observe(Listing(File_("a.png")), _ => false).Ready);
        Assert.Single(detector.Observe(Listing(File_("a.png")), _ => false).Ready);
    }

    [Fact]
    public async Task Download_never_overwrites_and_leaves_no_temp_file()
    {
        using var folder = new TempFolder();
        var adb = new FakeAdb { OnPull = _ => [1, 2, 3] };
        var downloader = new ScreenshotDownloader(adb, new DiskFileStore());
        var file = File_("shot.png", 3);

        var first = await downloader.DownloadAsync("s", file, folder.Path, default);
        var second = await downloader.DownloadAsync("s", file, folder.Path, default);
        var third = await downloader.DownloadAsync("s", file, folder.Path, default);

        Assert.Equal(["shot (1).png", "shot (2).png", "shot.png"],
            Directory.GetFiles(folder.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal("shot.png", Path.GetFileName(first));
        Assert.Equal("shot (1).png", Path.GetFileName(second));
        Assert.Equal("shot (2).png", Path.GetFileName(third));
    }

    [Fact]
    public async Task Size_mismatch_is_rejected_and_cleaned_up()
    {
        using var folder = new TempFolder();
        var downloader = new ScreenshotDownloader(new FakeAdb { OnPull = _ => [1] }, new DiskFileStore());
        await Assert.ThrowsAsync<IOException>(() => downloader.DownloadAsync("s", File_("a.png", 3), folder.Path, default));
        Assert.Empty(Directory.GetFileSystemEntries(folder.Path));
    }

    [Theory]
    [InlineData("a:b?.png", "a_b_.png")]
    [InlineData("CON.png", "_CON.png")]
    [InlineData("name. ", "name")]
    public void Names_are_made_valid_for_windows(string input, string expected) =>
        Assert.Equal(expected, LocalFileNaming.Sanitize(input));

    [Fact]
    public void Tracker_persists_and_prunes_only_files_gone_from_the_phone()
    {
        var time = new ManualTime();
        var store = new MemoryProcessedStore();
        var tracker = new ProcessedFileTracker(store, time);
        var files = Enumerable.Range(0, 6).Select(i => File_($"{i}.png", 10, i)).ToList();
        foreach (var file in files)
        {
            tracker.Add("dev", file);
            time.Advance(1);
        }

        // The two oldest are still on the phone, so the next oldest are removed instead.
        tracker.Prune("dev", [files[0], files[1]], keep: 4);
        Assert.Equal(4, tracker.Count("dev"));
        Assert.True(tracker.Contains("dev", files[0]));
        Assert.True(tracker.Contains("dev", files[1]));
        Assert.False(tracker.Contains("dev", files[2]));
        Assert.False(tracker.Contains("dev", files[3]));

        tracker.Prune("dev", files, keep: 1);
        Assert.Equal(4, tracker.Count("dev"));

        tracker.Save();
        var reloaded = new ProcessedFileTracker(store, time);
        Assert.True(reloaded.Contains("dev", files[5]));
        Assert.False(reloaded.Contains("other", files[5]));
        Assert.False(reloaded.Contains("dev", files[5] with { Size = 11 }));
    }

    [Fact]
    public async Task No_file_is_pulled_twice_even_after_a_restart()
    {
        using var folder = new TempFolder();
        var phone = new List<RemoteFile> { File_("old.png", 3) };
        var adb = new FakeAdb { OnPull = _ => [1, 2, 3], OnList = _ => Listing([.. phone]) };
        var store = new MemoryProcessedStore();
        var time = new ManualTime();
        var settings = new FakeSettings(new AppSettings { PhoneFolders = [Folder] });

        ScreenshotSyncService Create() => new(
            new DeviceConnectionManager(adb, new FakeLocator(), new IdleTracker(), settings, new FakeDiagnostics(), new FakePortFinder(), time,
                NullLogger<DeviceConnectionManager>.Instance),
            adb, new ScreenshotDownloader(adb, new DiskFileStore()), new ProcessedFileTracker(store, time), settings,
            new FixedSaveLocation(folder.Path), time, NullLogger<ScreenshotSyncService>.Instance);

        var service = Create();
        var arrived = new List<SavedScreenshot>();
        service.Arrived += (saved, _) => { arrived.AddRange(saved); return Task.CompletedTask; };

        await service.PollOnceAsync("s", "dev", default);
        phone.Add(File_("new.png", 3, 200));
        for (var i = 0; i < 4; i++) await service.PollOnceAsync("s", "dev", default);
        Assert.Equal(1, adb.Pulls);
        Assert.Equal("new.png", Path.GetFileName(Assert.Single(arrived).LocalPath));

        var restarted = Create();
        for (var i = 0; i < 4; i++) await restarted.PollOnceAsync("s", "dev", default);
        Assert.Equal(1, adb.Pulls);
    }

    [Fact]
    public async Task The_sync_button_fetches_the_newest_screenshot_once()
    {
        using var folder = new TempFolder();
        var phone = new List<RemoteFile> { File_("older.png", 3, 100), File_("newest.png", 3, 300), File_(".pending-x.png", 3, 900) };
        var adb = new FakeAdb { OnPull = _ => [1, 2, 3], OnList = _ => Listing([.. phone]) };
        var time = new ManualTime();
        var settings = new FakeSettings(new AppSettings { PhoneFolders = [Folder] });
        var manager = new DeviceConnectionManager(adb, new FakeLocator(), new IdleTracker(), settings, new FakeDiagnostics(),
            new FakePortFinder(), time, NullLogger<DeviceConnectionManager>.Instance);
        var service = new ScreenshotSyncService(manager, adb, new ScreenshotDownloader(adb, new DiskFileStore()),
            new ProcessedFileTracker(new MemoryProcessedStore(), time), settings, new FixedSaveLocation(folder.Path), time,
            NullLogger<ScreenshotSyncService>.Instance);

        Assert.Equal(LatestOutcome.NotConnected, (await service.GetLatestFromPhoneAsync(default)).Outcome);

        adb.AddDevice("USB1", "dev");
        await manager.TickAsync(default);
        // Already there when monitoring started, so polling ignores it; asking for it still works.
        await service.PollOnceAsync("USB1", "dev", default);
        Assert.Equal(0, adb.Pulls);

        var first = await service.GetLatestFromPhoneAsync(default);
        var second = await service.GetLatestFromPhoneAsync(default);

        Assert.Equal(LatestOutcome.Ready, first.Outcome);
        Assert.Equal("newest.png", Path.GetFileName(first.LocalPath));
        Assert.Equal(first.LocalPath, second.LocalPath);
        Assert.Equal(1, adb.Pulls);
        Assert.Single(Directory.GetFiles(folder.Path));

        phone.Clear();
        Assert.Equal(LatestOutcome.NothingFound, (await service.GetLatestFromPhoneAsync(default)).Outcome);
    }
}
