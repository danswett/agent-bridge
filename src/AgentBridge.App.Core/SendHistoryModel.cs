using System.Text.Json;
using System.Globalization;
using AgentBridge.Host.Core.Usage;

namespace AgentBridge.App.Core;

// One sender to receiver line of this PC's send history: counts per outcome and the first and last time the pair was seen.
public sealed record SendHistoryPair(string Principal, string? Target, IReadOnlyList<KeyValuePair<string, int>> Counts, DateTimeOffset First, DateTimeOffset Last)
{
    public int Count(string outcome) => Counts.Where(c => c.Key == outcome).Sum(c => c.Value);
    public string Summary =>
        (Target is { } target ? $"{Principal} to {target}" : $"{Principal} (target not recorded)")
        + ": " + string.Join(", ", Counts.Select(c => $"{c.Key} {c.Value}"));
}

public sealed record SendHistoryIdentity(string Machine, string Session, string Title, string MachineName);

// Settings > Agent send history (#5413). The page reads this PC's per pair history from the host beside the app with
// `sends list --json --profile <profile>`, the same audit reader as the command line, so the two never disagree. It shows who sent to whom
// and how each send ended, never message text (the audit log does not hold any). A failed read shows a fixed notice, never the host's output.
public sealed class SendHistoryModel(ICommandRunner commands, InstallLayout layout, TimeProvider? time = null)
{
    public const string NoHost = "The host is not beside the app, so the send history cannot be read.";
    public const string TooSlow = "Reading the send history took too long. Try Refresh.";
    public const string Unreadable = "The host could not read the send history.";
    public const string Incomplete = "Part of the send log could not be read, so these counts may be short.";

    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public IReadOnlyList<SendHistoryPair> Pairs { get; private set; } = [];
    public string? Notice { get; private set; }
    // False until the first read finishes, so the page can tell "not read yet" from "no sends".
    public bool Read { get; private set; }
    public Func<IEnumerable<SendHistoryIdentity>> Roster { get; set; } = () => [];
    public string Summary => $"{Pairs.Count} {(Pairs.Count == 1 ? "pair" : "pairs")}, {Pairs.Sum(p => p.Count("attempted"))} send attempts, {Pairs.Sum(p => p.Count("refused"))} refusals in the last 24h";

    public string NameFor(string? identity) => SnapshotNames()(identity);

    public Func<string?, string> SnapshotNames()
    {
        var machines = new Dictionary<string, string>(StringComparer.Ordinal);
        var sessions = new Dictionary<(string Machine, string Session), SendHistoryIdentity?>();
        foreach (var entry in Roster())
        {
            machines.TryAdd(entry.Machine, entry.MachineName);
            Add(entry.Session, entry);
            if (AgentBridge.Protocol.FleetSessionId.IsCanonical(entry.Session))
            {
                Add("agent_bridge_" + entry.Session.Replace("-", "")[..16], entry);
            }
        }
        void Add(string session, SendHistoryIdentity entry)
        {
            var key = (entry.Machine, session);
            if (!sessions.TryAdd(key, entry)) { sessions[key] = null; }
        }
        return identity =>
        {
            if (identity is null) { return "Target not recorded"; }
            var script = identity.StartsWith("script:", StringComparison.Ordinal);
            var parts = (script ? identity[7..] : identity.StartsWith("agent:", StringComparison.Ordinal) ? identity[6..] : identity).Split('/', 2);
            sessions.TryGetValue((parts[0], parts.Length == 2 ? parts[1] : ""), out var session);
            var title = script ? $"Script {(parts.Length == 2 ? parts[1] : "name not recorded")}"
                : parts.Length == 2 && session is not null ? session.Title : "Session no longer in roster";
            return $"{title} on {machines.GetValueOrDefault(parts[0], "an unknown machine")}";
        };
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        var since = (time ?? TimeProvider.System).GetUtcNow().ToUniversalTime().AddHours(-24).ToString("O", CultureInfo.InvariantCulture);
        var result = await commands.RunAsync(layout.HostExe, ["sends", "list", "--json", "--profile", layout.Profile, "--since", since], Timeout, cancellationToken);
        (Pairs, Notice) = Interpret(result);
        Read = true;
    }

    static (IReadOnlyList<SendHistoryPair>, string?) Interpret(CommandResult result)
    {
        if (!result.Ran) { return ([], NoHost); }
        if (result.TimedOut) { return ([], TooSlow); }
        // Exit 1 is an incomplete read that still prints its report; anything else (a usage error, a failed read) prints nothing useful.
        if (result.ExitCode is not (0 or 1) || string.IsNullOrWhiteSpace(result.Output)) { return ([], Unreadable); }
        try
        {
            using var document = JsonDocument.Parse(result.Output);
            var root = document.RootElement;
            var pairs = root.GetProperty("pairs").EnumerateArray().Select(Pair).OrderByDescending(p => p.Last).ToList();
            var complete = result.ExitCode == 0 && root.GetProperty("complete").GetBoolean();
            return (pairs, complete ? null : Incomplete);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return ([], Unreadable);
        }
    }

    static SendHistoryPair Pair(JsonElement pair)
    {
        var target = pair.GetProperty("target");
        return new SendHistoryPair(
            pair.GetProperty("principal").GetString() ?? throw new FormatException(),
            target.ValueKind == JsonValueKind.Null ? null : target.GetString(),
            pair.GetProperty("counts").EnumerateObject().Select(c => KeyValuePair.Create(c.Name, c.Value.GetInt32())).ToList(),
            pair.GetProperty("first").GetDateTimeOffset(),
            pair.GetProperty("last").GetDateTimeOffset());
    }
}
