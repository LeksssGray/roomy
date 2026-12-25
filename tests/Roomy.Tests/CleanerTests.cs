using Roomy.Core;

namespace Roomy.Tests;

/// <summary>
/// Every step honors the cancellation token before it starts on an item, and before the one
/// uninterruptible Windows call (emptying the Recycle Bin). A run that is already cancelled
/// must throw before touching anything — checked here with plain temp files, never shell paths.
/// </summary>
public sealed class CleanerTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "RoomyTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void ACancelledRunThrowsBeforeTheFirstDelete()
    {
        var dir = Path.Combine(_root, "cache");
        Directory.CreateDirectory(dir);
        var one = Path.Combine(dir, "one.bin");
        var two = Path.Combine(dir, "two.bin");
        File.WriteAllBytes(one, new byte[1024]);
        File.WriteAllBytes(two, new byte[2048]);

        var category = new CleanupCategory { Id = "apps", Title = "Caches", Description = "", Glyph = "" };
        category.Items.Add(new CleanupItem { Name = "one", Paths = [one], Size = 1024 });
        category.Items.Add(new CleanupItem { Name = "two", Paths = [two], Size = 2048 });

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() => Cleaner.Run([new CleanJob(category, category.Items)], null, ct: cts.Token));
        Assert.True(File.Exists(one), "the first item must not be deleted by a cancelled run");
        Assert.True(File.Exists(two), "the second item must not be deleted by a cancelled run");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}

/// <summary>
/// The confirm dialog says "from your Downloads" by default. That stays true only while every
/// "your call" pick really is a Downloads item (installers, big downloads) - Leftovers lives in
/// AppData, so once it joins the mix the wording must switch to something that doesn't name a place.
/// </summary>
public sealed class ReviewWordingTests
{
    static CleanJob Job(string categoryId) =>
        new(new CleanupCategory { Id = categoryId, Title = categoryId, Description = "", Glyph = "", Safety = Safety.Review }, []);

    [Fact]
    public void DownloadsAndInstallersAloneKeepTheDownloadsWording()
    {
        Assert.True(Cleaner.ReviewIsDownloadsOnly([Job("downloads")]));
        Assert.True(Cleaner.ReviewIsDownloadsOnly([Job("installers")]));
        Assert.True(Cleaner.ReviewIsDownloadsOnly([Job("downloads"), Job("installers")]));
    }

    [Fact]
    public void LeftoversInTheMixDropsTheDownloadsWording()
    {
        Assert.False(Cleaner.ReviewIsDownloadsOnly([Job("leftovers")]));
        Assert.False(Cleaner.ReviewIsDownloadsOnly([Job("downloads"), Job("leftovers")]));
    }

    [Fact]
    public void NoReviewJobsCountsAsDownloadsOnly()
    {
        // Vacuously true; MainVM only asks this question when review.Count > 0, so it never shows.
        Assert.True(Cleaner.ReviewIsDownloadsOnly([]));
    }
}

/// <summary>
/// Cleaner.Run reports Freed / Skipped / Files, and the Done screen turns Skipped into the
/// "in use, skipped" note. These pin the accounting against plain temp files: a file held open
/// with no sharing must stay on disk and its bytes must land in Skipped, not Freed, while
/// everything else around it is cleaned normally.
/// </summary>
public sealed class CleanerAccountingTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "RoomyTests", Guid.NewGuid().ToString("N"));

    /// <summary>Cleaner.Run calls Report synchronously, so a plain list sees the real sequence.</summary>
    sealed class CollectingProgress : IProgress<(double Fraction, string Step)>
    {
        public List<(double Fraction, string Step)> Seen = [];
        public void Report((double Fraction, string Step) value) => Seen.Add(value);
    }

    [Fact]
    public void BytesSkippedAreCountedWhenAFileIsInUse()
    {
        if (!OperatingSystem.IsWindows()) return;

        var dir = Path.Combine(_root, "cache");
        Directory.CreateDirectory(dir);
        var locked = Path.Combine(dir, "locked.bin");
        var gone = Path.Combine(dir, "gone.bin");
        File.WriteAllBytes(locked, new byte[4096]);
        File.WriteAllBytes(gone, new byte[1024]);

        var category = new CleanupCategory { Id = "apps", Title = "Caches", Description = "", Glyph = "" };
        category.Items.Add(new CleanupItem { Name = "locked", Paths = [locked], Size = 4096 });
        category.Items.Add(new CleanupItem { Name = "gone", Paths = [gone], Size = 1024 });

        var progress = new CollectingProgress();
        using var held = File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None);
        var r = Cleaner.Run([new CleanJob(category, category.Items)], progress);

        Assert.Equal((1024L, 4096L, 1), (r.Freed, r.Skipped, r.Files));
        Assert.True(File.Exists(locked), "a file held open must survive the cleanup");
        Assert.False(File.Exists(gone));
        Assert.All(progress.Seen, p => Assert.True(p.Fraction is >= 0 and <= 1));
        Assert.Equal(1, progress.Seen.Last().Fraction); // the run always ends at 100%
    }

    [Fact]
    public void WholeLeftoverFoldersGoAwayWithTheirContents()
    {
        if (!OperatingSystem.IsWindows()) return;

        var dir = Path.Combine(_root, "OldApp");
        Directory.CreateDirectory(Path.Combine(dir, "data"));
        var file = Path.Combine(dir, "data", "old.dat");
        File.WriteAllBytes(file, new byte[2048]);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow - TimeSpan.FromDays(200));

        var category = new CleanupCategory { Id = "leftovers", Title = "Leftovers", Description = "", Glyph = "", Safety = Safety.Review };
        category.Items.Add(new CleanupItem { Name = "OldApp", Paths = [dir], Size = 2048, WholeFolder = true });

        var r = Cleaner.Run([new CleanJob(category, category.Items)], null);

        Assert.Equal((2048L, 0L, 1), (r.Freed, r.Skipped, r.Files));
        Assert.False(Directory.Exists(dir), "the leftover folder itself goes away once it is empty");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
