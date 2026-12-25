using Roomy.Core;

namespace Roomy.Tests;

public sealed class UpdateCheckTests
{
    [Theory]
    [InlineData("v0.1.9", "0.1.9")]
    [InlineData("ru-0.5.0", "0.5.0")]
    [InlineData("0.2.0", "0.2.0")]
    [InlineData(" V1.0 ", "1.0.0")]
    public void ParsesReleaseTags(string tag, string expected) =>
        Assert.Equal(Version.Parse(expected), UpdateCheck.ParseTag(tag));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("v0.1.9-beta")]
    [InlineData("linux-v0.5.0")]
    public void IgnoresTagsThatAreNotVersions(string? tag) => Assert.Null(UpdateCheck.ParseTag(tag));

    [Fact]
    public void OnlyAStrictlyNewerReleaseCounts()
    {
        // The app's assembly version has four parts (0.1.8.0); tags have three.
        var current = new Version(0, 1, 8, 0);
        Assert.True(UpdateCheck.IsNewer(new Version(0, 1, 9), current));
        Assert.True(UpdateCheck.IsNewer(new Version(0, 2, 0), current));
        Assert.False(UpdateCheck.IsNewer(new Version(0, 1, 8), current));
        Assert.False(UpdateCheck.IsNewer(new Version(0, 1, 7), current));
    }
}

public sealed class LifetimeStatsTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "RoomyTests", Guid.NewGuid().ToString("N"));
    string FilePath => Path.Combine(_dir, "stats.json");

    [Fact]
    public void StartsAtZeroAndAddsUp()
    {
        var stats = new LifetimeStats(FilePath);
        Assert.Equal(0, stats.Freed);
        Assert.Equal(1000, stats.Add(1000));
        Assert.Equal(1500, new LifetimeStats(FilePath).Add(500));
        Assert.Equal(1500, new LifetimeStats(FilePath).Freed);
    }

    [Fact]
    public void IgnoresNegativeAmountsAndABrokenFile()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, "not json");
        var stats = new LifetimeStats(FilePath);
        Assert.Equal(0, stats.Freed);
        Assert.Equal(0, stats.Add(-50));
        Assert.Equal(200, stats.Add(200));
    }

    [Fact]
    public async Task SimultaneousCleanupsPreserveBothTotals()
    {
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => new LifetimeStats(FilePath).Add(100))));
        Assert.Equal(800, new LifetimeStats(FilePath).Freed);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }
}
