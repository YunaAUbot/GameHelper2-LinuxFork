using System.Numerics;
using Xunit;

namespace LootValue.Tests;

public sealed class StashScrollTests
{
    [Fact]
    public void OrdinaryPanelWithHiddenContentDoesNotDeferTheEntireStashScan()
    {
        int reads = 0;
        var status = ScrollContainerGeometry.Probe(address =>
        {
            reads++;
            Assert.Equal((nint)2, address); // Only the proposed track needs reading.
            return new ScrollRect(Vector2.Zero, new Vector2(600, 800));
        }, 1, 2, 3, out _);
        Assert.Equal(ScrollProbeStatus.NotApplicable, status);
        Assert.Equal(1, reads);
    }

    [Fact]
    public void UnrelatedThumbIsRejectedBeforeReadingHiddenContents()
    {
        var status = ScrollContainerGeometry.Probe(address => address switch
        {
            2 => new ScrollRect(new(100, 10), new(12, 200)),
            3 => new ScrollRect(new(100, 10), new(300, 100)),
            _ => throw new Exception("An unrelated UI group must not probe its hidden content"),
        }, 1, 2, 3, out _);
        Assert.Equal(ScrollProbeStatus.NotApplicable, status);
    }

    [Fact]
    public void ActualScrollContainerPreservesOffsetAndClipping()
    {
        var status = ScrollContainerGeometry.Probe(address => address switch
        {
            1 => new ScrollRect(new(0, 10), new(100, 600)),
            2 => new ScrollRect(new(100, 10), new(12, 200)),
            3 => new ScrollRect(new(100, 85), new(10, 50)),
            _ => null,
        }, 1, 2, 3, out var geometry);
        Assert.Equal(ScrollProbeStatus.Succeeded, status);
        Assert.Equal(200f, geometry.OffsetY);
        Assert.Equal(10f, geometry.ClipTop);
        Assert.Equal(210f, geometry.ClipBottom);
    }

    [Fact]
    public void ConfirmedScrollbarWithUnreadableContentsRemainsUnavailable()
    {
        var status = ScrollContainerGeometry.Probe(address => address switch
        {
            2 => new ScrollRect(new(100, 10), new(12, 200)),
            3 => new ScrollRect(new(100, 85), new(10, 50)),
            _ => null,
        }, 1, 2, 3, out _);
        Assert.Equal(ScrollProbeStatus.Unavailable, status);
    }

    [Fact]
    public void StashTraversalStillPublishesSlotsPastUnrelatedUiGroups()
    {
        var scan = new IncrementalPanelScan<int, int, int, int>(node =>
        {
            if (node == 0)
            {
                var status = ScrollContainerGeometry.Probe(_ => new ScrollRect(Vector2.Zero, new(600, 800)), 1, 2, 3, out _);
                return status == ScrollProbeStatus.Unavailable
                    ? PanelTraversalStep<int, int>.Deferred()
                    : new PanelTraversalStep<int, int>(new[] { 1, 2 });
            }
            return new PanelTraversalStep<int, int>(Array.Empty<int>(), node);
        }, value => PanelCandidateResult<int>.Accepted(value), _ => true,
        value => PanelCandidateResult<int>.Accepted(value), value => value, 5000);
        scan.Restart(1, 0);
        for (int frame = 0; frame < 10 && !scan.IsComplete; frame++)
        {
            var budget = new PanelScanBudget(1, 1, 1, 1);
            scan.Advance(ref budget);
        }
        Assert.True(scan.IsComplete);
        Assert.True(scan.LastRunSucceeded);
        Assert.Equal(new[] { 1, 2 }, scan.Snapshot);
    }

    [Fact]
    public void RepricingMidScanDiscardsPartialOldPricesAndReusesCandidates()
    {
        int traversed = 0, rate = 1;
        var scan = new IncrementalPanelScan<int, int, int, int>(node =>
        {
            traversed++;
            return node == 0 ? new(new[] { 1, 2 }) : new(Array.Empty<int>(), node);
        }, value => PanelCandidateResult<int>.Accepted(value), _ => true,
        value => PanelCandidateResult<int>.Accepted(value * rate), value => value, 20);
        scan.Restart(1, 0);
        var budget = new PanelScanBudget(3, 2, 2, 1);
        scan.Advance(ref budget);
        Assert.False(scan.IsComplete);
        rate = 5;
        scan.RestartPricing();
        budget = new PanelScanBudget(0, 2, 2, 2);
        scan.Advance(ref budget);
        Assert.Equal(new[] { 5, 10 }, scan.Snapshot);
        Assert.Equal(3, traversed);
        rate = 7;
        scan.RestartPricing();
        Assert.Empty(scan.Snapshot);
        budget = new PanelScanBudget(0, 2, 2, 2);
        scan.Advance(ref budget);
        Assert.Equal(new[] { 7, 14 }, scan.Snapshot);
    }

    [Theory]
    [InlineData(79)]
    [InlineData(80)]
    [InlineData(75)]
    public void RitualGridFollowsTheFavourWindowWhenPanelsMove(int index)
    {
        var policy = new RitualRewardGridPathPolicy();
        var panels = Enumerable.Repeat<nint>(1, 136).ToArray();
        panels[index] = 100;
        int reads = 0;
        bool ReadPanel(nint address, out nint grid)
        {
            reads++;
            grid = address == 100 ? 200 : 300;
            return address == 100
                ? RitualRewardGridPathPolicy.MatchesFrame(1384.895f, 1272.1932f)
                : RitualRewardGridPathPolicy.MatchesFrame(500, 824);
        }
        static bool ReadSlots(nint address, out nint[] slots)
        {
            slots = [address + 1];
            return true;
        }

        nint Find()
        {
            for (int frame = 0; frame < panels.Length; frame++)
            {
                reads = 0;
                var grid = policy.Resolve(panels, 0, ReadPanel, ReadSlots, _ => true);
                Assert.InRange(reads, 1, 4);
                if (grid != 0) return grid;
            }
            return 0;
        }

        Assert.Equal(200, Find());
        Assert.Equal(200, Find());
        Assert.Equal(1, reads);
        panels[index] = 1;
        panels[23] = 100;
        Assert.Equal(200, Find());
    }

    [Fact]
    public void RitualGridRequiresVisiblePanelAndLiveItemsBeforeReusingTheGrid()
    {
        var policy = new RitualRewardGridPathPolicy();
        nint[] panels = [100];
        bool panelVisible = true, gridVisible = true;
        bool ReadPanel(nint address, out nint result)
        {
            result = panelVisible ? 200 : 0;
            return address == 100;
        }
        bool ReadSlots(nint address, out nint[] result)
        {
            result = [0, 3, 4];
            return address == 200 && gridVisible;
        }

        Assert.Equal(0, policy.Resolve(panels, 0, ReadPanel, ReadSlots, _ => false));
        var grid = policy.Resolve(panels, 0, ReadPanel, ReadSlots, slot => slot == 4);
        Assert.Equal(200, grid);
        Assert.Equal(grid, policy.Resolve(panels, grid, ReadPanel, ReadSlots, _ => throw new Exception("Revalidated a known grid")));
        gridVisible = false;
        Assert.Equal(0, policy.Resolve(panels, grid, ReadPanel, ReadSlots, _ => true));
        gridVisible = true;
        panelVisible = false;
        Assert.Equal(0, policy.Resolve(panels, grid, ReadPanel, ReadSlots, _ => true));
    }

    [Fact]
    public void UniqueThresholdDoesNotHideOrdinaryItemsBelowItsOwnFloor()
    {
        Assert.Equal(0f, LootValuePricingPolicy.MinimumValueEx(true, 1.09f, 0f));
        Assert.Equal(1.09f, LootValuePricingPolicy.MinimumValueEx(false, 1.09f, 2f));
    }
}
