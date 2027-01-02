using System.Globalization;
using System.Text.Json.Nodes;
using AgentBridge.Inbox.Adapters.Copilot;

namespace AgentBridge.Inbox.Keeper;

// The turn a keeper's session is in, as the keeper reports it to its host: the turn's id, when its prompt was written, how many prompts are
// held behind it and how many of those are urgent, the runtime epoch the turn belongs to (what a host-admitted cancel is fenced on; null
// from a keeper that does not say it), the oldest op waiting behind it with when it was queued (#8600; null when none or unknown), and the
// fault the keeper's adapter raised for it, if any (turn-silent: no runtime activity for too long; sent only when set, so an older host still
// takes the report). None between turns.
public sealed record KeeperTurn(string Turn, DateTimeOffset Since, int Held, int Urgent, Guid? Epoch = null, (Guid Op, DateTimeOffset Since)? Oldest = null,
    string? Fault = null);

// N10b (#9758): the session's context window use as the runtime last said it (inbox-contract §11.1), in or between turns; null when unknown.
// N10c: with its last call and its total since this keeper started (AcpUsage), each null while unknown, never 0.
public sealed record KeeperUsage(long Used, long Size, AcpCall? LastCall = null, AcpTotal? Total = null);

// FABLE-TURNS-REVIEW step 1 (inbox-contract §6): the keeper tells its host when a turn opens, while it stays open (held and urgent counts), and
// when it ends, so the host can show mail held behind a turn instead of a silent "queued". Sent on each change, again over each new connection
// (a host restart forgets every report), and refreshed every Refresh, open turn or not (#9046), so a report older than Stale means the keeper stopped reporting.
public static class KeeperTurnReport
{
    public const string Op = "keeper.turn";
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(15), Refresh = TimeSpan.FromMinutes(2), Stale = TimeSpan.FromMinutes(5);

    // The op's data. oldest and fault are left out, never null, when there is none: a host from before #8660 refuses any field it does not know.
    // ends (#9148): KeeperEndIfBetween.Ends from a keeper that ends between turns on request, left out otherwise.
    // N2b (#8288 row 2): the session's slash commands as the runtime listed them (§11.4 commands[]), bounded so a report stays small; null
    // (left out, unknown) while it has listed none.
    public const int MaxCommands = 256, MaxCommandChars = 64;
    public static bool Listed(string name) => name.Length is > 0 and <= MaxCommandChars && !name.Any(char.IsControl);
    public static IReadOnlyList<string>? Commands(IEnumerable<string> listed) =>
        listed.Where(Listed).Distinct(StringComparer.Ordinal).Take(MaxCommands).ToList() is { Count: > 0 } kept ? kept : null;

    // N9 (#8288 row 9): how much background work the session still runs (§11.4 backgroundWork, CopilotAcpAdapter.BackgroundWork): 0 is
    // said (none); null (left out) is unknown. A host takes 0..MaxBackgroundWork.
    public const int MaxBackgroundWork = 10_000;

    // N6b (#8288 row 6): the form the session has open (§11.4 openQuestion, CopilotAcpAdapter.OpenForm): its bridge question id; Guid.Empty is
    // said (none open, sent as null); null (left out) is unknown.

    public static JsonObject Payload(Guid request, KeeperTurn? t, KeeperUsage? usage = null, string? ends = null, IReadOnlyList<string>? commands = null,
        int? backgroundWork = null, Guid? openQuestion = null, bool probe = false)
    {
        var data = new JsonObject
        {
            ["request"] = request.ToString("D"), ["turn"] = t?.Turn, ["since"] = t?.Since.ToString("O", CultureInfo.InvariantCulture),
            ["held"] = t?.Held ?? 0, ["urgent"] = t?.Urgent ?? 0, ["epoch"] = t?.Epoch?.ToString("D"),
        };
        if (t?.Fault is { } fault) { data["fault"] = fault; }
        if (ends is not null) { data["ends"] = ends; }
        // #10759: a keeper that answers KeeperEndIfBetween.Probe says so; left out otherwise.
        if (probe) { data["probe"] = true; }
        if (t?.Oldest is { } o) { data["oldest"] = new JsonObject { ["op"] = o.Op.ToString("D"), ["since"] = o.Since.ToString("O", CultureInfo.InvariantCulture) }; }
        // N10b (#9758, Eng m906): usage rides here until §11.4 lands, left out when unknown (never 0 or null) as oldest is; so are its parts.
        if (usage is { } u)
        {
            var use = new JsonObject { ["used"] = u.Used, ["size"] = u.Size };
            if (u.LastCall is { } c) { use["lastCall"] = Known(c.Model is { } m ? new() { ["model"] = m } : new(), c.InputTokens, c.OutputTokens, c.CacheReadTokens, c.CacheWriteTokens); }
            if (u.Total is { } sum)
            {
                use["total"] = Known(new() { ["calls"] = sum.Calls, ["since"] = sum.Since.ToString("O", CultureInfo.InvariantCulture) },
                    sum.InputTokens, sum.OutputTokens, sum.CacheReadTokens, sum.CacheWriteTokens);
            }
            data["usage"] = use;
        }
        // N2b: the commands ride here too, left out when unknown, so an older host (which ignores fields it does not know) still takes the turn.
        if (commands is { Count: > 0 }) { data["commands"] = new JsonArray([.. commands.Select(c => (JsonNode?)JsonValue.Create(c))]); }
        if (backgroundWork is { } b) { data["backgroundWork"] = Math.Clamp(b, 0, MaxBackgroundWork); }
        if (openQuestion is { } q) { data["openQuestion"] = q == Guid.Empty ? null : q.ToString("D"); }
        return data;
    }

    // A call's or total's token counts, each left out while unknown.
    public static readonly string[] TokenNames = ["inputTokens", "outputTokens", "cacheReadTokens", "cacheWriteTokens"];
    static JsonObject Known(JsonObject o, params long?[] tokens)
    {
        for (var i = 0; i < tokens.Length; i++) { if (tokens[i] is { } n) { o[TokenNames[i]] = n; } }
        return o;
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

    // N10b: and a change in the session's usage, in a turn or between turns.
    public static bool Due(KeeperTurn? now, KeeperUsage? usage, object? channel, (KeeperTurn? Turn, KeeperUsage? Usage, object? Channel, DateTimeOffset At)? last, DateTimeOffset at) =>
        last is not { } l || l.Usage != usage || Due(now, channel, (l.Turn, l.Channel, l.At), at);

    // N2b: and a change in the session's slash commands.
    public static bool Due(KeeperTurn? now, KeeperUsage? usage, IReadOnlyList<string>? commands, object? channel,
        (KeeperTurn? Turn, KeeperUsage? Usage, IReadOnlyList<string>? Commands, object? Channel, DateTimeOffset At)? last, DateTimeOffset at) =>
        last is not { } l || (l.Commands is null ? commands is not null : commands is null || !l.Commands.SequenceEqual(commands))
        || Due(now, usage, channel, (l.Turn, l.Usage, l.Channel, l.At), at);

    // N9: and a change in the session's background work.
    public static bool Due(KeeperTurn? now, KeeperUsage? usage, IReadOnlyList<string>? commands, int? background, object? channel,
        (KeeperTurn? Turn, KeeperUsage? Usage, IReadOnlyList<string>? Commands, int? Background, object? Channel, DateTimeOffset At)? last, DateTimeOffset at) =>
        last is not { } l || l.Background != background || Due(now, usage, commands, channel, (l.Turn, l.Usage, l.Commands, l.Channel, l.At), at);

    // N6b: and a change in the session's open form.
    public static bool Due(KeeperTurn? now, KeeperUsage? usage, IReadOnlyList<string>? commands, int? background, Guid? question, object? channel,
        (KeeperTurn? Turn, KeeperUsage? Usage, IReadOnlyList<string>? Commands, int? Background, Guid? Question, object? Channel, DateTimeOffset At)? last, DateTimeOffset at) =>
        last is not { } l || l.Question != question || Due(now, usage, commands, background, channel, (l.Turn, l.Usage, l.Commands, l.Background, l.Channel, l.At), at);

    public static Task RunAsync(Func<KeeperTurn?> turn, Func<object?> channel, Func<KeeperTurn?, CancellationToken, Task<string?>> send,
        Func<DateTimeOffset> clock, Action<string> log, TimeSpan every, CancellationToken ct) =>
        RunAsync(turn, () => null, channel, (t, _, c) => send(t, c), clock, log, every, ct);

    public static Task RunAsync(Func<KeeperTurn?> turn, Func<KeeperUsage?> usage, Func<object?> channel,
        Func<KeeperTurn?, KeeperUsage?, CancellationToken, Task<string?>> send, Func<DateTimeOffset> clock, Action<string> log, TimeSpan every, CancellationToken ct) =>
        RunAsync(turn, usage, () => null, () => null, channel, (t, u, _, _, c) => send(t, u, c), clock, log, every, ct);

    public static Task RunAsync(Func<KeeperTurn?> turn, Func<KeeperUsage?> usage, Func<IReadOnlyList<string>?> commands, Func<object?> channel,
        Func<KeeperTurn?, KeeperUsage?, IReadOnlyList<string>?, CancellationToken, Task<string?>> send, Func<DateTimeOffset> clock, Action<string> log, TimeSpan every, CancellationToken ct) =>
        RunAsync(turn, usage, commands, () => null, channel, (t, u, l, _, c) => send(t, u, l, c), clock, log, every, ct);

    public static Task RunAsync(Func<KeeperTurn?> turn, Func<KeeperUsage?> usage, Func<IReadOnlyList<string>?> commands, Func<int?> background,
        Func<object?> channel, Func<KeeperTurn?, KeeperUsage?, IReadOnlyList<string>?, int?, CancellationToken, Task<string?>> send, Func<DateTimeOffset> clock,
        Action<string> log, TimeSpan every, CancellationToken ct) =>
        RunAsync(turn, usage, commands, background, () => null, channel, (t, u, l, b, _, c) => send(t, u, l, b, c), clock, log, every, ct);

    // The usage, commands, background work and open form sent are the ones read for the decision, so a change is never lost between them.
    public static async Task RunAsync(Func<KeeperTurn?> turn, Func<KeeperUsage?> usage, Func<IReadOnlyList<string>?> commands, Func<int?> background,
        Func<Guid?> question, Func<object?> channel, Func<KeeperTurn?, KeeperUsage?, IReadOnlyList<string>?, int?, Guid?, CancellationToken, Task<string?>> send,
        Func<DateTimeOffset> clock, Action<string> log, TimeSpan every, CancellationToken ct)
    {
        (KeeperTurn? Turn, KeeperUsage? Usage, IReadOnlyList<string>? Commands, int? Background, Guid? Question, object? Channel, DateTimeOffset At)? last = null;
        bool failing = false, faultless = false;
        try
        {
            while (true)
            {
                var (now, over, use, listed, busy, asked, at) = (turn(), channel(), usage(), commands(), background(), question(), clock());
                if (over is not null && Due(now, use, listed, busy, asked, over, last, at))
                {
                    string? refused;
                    try
                    {
                        refused = await send(now, use, listed, busy, asked, ct);
                        // A host older than the fault refuses a report carrying one as bad-argument: the turn goes again without it, so
                        // that host's report stays fresh (and a cancel still finds the turn) rather than going stale while it is silent.
                        if (refused == "bad-argument" && now is { Fault: not null })
                        {
                            refused = await send(now with { Fault = null }, use, listed, busy, asked, ct);
                            if (refused is null && !faultless) { log("keeper: the host does not take turn faults; the turn is reported without them"); }
                            faultless = refused is null;
                        }
                    }
                    catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { refused = e.GetType().Name; }
                    last = refused is null ? (now, use, listed, busy, asked, over, at) : null;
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
