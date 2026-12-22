using AgentBridge.Inbox.Keeper;

namespace AgentBridge.Host;

// FABLE-TURNS-REVIEW step 2, the phone half (owner decision: 10 min), and the loop report (Chief S54, Dec 16): mail held behind a headless
// session's open turn for After tells the person's phone. Urgent mail is told once per turn; any mail held that long, urgent or not, is
// told once per turn as a turn that may be looping, since a turn that holds mail for ten minutes while still running is how a loop looks
// from outside and only a lead's or the person's turn.cancel ends it (StuckTurnCancelService cancels only a turn with nothing running).
// Each time is counted from the first pass that saw such mail held in that turn (keeper.turn carries counts, not when each message came),
// so a notice lands within one Tick of After.
// The words are host-built: how many sessions and their short ids, never a title or what anyone wrote. A report that is unknown (a keeper
// that disconnected, or a stale report) is not an end: the turn keeps what the phone was told, and its times restart once it is seen again.
// Each notice carries the turns it names, so the push notifier can merge a newer notice into one not yet sent and drop a turn that no
// longer holds mail (Holds) before it goes.
public sealed class HeldMailNotice(Func<IEnumerable<(string Session, KeeperTurn? Turn)>> turns, Action<IReadOnlyList<HeldMailNotice.Due>> notify,
    Action<string> log)
{
    public static readonly TimeSpan After = TimeSpan.FromMinutes(10), Tick = TimeSpan.FromSeconds(60);

    // One turn a notice names, and whether for urgent mail.
    public sealed record Due(string Session, string Turn, bool Urgent);

    // Per (session, turn): when any mail and when urgent mail were first seen held (null while its report is unknown), and what the phone was told.
    sealed record Seen(DateTimeOffset? Held, DateTimeOffset? Urgent, bool ToldHeld, bool ToldUrgent);

    readonly object gate = new();
    readonly Dictionary<(string Session, string Turn), Seen> seen = [];

    // Whether that turn held mail at the last pass, or its report has been unknown since.
    public bool Holds(string session, string turn) { lock (gate) { return seen.ContainsKey((session, turn)); } }
    // Whether that turn held urgent mail at the last pass; while its report is unknown, true, so a notice keeps what it said.
    public bool HoldsUrgent(string session, string turn) { lock (gate) { return seen.TryGetValue((session, turn), out var s) && (s.Urgent is not null || s.Held is null); } }

    // What a pass reads from the keepers: an open turn as reported, an unknown report as null, and a session whose keeper said its turn
    // ended left out, so that turn is forgotten (a notice still waiting drops it) rather than kept as unknown.
    public static IEnumerable<(string Session, KeeperTurn? Turn)> Reports(IEnumerable<string> sessions, KeeperChannels channels, DateTimeOffset now) =>
        sessions.Select(s => (Session: s, Report: channels.ReportOf(s, now))).Where(r => !r.Report.Known || r.Report.Turn is not null).Select(r => (r.Session, r.Report.Turn));

    public void Pass(DateTimeOffset now)
    {
        var due = new List<Due>();
        lock (gate)
        {
            var reports = turns().ToList();
            var unknown = reports.Where(t => t.Turn is null).Select(t => t.Session).ToHashSet(StringComparer.Ordinal);
            var open = reports.Where(t => t.Turn is { Held: > 0 }).ToDictionary(t => (t.Session, t.Turn!.Turn), t => t.Turn!);
            // A turn that ended, or no longer holds mail, is forgotten: mail held again later counts afresh. An unknown one is kept, untimed.
            foreach (var key in seen.Keys.Where(k => !open.ContainsKey(k)).ToList())
            {
                if (unknown.Contains(key.Session)) { seen[key] = seen[key] with { Held = null, Urgent = null }; }
                else { seen.Remove(key); }
            }
            foreach (var (key, turn) in open)
            {
                var s = seen.TryGetValue(key, out var was) ? was : new Seen(null, null, false, false);
                s = s with { Held = s.Held ?? now, Urgent = turn.Urgent > 0 ? s.Urgent ?? now : null };
                if (!s.ToldUrgent && s.Urgent is { } since && now - since >= After) { s = s with { ToldUrgent = true, ToldHeld = true }; due.Add(new(key.Session, key.Turn, true)); }
                else if (!s.ToldHeld && now - s.Held >= After) { s = s with { ToldHeld = true }; due.Add(new(key.Session, key.Turn, false)); }
                seen[key] = s;
            }
        }
        if (due.Count == 0) { return; }
        notify(due);
        log($"[held-mail] told the phone: mail held over {(int)After.TotalMinutes} min; urgent: {string.Join(", ", due.Where(d => d.Urgent).Select(d => d.Session))}; "
            + $"may be looping: {string.Join(", ", due.Where(d => !d.Urgent).Select(d => d.Session))}");
    }

    // A notice's words for the turns it names: sessions due together share one notice, urgent ones first, since one slot holds one notice.
    public static (string Title, string Body) Compose(IReadOnlyList<Due> due)
    {
        var minutes = (int)After.TotalMinutes;
        var urgent = due.Where(d => d.Urgent).Select(d => d.Session).Distinct(StringComparer.Ordinal).ToList();
        var looping = due.Where(d => !d.Urgent).Select(d => d.Session).Distinct(StringComparer.Ordinal).Except(urgent, StringComparer.Ordinal).ToList();
        string Names(List<string> ids) => string.Join(", ", ids.Select(Core.Watch.WatchDigest.SessionLabel).Order(StringComparer.Ordinal));
        var title = urgent.Count switch
        {
            1 => "Urgent mail is held behind a turn",
            > 1 => $"Urgent mail is held behind {urgent.Count} turns",
            _ => looping.Count == 1 ? "A turn may be looping" : $"{looping.Count} turns may be looping",
        };
        var body = string.Join("; ", new[] { urgent.Count > 0 ? $"Held over {minutes} min: {Names(urgent)}" : null,
            looping.Count > 0 ? $"Mail held over {minutes} min, may be looping: {Names(looping)}" : null }.OfType<string>());
        return (title, body);
    }
    public async Task RunAsync(Func<DateTimeOffset> clock, Func<CancellationToken, Task> wait, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { Pass(clock()); }
            catch (Exception e) when (e is not OperationCanceledException) { log($"[held-mail] a pass failed ({e.GetType().Name})"); }
            try { await wait(ct); }
            catch (OperationCanceledException) { return; }
        }
    }
}
