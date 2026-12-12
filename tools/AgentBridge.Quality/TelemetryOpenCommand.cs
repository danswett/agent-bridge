using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class TelemetryOpenCommand
{
    const string Usage = """
          telemetry-open --repo OWNER/REPO --exclude-author LOGIN [--snapshot FILE] [--now ISO8601]
              Read-only open-PR KPIs, bounded to 300 PRs; no Actions reads or PowerShell.
              Explicit author exclusion replaces the legacy collector's hard-coded login.
              Ready means non-draft without the legacy hold label, not permission to merge.
              Incomplete samples, unknown authors/mergeability/labels produce nullable counts.
              Snapshots require repo, generated_at_utc, truncated and pull_requests provenance.
        """;
    const string Query = """
        query($owner:String!, $name:String!, $cursor:String) {
          repository(owner:$owner, name:$name) {
            nameWithOwner
            pullRequests(states:OPEN, first:100, after:$cursor, orderBy:{field:CREATED_AT,direction:ASC}) {
              totalCount pageInfo { hasNextPage endCursor }
              nodes { id author { login } isDraft mergeable autoMergeRequest { enabledAt }
                labels(first:100) { nodes { name } pageInfo { hasNextPage } } }
            }
          }
        }
        """;
    const int Limit = 300;

    [QualityCommand("telemetry-open", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, IGitHub? github = null,
        DateTimeOffset? observationClock = null)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
            if (args[i] is not ("--repo" or "--exclude-author" or "--snapshot" or "--now")
                || i + 1 == args.Count || string.IsNullOrWhiteSpace(args[i + 1])
                || args[i + 1].StartsWith("--", StringComparison.Ordinal)
                || !options.TryAdd(args[i], args[++i]))
                throw new ArgumentException("Expected unique telemetry-open options with values.");
        var repo = options.GetValueOrDefault("--repo") ?? throw new ArgumentException("--repo is required.");
        if (!Regex.IsMatch(repo, @"\A[A-Za-z0-9][A-Za-z0-9-]*/(?!\.{1,2}\z)[A-Za-z0-9_.-]+\z",
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
            throw new ArgumentException("--repo must be OWNER/REPO.");
        var excluded = options.GetValueOrDefault("--exclude-author")
            ?? throw new ArgumentException("--exclude-author is required.");
        if (!Regex.IsMatch(excluded, @"\A[A-Za-z0-9][A-Za-z0-9_-]*(?:\[bot\])?\z",
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
            throw new ArgumentException("--exclude-author must be a GitHub login.");
        if (options.ContainsKey("--now") && !options.ContainsKey("--snapshot"))
            throw new ArgumentException("--now requires --snapshot; live telemetry uses the collection clock.");
        var now = options.TryGetValue("--now", out var clock)
            ? CiSpeedCommand.Clock(JsonSerializer.SerializeToElement(new { clock }), "clock", true)!.Value
            : observationClock ?? DateTimeOffset.UtcNow;
        try
        {
            using var snapshot = options.TryGetValue("--snapshot", out var file)
                ? JsonDocument.Parse(CiSpeedCommand.ReadSnapshot(file, "open-PR telemetry"),
                    new JsonDocumentOptions { AllowDuplicateProperties = false })
                : Capture(github ?? GhCli.Instance, repo, now);
            var root = snapshot.RootElement;
            if (!string.Equals(CiSpeedCommand.Text(root, "repo", true), repo, StringComparison.OrdinalIgnoreCase))
                throw new FormatException("Open-PR telemetry snapshot names another repository.");
            var stamp = CiSpeedCommand.Clock(root, "generated_at_utc", true)!.Value;
            if (stamp > now || now - stamp > TimeSpan.FromMinutes(5))
                throw new FormatException("Open-PR telemetry snapshot is stale or future-dated.");
            var truncated = Field(root, "truncated", JsonValueKind.True, JsonValueKind.False).GetBoolean();
            var rows = Field(root, "pull_requests", JsonValueKind.Array);
            if (rows.GetArrayLength() > Limit)
                throw new FormatException("Open-PR telemetry snapshot exceeds its 300-PR bound.");
            truncated |= rows.GetArrayLength() == Limit;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var authorsKnown = true;
            var labelsKnown = true;
            var conflictsKnown = true;
            var agents = 0; var ready = 0; var armed = 0; var conflicts = 0;
            foreach (var row in rows.EnumerateArray())
            {
                if (!ids.Add(CiSpeedCommand.Text(row, "id", true)!))
                    throw new FormatException("Open-PR telemetry contains duplicate PRs.");
                var author = Field(row, "author", JsonValueKind.Object, JsonValueKind.Null);
                var login = author.ValueKind == JsonValueKind.Null ? null : CiSpeedCommand.Text(author, "login", true);
                var draft = Field(row, "isDraft", JsonValueKind.True, JsonValueKind.False).GetBoolean();
                var mergeable = CiSpeedCommand.Text(row, "mergeable", true);
                if (mergeable is not ("MERGEABLE" or "CONFLICTING" or "UNKNOWN"))
                    throw new FormatException("Open-PR telemetry has invalid mergeability.");
                var auto = Field(row, "autoMergeRequest", JsonValueKind.Object, JsonValueKind.Null);
                var labels = Field(row, "labels", JsonValueKind.Object);
                var partial = Field(Field(labels, "pageInfo", JsonValueKind.Object), "hasNextPage",
                    JsonValueKind.True, JsonValueKind.False).GetBoolean();
                var names = Field(labels, "nodes", JsonValueKind.Array);
                if (names.GetArrayLength() > 100)
                    throw new FormatException("Open-PR telemetry labels exceed their page bound.");
                var held = names.EnumerateArray().Select(label => CiSpeedCommand.Text(label, "name", true)!)
                    .ToArray().Contains("hold", StringComparer.OrdinalIgnoreCase);
                if (login is null) { authorsKnown = false; continue; }
                if (string.Equals(login, excluded, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(login + "[bot]", excluded, StringComparison.OrdinalIgnoreCase)) continue;
                agents++;
                conflictsKnown &= mergeable != "UNKNOWN";
                if (mergeable == "CONFLICTING") conflicts++;
                labelsKnown &= draft || held || !partial;
                if (!draft && !held)
                {
                    ready++;
                    if (auto.ValueKind == JsonValueKind.Object) armed++;
                }
            }
            int? Count(int value, bool known = true) => !truncated && authorsKnown && known ? value : null;
            output.WriteLine(JsonSerializer.Serialize(new
            {
                repo,
                generated_at_utc = stamp.ToUniversalTime(),
                excluded_author = excluded,
                truncated,
                open_prs = truncated ? (int?)null : rows.GetArrayLength(),
                open_agent_prs = Count(agents),
                open_agent_ready_not_held = Count(ready, labelsKnown),
                ready_with_auto_merge_armed = Count(armed, labelsKnown),
                open_agent_prs_conflicting = Count(conflicts, conflictsKnown)
            }));
            return 0;
        }
        catch (JsonException e) { throw new FormatException("Invalid open-PR telemetry snapshot JSON.", e); }
    }

    static JsonDocument Capture(IGitHub github, string repo, DateTimeOffset now)
    {
        var parts = repo.Split('/');
        var variables = new Dictionary<string, object> { ["owner"] = parts[0], ["name"] = parts[1] };
        var rows = new List<JsonElement>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var truncated = false;
        int? total = null;
        for (var index = 0; ; index++)
        {
            using var response = github.GraphQL(Query, variables);
            var repository = Field(Field(response.RootElement, "data", JsonValueKind.Object), "repository", JsonValueKind.Object);
            if (!string.Equals(CiSpeedCommand.Text(repository, "nameWithOwner", true), repo, StringComparison.OrdinalIgnoreCase))
                throw new FormatException("Open-PR telemetry returned another repository.");
            var pulls = Field(repository, "pullRequests", JsonValueKind.Object);
            if (!Field(pulls, "totalCount", JsonValueKind.Number).TryGetInt32(out var count) || count < 0)
                throw new FormatException("Open-PR telemetry total count is invalid.");
            truncated |= total is not null && total != count;
            total = count;
            var nodes = Field(pulls, "nodes", JsonValueKind.Array);
            if (nodes.GetArrayLength() > 100)
                throw new FormatException("Open-PR telemetry page exceeds its bound.");
            rows.AddRange(nodes.EnumerateArray().Select(node => node.Clone()));
            var page = Field(pulls, "pageInfo", JsonValueKind.Object);
            var more = Field(page, "hasNextPage", JsonValueKind.True, JsonValueKind.False).GetBoolean();
            if (more && (nodes.GetArrayLength() == 0
                || !cursors.Add(CiSpeedCommand.Text(page, "endCursor", true)!)))
                throw new FormatException("Open-PR telemetry pagination made no progress.");
            if (!more || rows.Count >= Limit || index == 2)
            {
                truncated |= more || rows.Count != count || rows.Count == Limit;
                break;
            }
            variables["cursor"] = CiSpeedCommand.Text(page, "endCursor", true)!;
        }
        return JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            repo,
            generated_at_utc = now,
            truncated,
            pull_requests = rows
        }));
    }

    static JsonElement Field(JsonElement item, string name, params JsonValueKind[] kinds)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(name, out var value)
            || !kinds.Contains(value.ValueKind))
            throw new FormatException($"Open-PR telemetry requires valid {name}.");
        return value;
    }
}
