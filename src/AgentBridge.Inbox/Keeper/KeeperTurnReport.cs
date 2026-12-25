using System.Globalization;
using System.Text.Json.Nodes;

namespace AgentBridge.Inbox.Keeper;

// The turn a keeper's session is in, as the keeper reports it to its host: the turn's id, when its prompt was written, how many prompts are
// held behind it and how many of those are urgent, the runtime epoch the turn belongs to (what a host-admitted cancel is fenced on; null
// from a keeper that does not say it), the oldest op waiting behind it with when it was queued (#8600; null when none or unknown), and the
// fault the keeper's adapter raised for it, if any (turn-silent: no runtime activity for too long; sent only when set, so an older host still
// takes the report). None between turns.
public sealed record KeeperTurn(string Turn, DateTimeOffset Since, int Held, int Urgent, Guid? Epoch = null, (Guid Op, DateTimeOffset Since)? Oldest = null,
    string? Fault = null);

// FABLE-TURNS-REVIEW step 1 (inbox-contract §6): the keeper tells its host when a turn opens, while it stays open (held and urgent counts), and
// when it ends, so the host can show mail held behind a turn instead of a silent "queued". Sent on each change, again over each new connection
// (a host restart forgets every report), and refreshed every Refresh, open turn or not (#9046), so a report older than Stale means the keeper stopped reporting.
public static class KeeperTurnReport
{
    public const string Op = "keeper.turn";
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(15), Refresh = TimeSpan.FromMinutes(2), Stale = TimeSpan.FromMinutes(5);

    // The op's data. oldest and fault are left out, never null, when there is none: a host from before #8660 refuses any field it does not know.
    // ends (#9148): KeeperEndIfBetween.Ends from a keeper that ends between turns on request, left out otherwise.
    public static JsonObject Payload(Guid request, KeeperTurn? t, string? ends = null)
    {
        var data = new JsonObject
        {
            ["request"] = request.ToString("D"), ["turn"] = t?.Turn, ["since"] = t?.Since.ToString("O", CultureInfo.InvariantCulture),
            ["held"] = t?.Held ?? 0, ["urgent"] = t?.Urgent ?? 0, ["epoch"] = t?.Epoch?.ToString("D"),
        };
        if (t?.Fault is { } fault) { data["fault"] = fault; }
        if (ends is not null) { data["ends"] = ends; }
        if (t?.Oldest is { } o) { data["oldest"] = new JsonObject { ["op"] = o.Op.ToString("D"), ["since"] = o.Since.ToString("O", CultureInfo.InvariantCulture) }; }
        return data;
    }

    // #8600: the runtime's turn widened by the session's inbox backlog (mail behind a held admission the runtime does not hold yet), with the
    // oldest op waiting; #8692: urgent is widened from the same backlog as held, so urgent never undercounts mail held there (and stays <= held).
    // The backlog is read off the store only while the turn holds mail; null (unread): the runtime's own counts stand.
    public static KeeperTurn? Merge(KeeperTurn? t, Func<(int Count, int Urgent, Guid? Oldest, DateTimeOffset? Since)?> backlog) =>
        t is not { Held: > 0 } || backlog() is not { } b ? t
            : t with { Held = Math.Max(t.Held, b.Count), Urgent = Math.Max(t.Urgent, b.Urgent), Oldest = b is { Oldest: { } o, Since: { } s } ? (o, s) : null };

    // Whether to report now, given what was last reported, over which connection and when (null: nothing reported yet, or the last send failed).
    public static bool Due(KeeperTurn? now, object? channel, (KeeperTurn? Turn, object? Channel, DateTimeOffset At)? last, DateTimeOffset at) =>
        last is not { } l || !ReferenceEquals(l.Channel, channel) || l.Turn != now || at - l.At >= Refresh;

    public static async Task RunAsync(Func<KeeperTurn?> turn, Func<object?> channel, Func<KeeperTurn?, CancellationToken, Task<string?>> send,
        Func<DateTimeOffset> clock, Action<string> log, TimeSpan every, CancellationToken ct)
    {
        (KeeperTurn? Turn, object? Channel, DateTimeOffset At)? last = null;
        bool failing = false, faultless = false;
        try
        {
            while (true)
            {
                var (now, over, at) = (turn(), channel(), clock());
                if (over is not null && Due(now, over, last, at))
                {
                    string? refused;
                    try
                    {
                        refused = await send(now, ct);
                        // A host older than the fault refuses a report carrying one as bad-argument: the turn goes again without it, so
                        // that host's report stays fresh (and a cancel still finds the turn) rather than going stale while it is silent.
                        if (refused == "bad-argument" && now is { Fault: not null })
                        {
                            refused = await send(now with { Fault = null }, ct);
                            if (refused is null && !faultless) { log("keeper: the host does not take turn faults; the turn is reported without them"); }
                            faultless = refused is null;
                        }
                    }
                    catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { refused = e.GetType().Name; }
                    last = refused is null ? (now, over, at) : null;
                    // One line per run of failures, not one a pass: the next change or connection tries again.
                    if (refused is not null && !failing) { log($"keeper: the turn report was not taken ({refused}); retrying"); }
                    failing = refused is not null;
                }
                await Task.Delay(every, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}
