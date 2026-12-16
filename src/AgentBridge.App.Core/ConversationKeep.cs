namespace AgentBridge.App.Core;

// Keeping the reading place when older history is drawn above it (#4243).
public static class ConversationKeep
{
    /// <summary>
    /// Where the view is for working out a prepend's correction: where an earlier correction is still taking it (<paramref name="pendingTarget"/>) when that is AHEAD of the view, else where it is now.
    /// Counting from the offset an animation has got to puts the new target below the one already in flight, the "only move forward" test then does nothing, and that prepend's height is lost for good.
    /// A pending target behind the view is not a place the view is going to keep, and one that is not a finite number is not a place at all: both leave the offset (as it was).
    /// </summary>
    public static double PrependBaseline(double? pendingTarget, double offset) => pendingTarget is { } p && double.IsFinite(p) && p > offset ? p : offset;

    /// <summary>
    /// Where a view following the end lands when a new reply arrives whole (owner, Dec 16, #1756): following took it to the END of the reply, so a reply taller than the view was shown from
    /// somewhere inside it and its start had to be scrolled back to. A reply that does not fit, from its first block (drawn at <paramref name="top"/> in the viewport) to the end of the
    /// conversation, is shown from its start: the offset that puts that block at the top edge. Null when it fits: the end is followed as before, the whole reply in view.
    /// </summary>
    public static double? ArrivalStart(double offset, double top, double scrollable, double viewport)
    {
        var start = offset + top;
        var toEnd = scrollable + viewport - start;
        return double.IsFinite(start) && viewport > 0 && toEnd > viewport + 0.5 ? Math.Clamp(start, 0, Math.Max(0, scrollable)) : null;
    }
}
