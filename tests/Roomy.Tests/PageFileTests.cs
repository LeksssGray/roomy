using Roomy.Core;

namespace Roomy.Tests;

public sealed class PageFileTests
{
    [Fact]
    public void RecommendationLeavesRoomForCompleteDumpsAndDoesNotExceedDiskCapacity()
    {
        Assert.Equal((0u, 0u), PageFile.Recommend(16384, 12000, 16641, 16000));
        Assert.Equal((16896u, 16896u), PageFile.Recommend(16384, 12000, 16641, 20000));
        Assert.Equal((2048u, 3000u), PageFile.Recommend(16384, 12000, 0, 3000));
    }

    [Fact]
    public void RecommendationAccountsForThePeakSinceBoot()
    {
        Assert.Equal((13824u, 19712u), PageFile.Recommend(16384, 24000, 0, 30000));
    }
}
