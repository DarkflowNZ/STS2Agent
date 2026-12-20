using System.Collections.Generic;

namespace STS2AIAgent.Ui;

/// <summary>What a rich log has to do to go from what it shows to what it should show.</summary>
internal enum RichLogChange
{
    /// <summary>Same entries: touch nothing, so the reader's scroll and selection survive.</summary>
    None,

    /// <summary>The old entries are a prefix of the new ones: append only the new tail.</summary>
    Append,

    /// <summary>Anything else: clear and redraw.</summary>
    Replace
}

/// <summary>
/// Decides how a rich log moves from one list of BBCode entries to the next.
/// </summary>
/// <remarks>
/// The logs used to be cleared and redrawn on every refresh and every 800 ms tick, which threw away
/// the reader's scroll position and text selection several times a second: scrolling up to read an
/// earlier turn was pulled straight back to the bottom. Comparing entry lists instead of whole strings
/// keeps every append on an entry boundary, so the appended tail is always balanced BBCode.
///
/// Godot-free, so the executable test project can pin the three outcomes.
/// </remarks>
internal static class RichLogDiff
{
    public static RichLogChange Plan(IReadOnlyList<string> shown, IReadOnlyList<string> next)
    {
        if (next.Count < shown.Count)
        {
            return RichLogChange.Replace;
        }

        for (var index = 0; index < shown.Count; index++)
        {
            if (!string.Equals(shown[index], next[index], StringComparison.Ordinal))
            {
                return RichLogChange.Replace;
            }
        }

        return next.Count == shown.Count ? RichLogChange.None : RichLogChange.Append;
    }

    /// <summary>
    /// True when the list kept the exact same length and prefix and only the final entry changed
    /// (for example a streaming <c>LiveThought</c> bubble growing in place).
    /// </summary>
    public static bool IsTailOnlyChange(IReadOnlyList<string> shown, IReadOnlyList<string> next)
    {
        if (shown.Count == 0 || shown.Count != next.Count)
        {
            return false;
        }

        for (var index = 0; index < shown.Count - 1; index++)
        {
            if (!string.Equals(shown[index], next[index], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return !string.Equals(shown[^1], next[^1], StringComparison.Ordinal);
    }

    /// <summary>
    /// Computes the scroll-bar value to restore after a log update. When a reader is parked at the
    /// anchored edge, follow that edge. When a reader has scrolled away from a top-anchored
    /// (newest-first) log, shift by the growth delta so they stay on the same entry as new items
    /// are prepended at index 0.
    /// </summary>
    public static double ComputeScrollOffset(
        double oldOffset,
        double oldMax,
        double newMax,
        bool anchorTop,
        bool atEdge)
    {
        var safeMax = Math.Max(0, newMax);
        if (atEdge)
        {
            return anchorTop ? 0 : safeMax;
        }

        if (anchorTop)
        {
            var delta = newMax - oldMax;
            return Math.Clamp(oldOffset + (delta > 0 ? delta : 0), 0, safeMax);
        }

        return Math.Clamp(oldOffset, 0, safeMax);
    }
}
