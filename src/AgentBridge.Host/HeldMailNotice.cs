using AgentBridge.Inbox.Keeper;

namespace AgentBridge.Host;

// FABLE-TURNS-REVIEW step 2, the phone half (owner decision: 10 min): urgent mail held behind a headless session's open turn for After tells
// the person's phone ONCE per turn, then nothing more until a new turn holds urgent mail again. The time is counted from the first pass that
// saw urgent mail held in that turn (keeper.turn carries counts, not when each message came), so the notice lands within one Tick of After.
// The words are host-built: how many sessions and their short ids, never a title or what anyone wrote.
public sealed class HeldMailNotice(Func<IEnumerable<(string Session, KeeperTurn Turn)>> turns, Action<string, string> notify, Action<string> log)
{
    public static readonly TimeSpan After = TimeSpan.FromMinutes(10), Tick = TimeSpan.FromSeconds(60);

    // Per (session, turn): when urgent mail was first seen held, and whether the phone was told.
    readonly Dictionary<(string Session, string Turn), (DateTimeOffset Since, bool Told)> seen = [];

    public void Pass(DateTimeOffset now)
    {
        var open = turns().Where(t => t.Turn.Urgent > 0).ToDictionary(t => (t.Session, t.Turn.Turn), t => t.Turn);
        // A turn that ended, or no longer holds urgent mail, is forgotten: urgent mail held again later counts afresh.
        foreach (var gone in seen.Keys.Where(k => !open.ContainsKey(k)).ToList()) { seen.Remove(gone); }
        var due = new List<string>();
        foreach (var (key, turn) in open)
        {
            if (!seen.TryGetValue(key, out var s)) { seen[key] = s = (now, false); }
            if (!s.Told && now - s.Since >= After) { seen[key] = s with { Told = true }; due.Add(key.Session); }
        }
        if (due.Count == 0) { return; }
        var names = string.Join(", ", due.Select(Core.Watch.WatchDigest.SessionLabel).Order(StringComparer.Ordinal));
        var title = due.Count == 1 ? "Urgent mail is held behind a turn" : $"Urgent mail is held behind {due.Count} turns";
        notify(title, $"Held over {(int)After.TotalMinutes} min: {names}");
        log($"[held-mail] told the phone: urgent mail held over {(int)After.TotalMinutes} min for {string.Join(", ", due)}");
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
