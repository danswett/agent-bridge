using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

// One stored turn as the conversation draws it (ui.md 6.4 History, H0): what started it, the main
// agent's response as blocks, and a meta line when the turn could not be read in full.
public sealed record HistoryRow(string Id, HistoryDisclosure? Disclosure, string? Prompt, IReadOnlyList<ConversationBlock> Blocks, string? Note, HistoryTimes? Times = null)
{
    public IReadOnlyList<HistoryItem> Items { get; init; } = [];
    // Where each time is drawn (ui.md 6.4 Time on messages): a prompt you didn't type has its time on
    // its label line, yours under it at the trailing edge; the reply's is above its text. Null draws nothing.
    public MessageStamp? PromptBeside => Disclosure is null ? null : Times?.Prompt;
    public MessageStamp? PromptUnder => Disclosure is null ? Times?.Prompt : null;
    public MessageStamp? Reply => Times?.Reply;
}

// A message's time as drawn, and its exact local time with seconds: what a tap, hover or focus
// reveals, and the accessible name (fixed, so a screen reader never hears it tick).
public sealed record MessageStamp(string Text, string Exact, DateTimeOffset At);

public sealed record HistoryTimes(MessageStamp? Prompt, MessageStamp? Reply);
// A prompt the person didn't type, collapsed as the live card's is (#1611): its origin line and one
// line of it, and Show prompt for the rest. Open or shut is its own, kept by the turn's id while
// the turn is drawn again.
public sealed class HistoryDisclosure(PromptOrigin origin) : Observable
{
    bool open;

    public PromptOrigin Origin { get; } = origin;
    public bool IsDriven => !Origin.Schedule && !Origin.Unverified;
    public bool HasBy => Origin.By is not null;
    public bool HasPreview => Origin.HasText && !open;

    public bool Open
    {
        get => open;
        set { if (open != value) { open = value; Raise(); Raise(nameof(ToggleName)); Raise(nameof(ToggleText)); Raise(nameof(HasPreview)); } }
    }

    public string ToggleName => Origin.DisclosureName(open);
    public string ToggleText => open ? "Hide prompt" : "Show prompt";
}

// What the pane draws from SessionHistory, read-only (#292 W2a): the stored turns oldest first, at
// most HistoryLimits.Kept of them, without the latest exchange the pane already draws from the live card.
public static class HistoryDraw
{
    public const string Empty = "No messages yet";
    public const string Loading = "Loading conversation…";
    public const string Failed = "Couldn't load earlier messages";
    public const string NoHistory = "Earlier messages aren't available from this machine";
    public const string Unreadable = "A turn here couldn't be read";
    public const string CutShort = "Cut short · see the machine";
    // A headless session's turn its keeper still runs (#8288 row 16), as the PWA says it.
    public const string Running = "Still running · more may follow";

    // The live turn is drawn by the card, not twice. Prompt matching is only for older hosts
    // without turn ids: repeated or budget-shortened prompts cannot identify a turn (#2144).
    public static IReadOnlyList<HistoryRow> Rows(IReadOnlyList<HistoryTurn> turns, string? livePrompt, IDictionary<string, HistoryDisclosure>? kept = null, MessageClock? clock = null,
        IDictionary<string, ClosedQuestion>? closed = null, string? activeQuestion = null, string? liveTurn = null, Func<string, string?>? machineNameOf = null)
    {
        clock ??= MessageClock.Local;
        if (!string.IsNullOrEmpty(liveTurn)) { turns = [.. turns.Where(t => t.Id != liveTurn || closed is not null && t.Parts.Any(IsClosed))]; }
        var count = turns.Count;
        bool IsClosed(HistoryPart part) => part.Kind == HistoryPartKind.Question && part.Question is { } q && q.Id != activeQuestion;
        // The current view still draws Blocks. A mixed-items view opts in with its disclosure cache.
        if (count > 0 && string.IsNullOrEmpty(liveTurn) && !string.IsNullOrWhiteSpace(livePrompt) && turns[^1].Prompt is { } last && DeliveryEnvelope.ForDisplay(last.Text).Trim() == livePrompt.Trim()
            && (closed is null || !turns[^1].Parts.Any(IsClosed))) { count--; }
        var from = Math.Max(0, count - HistoryLimits.Kept);
        var retained = closed is null ? new HashSet<string>() : turns.Skip(from).Take(count - from).Where(t => t.Unreadable != true)
            .SelectMany(t => t.Parts).Where(IsClosed).Select(p => p.Question!.Id).Reverse().Distinct().Take(ClosedQuestion.Kept).ToHashSet();
        if (closed is not null)
        {
            foreach (var id in closed.Keys.Where(id => !retained.Contains(id)).ToArray()) { closed.Remove(id); }
        }
        var rows = new List<HistoryRow>(count - from);
        var drawn = new HashSet<string>();
        for (var i = from; i < count; i++) { rows.Add(Row(turns[i], kept, clock, closed, retained, drawn, machineNameOf)); }
        return rows;
    }

    static HistoryRow Row(HistoryTurn turn, IDictionary<string, HistoryDisclosure>? kept, MessageClock clock,
        IDictionary<string, ClosedQuestion>? closed, HashSet<string> retained, HashSet<string> drawn, Func<string, string?>? machineNameOf)
    {
        if (turn.Unreadable == true) { return new(turn.Id, null, null, [], Unreadable); }
        var blocks = new List<ConversationBlock>();
        var items = new List<HistoryItem>();
        var cut = turn.Truncated == true || turn.Prompt?.Truncated == true;
        DateTimeOffset? replyAt = null;
        var endsAt = 0;
        var replied = false;
        foreach (var part in turn.Parts)
        {
            if (closed is not null && part.Kind == HistoryPartKind.Question && part.Question is { } q && retained.Contains(q.Id) && drawn.Add(q.Id))
            {
                if (!closed.TryGetValue(q.Id, out var record) || !QuestionViewModel.SaysTheSame(q, record.Question))
                {
                    record = record is null ? new ClosedQuestion(q) : record.WithQuestion(q);
                    closed[q.Id] = record;
                }
                items.Add(new(null, record));
            }
            if (part.Kind != HistoryPartKind.Response || string.IsNullOrEmpty(part.Text)) { continue; }
            cut |= part.Truncated == true;
            // Replies stay apart as the live turn's do (#4581): an earlier one ends with its own time,
            // straight after it and before any question asked between the two, as the PWA draws it;
            // one with no time ends in a bare rule.
            if (replied)
            {
                var end = new ConversationBlock(new MdReplyEnd(replyAt is { } sent ? clock.Stamp(sent) : null));
                blocks.Add(end);
                items.Insert(endsAt, new(end, null));
            }
            replied = true;
            replyAt = part.At == default ? null : part.At;
            foreach (var block in MarkdownModel.Parse(part.Text).Select(b => new ConversationBlock(b)))
            {
                blocks.Add(block);
                items.Add(new(block, null));
            }
            endsAt = items.Count;
        }
        // A prompt has no time of its own and takes its turn's; a reply takes its last part's.
        var times = new HistoryTimes(turn.Prompt is null || turn.At == default ? null : clock.Stamp(turn.At), replyAt is { } at ? clock.Stamp(at) : null);
        if (PromptOrigin.OfHistory(turn.Prompt, kind: turn.Kind, machineNameOf: machineNameOf) is not { } origin) { return new(turn.Id, null, turn.Prompt?.Text is { } said ? DeliveryEnvelope.ForDisplay(said) : null, blocks, Note(turn, cut), times) { Items = items }; }
        if (kept is null || !kept.TryGetValue(turn.Id, out var disclosure) || disclosure.Origin.Text != origin.Text || disclosure.Origin.Label != origin.Label)
        {
            disclosure = new HistoryDisclosure(origin);
            if (kept is not null) { kept[turn.Id] = disclosure; }
        }
        return new(turn.Id, disclosure, null, blocks, Note(turn, cut), times) { Items = items };
    }

    static string? Note(HistoryTurn turn, bool cut) => cut ? CutShort : turn.Running == true ? Running : null;

    // The one meta line above the stored turns: what the history holds, or why it holds nothing.
    // Turns held are always drawn, so a machine that has gone offline still shows what the store has.
    // The start line is the top of what is drawn, so it waits while held turns above the drawn ones are not yet (#1593).
    public static string? Line(HistoryLoad state, int drawn, bool hasLivePrompt, HistoryStart? start, bool earlierUndrawn = false) => state switch
    {
        HistoryLoad.StartReached when earlierUndrawn => null,
        HistoryLoad.Loading when drawn == 0 => Loading,
        HistoryLoad.Failed => Failed,
        HistoryLoad.NoHistory => NoHistory,
        HistoryLoad.StartReached when start?.Limited == true => "Start of available history",
        HistoryLoad.StartReached when start?.At is { } at => $"Start of session · {at.ToLocalTime().ToString("ddd, MMM d, h:mm tt", System.Globalization.CultureInfo.CurrentCulture)}",
        HistoryLoad.StartReached => null,
        _ when drawn == 0 && !hasLivePrompt && state == HistoryLoad.Idle => Empty,
        _ => null,
    };
}
