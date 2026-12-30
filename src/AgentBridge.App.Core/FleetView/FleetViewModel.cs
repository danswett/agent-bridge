using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core.FleetView;

// The Windows Fleet page (ui.md §6.6 and §6.6.1), worked out only from the roster: the summary line, then one card per machine,
// online first. Pure: the same roster and time give the same words; nothing here reads a host, a hello or a session snapshot.
public sealed record FleetPage(string Summary, IReadOnlyList<FleetCard> Cards);

// Header (name, state word, line 2) and Running; an offline card has its Offline line and no figures. Updates: the roster's update
// line; UpdateOffered: the roster has an update to take or retry; LaunchWhy: why Launch here is not offered, in words.
public sealed record FleetCard(string Id, string Name, string State, string? Line2, string? HostVersion, bool Online,
    FleetRunning? Running, string? OfflineLine, FleetCanRun? CanRun = null, string? Updates = null, bool UpdateOffered = false, string? LaunchWhy = null,
    string? HealthWord = null);

// Can run (§6.6.1 rule 4): "2 agents · 6 models", then each agent with what its host lists, in the host's order.
public sealed record FleetCanRun(string Line, IReadOnlyList<FleetCanRunAgent> Agents);

public sealed record FleetCanRunAgent(string Name, string? Models, string? Efforts, string? Contexts);

// Running: the collapsed line, every row in order, and the first five with "Show all N" when there are more.
public sealed record FleetRunning(string Line, IReadOnlyList<FleetSessionRow> Rows)
{
    public const int Preview = 5;
    public IReadOnlyList<FleetSessionRow> First => Rows.Count > Preview ? Rows.Take(Preview).ToList() : Rows;
    public string? ShowAll => Rows.Count > Preview ? $"Show all {Rows.Count}" : null;
}

// A §5.1 row: title and state; line 2 "model · effort · context", only what the roster has. A Needs you row with the roster's full
// session id opens that session as the lane does (rule 5, §6.1); any other row is not a link.
public sealed record FleetSessionRow(string Node, string Title, string State, string? Line2, string? SessionId = null)
{
    public bool CanOpen => State == FleetViewModel.NeedsYou && SessionId is not null;
    public string OpenName => $"Open {Title}, {State}";
}

public static class FleetViewModel
{
    public const string NotConfirmed = "Not confirmed yet";
    public const string NoSessions = "No sessions running";
    public const string NeedsYou = "Needs you";
    public const string UpdatesNotReported = "Updates not reported yet";

    // viewing: the machine this window shows ("Viewing" in place of "Online"), when known.
    // canRun: fleet.list canRun's answer by machine; a machine it leaves out, or any offline one, has Can run hidden (not reported).
    public static FleetPage Build(FleetRoster roster, DateTimeOffset now, string? viewing = null, IReadOnlyDictionary<string, FleetCanRun>? canRun = null)
    {
        var cards = roster.Machines
            .GroupBy(m => m.Id, StringComparer.Ordinal).Select(g => g.First())
            .OrderByDescending(m => m.Online)
            .ThenBy(m => m.Name ?? m.Id, StringComparer.CurrentCultureIgnoreCase).ThenBy(m => m.Id, StringComparer.Ordinal)
            .Select(m => Card(m, roster.Sessions.Where(s => s.Machine == m.Id).ToList(), now, viewing))
            .Select(c => c.Online ? c with { CanRun = canRun?.GetValueOrDefault(c.Id) } : c)
            .ToList();
        return new(Summary(cards), cards);
    }

    // "5 machines · 4 online": a part the roster does not say (how many are tight, until it reports health) is left out.
    static string Summary(IReadOnlyList<FleetCard> cards) => cards.Count == 0 ? ""
        : $"{Words.Plural(cards.Count, "machine", "machines")} · {cards.Count(c => c.Online)} online";

    static FleetCard Card(RosterMachine m, IReadOnlyList<RosterSession> sessions, DateTimeOffset now, string? viewing)
    {
        var name = m.Name ?? "Unnamed machine";
        if (!m.Online)
        {
            // No figure from before it went away is shown as current: no count, no version, no sessions.
            var ago = m.LastSeen is { } at ? Words.Ago(at, now) : null;
            return new(m.Id, name, "Offline", ago is null ? null : $"Last seen {ago}", null, false, null, ago is null ? "Offline" : $"Offline · last seen {ago}",
                LaunchWhy: MachineTile.LaunchWhy("Offline", viewOnly: false, held: false));
        }
        // A count is current only from a complete snapshot (agent-operations.md `complete`) with no stale row: a stale row is a
        // session not known to have ended, so leaving it out must not prove fewer. Unconfirmed, the version is not shown either (§6.6).
        var confirmed = m.Complete && !sessions.Any(s => s.Stale);
        var live = sessions.Where(s => !s.Stale).ToList();
        var count = confirmed ? Words.Plural(live.Count, "session", "sessions") : NotConfirmed;
        var version = confirmed ? m.HostVersion : null;
        var line2 = version is { } v ? $"{count} · {v}" : count;
        return new(m.Id, name, m.Id == viewing ? "Viewing" : "Online", line2, version, true, confirmed ? Running(m, live) : new(NotConfirmed, []), null,
            Updates: Updates(m.UpdateState, version), UpdateOffered: m.UpdateState is "pending" or "failed",
            HealthWord: m.Load switch { "healthy" => "Healthy", "tight" => "Tight", "full" => "Full", _ => null });
    }

    // The roster's word for the machine's updater (roster.md: current, pending or failed), never its diagnostic text; absent is unknown.
    static string Updates(string? state, string? version) => state switch
    {
        "current" => version is null ? "Up to date" : $"Up to date · {version}",
        "pending" => version is null ? "Update available" : $"Update available · running {version}",
        "failed" => "The last update failed",
        _ => UpdatesNotReported,
    };

    static FleetRunning Running(RosterMachine m, IReadOnlyList<RosterSession> sessions)
    {
        var rows = sessions
            .OrderBy(s => Rank(s.State)).ThenBy(s => s.Name ?? "", StringComparer.CurrentCultureIgnoreCase).ThenBy(s => s.Node, StringComparer.Ordinal)
            .Select(s => new FleetSessionRow(s.Node, s.Name ?? "Untitled session", StateWord(s.State), Join(s.Model, s.Effort, s.ContextTier, Doorbell(s)), s.SessionId))
            .ToList();
        if (rows.Count == 0) { return new(NoSessions, rows); }
        // Counts by state from the roster's own decision counts; without them, the count from line 2 only (§6.6.1 rule 5).
        var line = m.SessionsByState is { } counts
            ? Join([.. Counted.Select(c => counts.GetValueOrDefault(c.Key) is > 0 and var n ? $"{n} {c.Word}" : null)])
            : null;
        return new(line ?? Words.Plural(rows.Count, "session", "sessions"), rows);
    }

    static readonly (string Key, string Word)[] Counted =
        [("working", "working"), ("idle", "idle"), ("waiting", "needs you"), ("ending", "ending"), ("errored", "errored"), ("unknown", "not confirmed")];

    static int Rank(string state) => state switch { "waiting" or "awaitingAnswer" => 0, "working" => 1, "idle" => 2, "ending" => 3, "errored" => 4, _ => 5 };

    static string StateWord(string state) => state switch
    {
        "working" => "Working",
        "idle" => "Idle",
        "waiting" or "awaitingAnswer" => NeedsYou,
        "ending" => "Ending",
        "errored" => "Error",
        _ => NotConfirmed,
    };

    // Why mail to the session rings no doorbell (#8544): a Codex session has none at all (its mailbox never covers it, so its
    // row carries no code); any other has not proven it reads its inbox.
    static string? Doorbell(RosterSession s) => s.AgentKind == "codex" ? "doorbell: none (Codex)"
        : s.Doorbell is null ? null : "doorbell off: reader unproven";

    // fleet.list {"canRun":true}'s pages (fleet-launch-offers.md): each machine's agents exactly as its host lists them. An entry
    // that is not that shape is left out, as is a machine listing no agent: its Can run is not reported.
    public static IReadOnlyDictionary<string, FleetCanRun> CanRun(IEnumerable<JsonElement> pages)
    {
        static List<string> Strings(JsonElement e, string name) => e.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array
            ? [.. a.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.String).Select(s => s.GetString()!).Where(s => s.Length > 0)] : [];
        static string? Listed(string label, List<string> values) => values.Count > 0 ? $"{label}: {string.Join(", ", values)}" : null;
        var found = new Dictionary<string, FleetCanRun>(StringComparer.Ordinal);
        foreach (var page in pages)
        {
            if (!page.TryGetProperty("machines", out var machines) || machines.ValueKind != JsonValueKind.Array) { continue; }
            foreach (var m in machines.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.Object || !m.TryGetProperty("machine", out var id) || id.ValueKind != JsonValueKind.String
                    || !m.TryGetProperty("agents", out var agents) || agents.ValueKind != JsonValueKind.Array) { continue; }
                var listed = agents.EnumerateArray()
                    .Where(a => a.ValueKind == JsonValueKind.Object && a.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String && i.GetString() is { Length: > 0 })
                    .Select(a => (Id: a.GetProperty("id").GetString()!, Models: Strings(a, "models"), Efforts: Strings(a, "efforts"), Contexts: Strings(a, "contexts")))
                    .ToList();
                if (listed.Count == 0) { continue; }
                var models = listed.Sum(a => a.Models.Count);
                var line = models > 0 ? $"{Words.Plural(listed.Count, "agent", "agents")} · {Words.Plural(models, "model", "models")}" : Words.Plural(listed.Count, "agent", "agents");
                found[id.GetString()!] = new(line, [.. listed.Select(a => new FleetCanRunAgent(AgentName(a.Id), Listed("Models", a.Models), Listed("Efforts", a.Efforts), Listed("Contexts", a.Contexts)))]);
            }
        }
        return found;
    }

    static string AgentName(string id) => Enum.TryParse<AgentKind>(id, ignoreCase: true, out var kind) && kind != AgentKind.Unknown && !int.TryParse(id, out _)
        ? AuthState.AgentName(kind) : id;

    static string? Join(params string?[] parts) => parts.Where(p => p is { Length: > 0 }).ToList() is { Count: > 0 } kept ? string.Join(" · ", kept) : null;
}
