using Xunit;

namespace StashUtility.Tests;

public sealed class SlotCandidateTests
{
    [Fact]
    public void RevalidatesLearnedOffsetsAndNeverDisplaysAnOldItem()
    {
        int offset = 24;
        var name = "first";
        var cache = new SlotCandidateCache<string>((_, n) => n == offset ? name : null, 8, 8);
        cache.BeginFrame(8, 48);
        Assert.Equal("first", cache.Resolve(1, 10));
        name = "replacement";
        Assert.Equal("replacement", cache.Resolve(1, 11));
        Assert.Equal(1, cache.Hits);
        offset = 32;
        cache.BeginFrame(8, 48);
        Assert.Equal("replacement", cache.Resolve(1, 10));
        offset = 0;
        cache.BeginFrame(8, 48);
        Assert.Null(cache.Resolve(1, 10));
    }

    [Fact]
    public void EmptySlotsCannotStarveLaterLayoutsOrExceedTheSharedBudget()
    {
        var cache = new SlotCandidateCache<string>((slot, n) => slot == 5 && n == 32 ? "tablet" : null, 8, 2);
        string result = null;
        for (int frame = 0; frame < 20 && result == null; frame++)
        {
            cache.BeginFrame(8, 40);
            for (int slot = 1; slot < 5; slot++) Assert.Null(cache.Resolve(1, slot));
            result = cache.Resolve(2, 5);
            Assert.InRange(cache.FallbackReads, 0, 2);
        }
        Assert.Equal("tablet", result);
        cache.BeginFrame(8, 24);
        Assert.Null(cache.Resolve(2, 5));
    }
}
