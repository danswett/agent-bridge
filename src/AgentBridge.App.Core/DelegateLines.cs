using System.Collections.ObjectModel;
using System.Globalization;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

// A message the conversation shows, by its turn id, and when it was sent: null when the host never
// said (§6.4: time is never guessed).
public sealed record TurnMark(string Id, DateTimeOffset? At);

// Where focus on a fold's button or its "still working" link goes as the fold changes (§9.1 A4).
public enum FoldFocus { Stay, Toggle, FirstName }

// The delegate lines in one gap between messages (ui.md §6.4, #661 D1), the PWA's eventLines and
// delegateFold: the live exchange's, an earlier message's, or the Earlier line above the oldest
// message shown (D4). Each folds on its own (D3); Earlier always folds, under its counts, and its
// lines don't fold again.
public sealed class DelegateLines : Observable
{
    // Two or more event lines fold into one row (ui.md §6.4, "Runs fold"; #1063), drawn as the
    // PWA's: "5 delegates · 4 reported back › 1 still working". The count is per delegate, not per
    // line: a delegate that started and reported back has two lines here and is one delegate.
    public const int FoldFrom = 2;
    // Starts this close together are one "Started N delegates" line.
    static readonly TimeSpan Together = TimeSpan.FromSeconds(60);

    readonly Dictionary<string, DelegateEvent> events = new(StringComparer.Ordinal);
    bool open;
    string foldText = "";
    string foldLink = "";
    string foldLinkName = "";
    string foldName = "";
    string? foldWorkingId;

    internal DelegateLines(bool earlier = false, string turnId = "") { IsEarlier = earlier; TurnId = turnId; }

    public bool IsEarlier { get; }
    // The message this gap follows, as its stable key (§9.1 A2): empty for Earlier and the live lines.
    public string TurnId { get; }
    public ObservableCollection<DelegateEvent> Events { get; } = [];
    public bool HasEvents => Events.Count > 0;
    public bool HasFold => IsEarlier ? Events.Count > 0 : Events.Count >= FoldFrom;
    // Closed by default, and open or closed as the person left it for as long as the session's card
    // lives: not saved, so a new run of the app starts closed.
    public bool Open
    {
        get => open;
        set { if (Set(ref open, value)) { Raise(nameof(ShowLines)); } }
    }
    // The lines themselves: all of them when there is no fold, else only while it is open.
    public bool ShowLines => Events.Count > 0 && (!HasFold || open);
    // The button's words, then the link's after it as a target of its own, never inside the button.
    public string FoldText { get => foldText; private set => Set(ref foldText, value); }
    public string FoldLink { get => foldLink; private set { if (Set(ref foldLink, value)) { Raise(nameof(HasFoldLink)); } } }
    public bool HasFoldLink => foldLink.Length > 0;
    // The link opens the earliest started of those still working: said when it is not the only one.
    public string FoldLinkName { get => foldLinkName; private set => Set(ref foldLinkName, value); }
    // The button's name is the whole summary, in the order shown; whether it is open is the
    // ExpandCollapse pattern's, never in the name.
    public string FoldName { get => foldName; private set => Set(ref foldName, value); }
    public string? FoldWorkingId { get => foldWorkingId; private set => Set(ref foldWorkingId, value); }

    // Focus stays while what holds it is drawn; else it goes to the fold's button while the fold
    // stays, else to the first delegate's name.
    public FoldFocus FocusAfterChange(bool fromToggle) => HasFold && (HasFoldLink || fromToggle) ? FoldFocus.Stay : HasFold ? FoldFocus.Toggle : FoldFocus.FirstName;

    // The live exchange's lines becoming a history gap's, as a new message is sent: the same lines,
    // open and expanded as the person left them. This one starts again closed.
    internal void HandTo(DelegateLines to)
    {
        foreach (var (key, e) in events) { to.events[key] = e; }
        events.Clear();
        to.Open = open;
        Open = false;
    }

    // How it reported back, or null while it hasn't: only once the host says it stopped, and when.
    internal static (StatusGlyph Glyph, string Said)? Report(Subagent a) => a.EndedAt is null || a.Status is not (SubagentStatus.Idle or SubagentStatus.Ended) ? null
        : a.Outcome switch
        {
            SubagentOutcome.Failed => (StatusGlyph.Failed, "failed"),
            SubagentOutcome.Done => (StatusGlyph.Done, "reported back"),
            _ => (a.Status == SubagentStatus.Ended ? StatusGlyph.Ended : StatusGlyph.Idle, "ended"),
        };

    // This gap's lines from the main agent's own delegates (mine): one line each (D2), or sharing
    // one with those started within a minute (D3), in start order. startsHere and reportsHere say
    // whether a delegate's start and its report-back are in this gap: a start here that reports
    // back later is a start-only line, and a report-back here that started earlier its merged line
    // alone.
    internal void Sync(IReadOnlyList<Subagent> mine, DateTimeOffset now, Func<Subagent, bool> startsHere, Func<Subagent, bool> reportsHere)
    {
        var wanted = new List<DelegateEvent>();
        var said = new List<string>();
        static string Clock(DateTimeOffset at) => at.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);
        bool StartHere(Subagent a) => a.StartedAt is not null && startsHere(a);
        // A line keyed anew (a start another joined) is the line it was, under its new key.
        void Event(string key, string? was, StatusGlyph? glyph, string before, IReadOnlyList<Subagent> named, string after, string tip, DateTimeOffset at)
        {
            // A host that lists one id twice (a broken one) gets one line for it, not two.
            if (wanted.Any(w => w.Key == key)) { return; }
            if (!events.TryGetValue(key, out var e))
            {
                if (was is not null && events.TryGetValue(was, out var old) && !wanted.Contains(old)) { events.Remove(was); e = old; e.Key = key; }
                else { e = new DelegateEvent(key); }
                events[key] = e;
            }
            e.Glyph = glyph;
            e.Before = before;
            e.Names = [.. named.Select(a => new DelegateName(NameOf(a), a.Id))];
            e.After = after;
            e.Tip = tip;
            e.At = at;
            wanted.Add(e);
        }
        void Merged(Subagent a, (StatusGlyph Glyph, string Said) r)
        {
            var ended = a.EndedAt!.Value;
            var ran = a.StartedAt is { } s ? $"ran {Words.Duration(s, ended)}, " : "";
            var tip = a.StartedAt is { } t ? $"Started {Clock(t)}, {r.Said} {Clock(ended)}" : $"{char.ToUpperInvariant(r.Said[0])}{r.Said[1..]} {Clock(ended)}";
            Event($"d|{a.Id}", null, r.Glyph, DelegateLabel.SaysDelegate(NameOf(a)) ? "" : "Delegate", [a], $"· {ran}{r.Said} · {Words.Duration(ended, now)}", tip, StartHere(a) ? a.StartedAt!.Value : ended);
            said.Add(r.Said);
        }
        var starts = mine.Where(StartHere).OrderBy(a => a.StartedAt).ToList();
        for (var i = 0; i < starts.Count;)
        {
            var batch = new List<Subagent> { starts[i] };
            while (++i < starts.Count && starts[i].StartedAt!.Value - batch[^1].StartedAt!.Value <= Together) { batch.Add(starts[i]); }
            var waiting = new List<Subagent>();
            foreach (var a in batch)
            {
                if (reportsHere(a) && Report(a) is { } r) { Merged(a, r); } else { waiting.Add(a); }
            }
            if (waiting.Count == 0) { continue; }
            var at = waiting[0].StartedAt!.Value;
            var (age, tip) = ($"· {Words.Duration(at, now)}", $"Started {Clock(at)}");
            // Keyed by the batch, not by who is left in it, so it stays in place as they leave. One
            // that became shared as another started was its first delegate's own line: that is kept.
            var was = ReferenceEquals(waiting[0], batch[0]) ? $"d|{batch[0].Id}" : null;
            if (waiting.Count == 1) { Event(batch.Count > 1 ? $"b|{batch[0].Id}" : $"d|{waiting[0].Id}", batch.Count > 1 ? was : null, null, DelegateLabel.SaysDelegate(NameOf(waiting[0])) ? "Started" : "Started delegate", waiting, age, tip, at); }
            else { Event($"b|{batch[0].Id}", was, null, waiting.Count == 2 ? "Started" : $"Started {waiting.Count} delegates:", waiting, age, tip, at); }
        }
        // One that reported back here with no start time the host knows, or that started before
        // this gap: its report alone.
        var reportOnly = mine.Where(a => !StartHere(a) && reportsHere(a) && Report(a) is not null).ToList();
        foreach (var a in reportOnly) { Merged(a, Report(a)!.Value); }
        foreach (var gone in events.Keys.Where(k => !wanted.Any(e => e.Key == k)).ToList()) { events.Remove(gone); }
        // Stable, so events at the same moment keep the order they were built in.
        DelegatesViewModel.Sync(Events, wanted.OrderBy(e => e.At));
        // Every delegate with a line, once, in the order they started: those whose report alone is
        // here come last, as in the PWA.
        if (IsEarlier) { SyncEarlier(starts.Count, said); }
        else { SyncFold([.. starts, .. reportOnly]); }
        Raise(nameof(HasEvents));
        Raise(nameof(HasFold));
        Raise(nameof(ShowLines));
    }

    // What the fold counts each delegate as (ui.md §6.4, D3), from its status and outcome alone:
    // still working (a live entry wins over anything known before), reported back, failed, or
    // ended when the host never saw it end. One neither working nor stopped is in the total only.
    void SyncFold(List<Subagent> counted)
    {
        string? Said(Subagent a) => a.Status switch
        {
            SubagentStatus.Working or SubagentStatus.Waiting => "working",
            _ => a.Outcome switch { SubagentOutcome.Failed => "failed", SubagentOutcome.Done => "reported back", _ => "ended" },
        };
        var said = counted.Select(Said).ToList();
        var parts = Counts(said);
        var working = said.Count(x => x == "working");
        var head = $"{Words.Plural(counted.Count, "delegate", "delegates")}{(parts.Count > 0 ? $" · {string.Join(", ", parts)}" : "")}";
        var link = working > 0 ? $"{working} still working" : "";
        FoldText = head;
        FoldLink = link;
        FoldName = link.Length == 0 ? head : $"{head}{(parts.Count > 0 ? "," : " ·")} {link}";
        FoldLinkName = working > 1 ? $"{link}, opens the first" : link;
        FoldWorkingId = working > 0 ? counted[said.IndexOf("working")].Id : null;
    }

    // The Earlier line's words (D4), the PWA's earlierLabel: "Earlier · 4 delegates started, 3
    // reported back", failed and ended counted apart and a count of 0 left out. No link.
    void SyncEarlier(int started, List<string> said)
    {
        var parts = Counts(said);
        if (started > 0) { parts.Insert(0, $"{Words.Plural(started, "delegate", "delegates")} started"); }
        FoldText = FoldName = $"Earlier · {string.Join(", ", parts)}";
        FoldLink = FoldLinkName = "";
        FoldWorkingId = null;
    }

    static List<string> Counts(IEnumerable<string?> said) =>
        [.. new[] { "reported back", "failed", "ended" }.Select(s => (N: said.Count(x => x == s), S: s)).Where(p => p.N > 0).Select(p => $"{p.N} {p.S}")];

    internal static string NameOf(Subagent a) => DelegateLabel.For(a.Name, a.Id);
}
