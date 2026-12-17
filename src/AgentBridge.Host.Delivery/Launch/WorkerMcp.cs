using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Host.Delivery.Launch;

namespace AgentBridge.Host.Delivery;

// What a worker launched for a role keeps of the person's own MCP servers (#1525). Copilot loads
// everything in ~/.copilot/mcp-config.json and has no flag for "only these", so the host reads
// the server names there at every launch (never cached: a server added since is still denied)
// and passes --disable-mcp-server for each one the role's launch.workerMcp entry does not list.
// A role with no entry keeps none but the messaging server (Messaging below). Only names are read and counted; no name or definition is
// ever logged. A server added between this read and the agent's own read of the file would
// load: a window of milliseconds, accepted rather than guarded with a timer or a copy of the
// whole Copilot home.
internal static partial class WorkerMcp
{
    public const string File = "mcp-config.json";
    // Copilot's own servers, switched off as a group when the role lists neither.
    static readonly string[] BuiltIn = ["github-mcp-server", "githubiq"];
    // The product's own messaging server (and its pre-rename name): every launched worker keeps it, whatever its role
    // lists, so a fleet worker can always send and reply. It is this host's own surface, not a person's extra server.
    static readonly string[] Messaging = ["slipgates", "agent-bridge"];

    public sealed record Result(IReadOnlyList<string> Arguments, int Disabled, int Kept, string? Refusal);

    public const string AgencyProfile = "fleet-base";
    public static readonly IReadOnlyList<string> AgencyArguments = ["--no-default-mcps", "--disable-builtin-mcps", "--no-aec"];

    public static async Task<string?> AgencyRefusalAsync(AgencyCatalog catalog, string executable, string directory, IReadOnlyList<string> extras, IReadOnlyList<string> taskProfiles, CancellationToken ct)
    {
        const string refused = "Agency fleet-base isolation could not be verified; nothing was started";
        // Unknown passthrough options could override profile/configuration or change the launch cwd.
        if (extras.Any(a => a != "--no-ask-user")) { return "Agency fleet-base isolation permits only --no-ask-user in configured extraArgs; nothing was started"; }
        async Task<string?> Read(string[] args)
        {
            var result = await catalog.ProbeAsync(executable, args, directory, ct);
            return result.Ran && !result.TimedOut && result.ExitCode == 0 ? result.Output : null;
        }
        var help = await Read(["copilot", "--help"]);
        if (help is null || AgencyArguments.Append("--profile-only").Any(flag =>
            !Regex.IsMatch(help, $@"(?<![\w-]){Regex.Escape(flag)}(?![\w-])")))
        { return refused + " (required flags unavailable)"; }
        try
        {
            var summary = await Read(["config", "profiles", "--json", "--no-aec"]);
            if (summary is null) { return refused + " (profile listing failed)"; }
            using var profiles = JsonPayload(summary, '[');
            if (profiles.RootElement.ValueKind != JsonValueKind.Array) { throw new JsonException(); }
            var rows = profiles.RootElement.EnumerateArray().ToArray();
            if (rows.Any(r => r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
                || r.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != r.EnumerateObject().Count()))
            { throw new JsonException(); }
            if (rows.Select(r => r.GetProperty("name").GetString()).Distinct(StringComparer.Ordinal).Count() != rows.Length)
            { return refused + " (duplicate profile names)"; }
            var matching = rows.Where(r => r.GetProperty("name").GetString() == AgencyProfile).ToArray();
            if (matching.Length != 1) { return refused + " (expected exactly one empty fleet-base profile)"; }
            if (taskProfiles.Any(p => rows.Count(r => r.GetProperty("name").GetString() == p) != 1))
            { return "mcpProfiles names an absent or duplicated profile in the fresh Agency inventory; nothing was started"; }
            foreach (var key in new[] { "mcps", "plugins" })
            {
                if (!matching[0].TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 0)
                { return refused + " (profile MCPs/plugins are not empty)"; }
            }
            // The summary omits raw server definitions; only a wholly empty effective profile is safe.
            var raw = await Read(["config", "get", "profiles.fleet-base", "--no-aec"]);
            if (raw is null) { return refused + " (effective profile read failed)"; }
            using var profile = JsonPayload(raw, '{');
            return profile.RootElement.ValueKind == JsonValueKind.Object && !profile.RootElement.EnumerateObject().Any()
                ? null : refused + " (effective profile is not empty)";
        }
        catch (JsonException) { return refused + " (malformed profile data)"; }
    }

    static JsonDocument JsonPayload(string output, char opening)
    {
        var lines = output.Trim().Split('\n');
        var start = Array.FindIndex(lines, line => line.TrimStart().StartsWith(opening));
        if (start < 0 || lines.Take(start).Any(line => line.Trim() is { Length: > 0 } text
            && !text.StartsWith("\U0001F916 Agency ", StringComparison.Ordinal)
            && !text.StartsWith("\U0001F4C1 Log directory: ", StringComparison.Ordinal)))
        { throw new JsonException(); }
        return JsonDocument.Parse(string.Join("\n", lines.Skip(start)));
    }

    public static Result For(string copilotHome, IReadOnlyDictionary<string, IReadOnlyList<string>> allowed, string role)
    {
        var keep = allowed.TryGetValue(role, out var list) ? list : [];
        var names = new List<string>();
        var path = Path.Combine(copilotHome, File);
        try
        {
            if (System.IO.File.Exists(path))
            {
                using var doc = JsonDocument.Parse(System.IO.File.ReadAllBytes(path), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                if (doc.RootElement.ValueKind != JsonValueKind.Object) { throw new JsonException(); }
                if (doc.RootElement.TryGetProperty("mcpServers", out var servers))
                {
                    if (servers.ValueKind != JsonValueKind.Object) { throw new JsonException(); }
                    foreach (var s in servers.EnumerateObject()) { names.Add(s.Name); }
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // Starting anyway would load whatever the file holds into a worker.
            return new Result([], 0, 0, "could not read the MCP server list to narrow it for this role; nothing was started");
        }

        var args = new List<string>();
        var disabled = 0;
        var kept = 0;
        foreach (var name in names.Distinct(StringComparer.Ordinal))
        {
            if (keep.Contains(name, StringComparer.Ordinal) || Messaging.Contains(name, StringComparer.Ordinal)) { kept++; continue; }
            // Passed as a separate argument, so a name Copilot could read as a flag cannot be
            // denied safely; refuse rather than leave that server loading.
            if (!Safe().IsMatch(name)) { return new Result([], 0, 0, "an MCP server in the person's list has a name that cannot be disabled safely; nothing was started"); }
            args.AddRange(["--disable-mcp-server", name]);
            disabled++;
        }

        var builtIns = BuiltIn.Where(b => keep.Contains(b, StringComparer.Ordinal)).ToList();
        if (builtIns.Count == 0) { args.Add("--disable-builtin-mcps"); }
        else
        {
            foreach (var b in BuiltIn.Except(builtIns)) { args.AddRange(["--disable-mcp-server", b]); }
        }
        return new Result(args, disabled, kept, null);
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._:-]{0,127}$")]
    private static partial Regex Safe();
}
