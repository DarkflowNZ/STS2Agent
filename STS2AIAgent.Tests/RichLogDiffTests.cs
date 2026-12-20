using STS2AIAgent.Ui;

namespace STS2AIAgent.Tests;

internal static class RichLogDiffTests
{
    public static void IsTailOnlyChangeDetectsStreamingTailUpdates()
    {
        Assert.False(RichLogDiff.IsTailOnlyChange(Array.Empty<string>(), Array.Empty<string>()));
        Assert.False(RichLogDiff.IsTailOnlyChange(new[] { "a" }, new[] { "a" }));
        Assert.False(RichLogDiff.IsTailOnlyChange(new[] { "a" }, new[] { "a", "b" }));
        Assert.False(RichLogDiff.IsTailOnlyChange(new[] { "a", "b" }, new[] { "a" }));
        Assert.False(RichLogDiff.IsTailOnlyChange(new[] { "a", "b" }, new[] { "x", "b2" }));

        Assert.True(RichLogDiff.IsTailOnlyChange(new[] { "t1" }, new[] { "t1 more" }));
        Assert.True(RichLogDiff.IsTailOnlyChange(new[] { "a", "b", "think1" }, new[] { "a", "b", "think1+2" }));
    }

    public static void ComputeScrollOffsetPreservesTopAnchorOnPrepend()
    {
        // Parked at top edge stays at 0 even when new entries prepend.
        Assert.Equal(0d, RichLogDiff.ComputeScrollOffset(0, 600, 680, anchorTop: true, atEdge: true));

        // Scrolled away in a top-anchored log shifts by the growth delta so distance from bottom stays fixed.
        var shifted = RichLogDiff.ComputeScrollOffset(oldOffset: 200, oldMax: 600, newMax: 680, anchorTop: true, atEdge: false);
        Assert.Equal(280d, shifted);
        Assert.Equal(600d - 200d, 680d - shifted);

        // Shrink does not shift upward past 0 or past newMax.
        Assert.Equal(200d, RichLogDiff.ComputeScrollOffset(oldOffset: 200, oldMax: 600, newMax: 450, anchorTop: true, atEdge: false));
        Assert.Equal(150d, RichLogDiff.ComputeScrollOffset(oldOffset: 200, oldMax: 600, newMax: 150, anchorTop: true, atEdge: false));

        // Bottom-anchored log follows bottom when at edge and stays put when scrolled up.
        Assert.Equal(680d, RichLogDiff.ComputeScrollOffset(500, 600, 680, anchorTop: false, atEdge: true));
        Assert.Equal(200d, RichLogDiff.ComputeScrollOffset(200, 600, 680, anchorTop: false, atEdge: false));
        Assert.Equal(120d, RichLogDiff.ComputeScrollOffset(200, 600, 120, anchorTop: false, atEdge: false));
    }
}
