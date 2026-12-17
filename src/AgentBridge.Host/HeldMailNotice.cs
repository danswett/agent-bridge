using AgentBridge.Inbox.Keeper;

namespace AgentBridge.Host;

// FABLE-TURNS-REVIEW step 2, the phone half (owner decision: 10 min), and the loop report (Chief S54, Dec 16): mail held behind a headless
// session's open turn for After tells the person's phone. Urgent mail is told once per turn; any mail held that long, urgent or not, is
// told once per turn as a turn that may be looping, since a turn that holds mail for ten minutes while still running is how a loop looks
// from outside and only a lead's or the person's turn.cancel ends it (StuckTurnCancelService cancels only a turn with nothing running).
// Each time is counted from the first pass that saw such mail held in that turn (keeper.turn carries counts, not when each message came),
// so a notice lands within one Tick of After. Sessions due together share one notice, urgent ones first, since one slot holds one notice.
// The words are host-built: how many sessions and their short ids, never a title or what anyone wrote.
public sealed class HeldMailNotice(Func<IEnumerable<(string Session, KeeperTurn Turn)>> turns, Action<string, string> notify, Action<string> log)
{
    public static readonly TimeSpan After = TimeSpan.FromMinutes(10), Tick = TimeSpan.FromSeconds(60);

    // Per (session, turn): when any mail and when urgent mail were first seen held, and what the phone was told.
    sealed record Seen(DateTimeOffset Held, DateTimeOffset? Urgent, bool ToldHeld, bool ToldUrgent);

    readonly Dictionary<(string Session, string Turn), Seen> seen = [];

    public void Pass(DateTimeOffset now)
    {
        var open = turns().Where(t => t.Turn.Held > 0).ToDictionary(t => (t.Session, t.Turn.Turn), t => t.Turn);
        // A turn that ended, or no longer holds mail, is forgotten: mail held again later counts afresh.
        foreach (var gone in seen.Keys.Where(k => !open.ContainsKey(k)).ToList()) { seen.Remove(gone); }
        var (urgent, looping) = (new List<string>(), new List<string>());
        foreach (var (key, turn) in open)
        {
            var s = seen.TryGetValue(key, out var was) ? was : new Seen(now, null, false, false);
            s = turn.Urgent > 0 ? s with { Urgent = s.Urgent ?? now } : s with { Urgent = null };
            if (!s.ToldUrgent && s.Urgent is { } since && now - since >= After) { s = s with { ToldUrgent = true, ToldHeld = true }; urgent.Add(key.Session); }
            else if (!s.ToldHeld && now - s.Held >= After) { s = s with { ToldHeld = true }; looping.Add(key.Session); }
            seen[key] = s;
        }
        if (urgent.Count + looping.Count == 0) { return; }
        var minutes = (int)After.TotalMinutes;
        string Names(List<string> ids) => string.Join(", ", ids.Select(Core.Watch.WatchDigest.SessionLabel).Order(StringComparer.Ordinal));
        var title = urgent.Count switch
        {
            1 => "Urgent mail is held behind a turn",
            > 1 => $"Urgent mail is held behind {urgent.Count} turns",
            _ => looping.Count == 1 ? "A turn may be looping" : $"{looping.Count} turns may be looping",
        };
        var body = string.Join("; ", new[] { urgent.Count > 0 ? $"Held over {minutes} min: {Names(urgent)}" : null,
            looping.Count > 0 ? $"Mail held over {minutes} min, may be looping: {Names(looping)}" : null }.OfType<string>());
        notify(title, body);
        log($"[held-mail] told the phone: mail held over {minutes} min; urgent: {string.Join(", ", urgent)}; may be looping: {string.Join(", ", looping)}");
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
