namespace AgentBridge.App.Core;

// Brings the rows on screen to the rows wanted by changing only what differs (#1635). Replacing the whole
// list collapses the History pane above the conversation for a frame, and the scroller clamps to the top.
public static class HistoryRowSync
{
    // True when the rows on screen changed.
    public static bool Apply(IList<HistoryRow> shown, IReadOnlyList<HistoryRow> wanted)
    {
        var head = 0;
        while (head < shown.Count && head < wanted.Count && Same(shown[head], wanted[head])) { head++; }
        var tail = 0;
        while (tail < shown.Count - head && tail < wanted.Count - head
            && Same(shown[shown.Count - 1 - tail], wanted[wanted.Count - 1 - tail])) { tail++; }

        var drop = shown.Count - head - tail;
        var add = wanted.Count - head - tail;
        for (var i = 0; i < Math.Min(drop, add); i++) { shown[head + i] = wanted[head + i]; }
        for (var i = add; i < drop; i++) { shown.RemoveAt(head + add); }
        for (var i = drop; i < add; i++) { shown.Insert(head + i, wanted[head + i]); }
        return drop > 0 || add > 0;
    }

    // Blocks are compared by what they say: each draw builds new block objects for the same turn. The times
    // are compared by instant, so a time the history supplies later replaces the row (#4581).
    static bool Same(HistoryRow a, HistoryRow b)
    {
        if (a.Id != b.Id || !ReferenceEquals(a.Disclosure, b.Disclosure) || !ReferenceEquals(a.Gap, b.Gap) || a.Prompt != b.Prompt || a.Note != b.Note || a.Times?.Prompt?.At != b.Times?.Prompt?.At || a.Times?.Reply?.At != b.Times?.Reply?.At || a.Blocks.Count != b.Blocks.Count || a.Items.Count != b.Items.Count) { return false; }
        for (var i = 0; i < a.Blocks.Count; i++)
        {
            if (a.Blocks[i].Text != b.Blocks[i].Text) { return false; }
        }
        for (var i = 0; i < a.Items.Count; i++)
        {
            if (!ReferenceEquals(a.Items[i].Question, b.Items[i].Question) || a.Items[i].Response?.Text != b.Items[i].Response?.Text) { return false; }
        }
        return true;
    }
}
