using System.Text.Json;
using System.Text.RegularExpressions;
using static AgentBridge.Quality.MainRed;

namespace AgentBridge.Quality;

// Reads only: Select/Evaluate retain decision ownership; no command or publication is registered here.
sealed class MainRedEvidence
{
    readonly IGitHub github;
    readonly string repository, prefix;
    readonly TextWriter warnings;
    Run[] recent = [];
    readonly List<Run> attempts = [];

    internal MainRedEvidence(IGitHub github, string repository, TextWriter warnings)
    {
        if (!Regex.IsMatch(repository, @"\A[\w.-]+/[\w.-]+\z")) throw new ArgumentException("Give owner/repository.");
        this.github = github;
        this.repository = repository;
        prefix = $"repos/{repository}/";
        this.warnings = warnings;
    }

    JsonElement Read(string path)
    {
        using var document = github.Rest(prefix + path);
        return document.RootElement.Clone();
    }
    static string Text(JsonElement item, string key) => item.GetProperty(key).GetString() ?? "";
    static string Author(JsonElement item) => item.GetProperty("user") is { ValueKind: JsonValueKind.Object } user ? Text(user, "login") : "";
    static bool Same(string? left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    internal static Run ParseRun(JsonElement r) => new(r.GetProperty("id").GetInt64(), r.GetProperty("run_number").GetInt64(),
        r.GetProperty("run_attempt").GetInt32(), r.GetProperty("conclusion").GetString(), Text(r, "head_sha"), Text(r, "status"),
        Text(r, "path"), Text(r, "event"), Text(r, "head_branch"),
        r.GetProperty("head_repository") is { ValueKind: JsonValueKind.Object } repo ? Text(repo, "full_name") : "");

    internal Run ReadRun(long id, int? attempt = null)
    {
        if (id <= 0 || attempt is <= 0) throw new ArgumentOutOfRangeException(nameof(id), "Give a positive run and attempt.");
        var run = ParseRun(Read($"actions/runs/{id}" + (attempt is null ? "" : $"/attempts/{attempt}")));
        if (run.Id != id || attempt is not null && run.Attempt != attempt)
            throw new InvalidOperationException("CI run/attempt does not match the requested evidence.");
        return run;
    }

    internal MainRed.Selection Select(Run trigger)
    {
        recent = Read("actions/workflows/ci.yml/runs?branch=main&event=push&per_page=100")
            .GetProperty("workflow_runs").EnumerateArray().Select(ParseRun).ToArray();
        while (true)
        {
            var selection = MainRed.Select(trigger, repository, recent, attempts);
            if (selection.MissingAttempt is not { } missing) return selection;
            attempts.Add(ReadRun(missing.Id, missing.Attempt));
        }
    }

    internal Run? GreenBefore(Run run)
    {
        foreach (var r in recent.Append(run).Where(r => MainPush(r, repository)).GroupBy(r => r.Id).Select(g => g.MaxBy(r => r.Attempt)!)
            .Where(r => r.Number <= run.Number).OrderByDescending(r => r.Number))
            for (var n = r.Id == run.Id ? run.Attempt - 1 : r.Attempt; n >= 1; n--)
            {
                var a = attempts.Concat(recent).Append(run).FirstOrDefault(a => a.Id == r.Id && a.Attempt == n);
                if (a is null) { a = ReadRun(r.Id, n); attempts.Add(a); }
                if (Same(a.Status, "completed") && Same(a.Conclusion, "success")) return a;
            }
        return null;
    }

    List<JsonElement> Pages(string path, string? property = null)
    {
        var items = new List<JsonElement>();
        for (var page = 1; ; page++)
        {
            var answer = Read($"{path}?per_page=100&page={page}");
            var batch = (property is null ? answer : answer.GetProperty(property)).EnumerateArray().ToArray();
            items.AddRange(batch);
            if (batch.Length < 100) return items;
        }
    }

    static Issue ParseIssue(JsonElement i) => new(i.GetProperty("number").GetInt32(), Author(i), Text(i, "body"), Text(i, "state"), Text(i, "title"));
    internal IReadOnlyList<Issue> Issues(bool includeClosed) =>
        Read($"issues?labels=main-red&state={(includeClosed ? "all" : "open")}&per_page=100").EnumerateArray()
            .Where(i => !i.TryGetProperty("pull_request", out _)).Select(ParseIssue).ToArray();
    internal IReadOnlyList<Comment> Comments(int number) => Pages($"issues/{number}/comments").Select(c =>
        new Comment(Author(c), Text(c, "body"), c.GetProperty("created_at").GetDateTimeOffset(), c.TryGetProperty("id", out var id) ? id.GetInt64() : 0)).ToArray();

    internal IReadOnlyList<Job> Jobs(Run run)
    {
        var jobs = new List<Job>();
        foreach (var j in Pages($"actions/runs/{run.Id}/attempts/{run.Attempt}/jobs", "jobs")
            .Where(j => Same(Text(j, "conclusion"), "failure") || Same(Text(j, "conclusion"), "timed_out")))
        {
            var name = Text(j, "name");
            string log;
            try { log = github.RestText($"{prefix}actions/jobs/{j.GetProperty("id").GetInt64()}/logs"); }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                warnings.WriteLine("main-red: job log was unreadable; no raw error or log is published.");
                jobs.Add(new(name, Text(j, "conclusion"), [], false));
                continue;
            }
            jobs.Add(new(name, Text(j, "conclusion"), RerunKnownFlakesCommand.FailedTests(log)));
        }
        return jobs;
    }

    internal Evidence Gather(Run run, Run? recovery, string catalogPath)
    {
        var evidence = new Evidence();
        while (true)
        {
            var plan = MainRed.Evaluate(run, repository, recovery, evidence);
            switch (plan.Step)
            {
                case Step.Issues: evidence = evidence with { Issues = Issues(!Same(run.Conclusion, "success")) }; break;
                case Step.Comments: evidence = evidence with { Comments = Comments(plan.Issue!.Number) }; break;
                case Step.Jobs: evidence = evidence with { Jobs = Jobs(run), Tiers = Tiers(catalogPath) }; break;
                default: return evidence;
            }
        }
    }

    internal IReadOnlyList<Issue>? FlakyIssues()
    {
        try
        {
            var items = Read("issues?labels=flaky&state=open&per_page=100");
            if (items.GetArrayLength() >= 100)
            {
                warnings.WriteLine("main-red: flaky issue page is full; coverage is unknown.");
                return null;
            }
            return items.EnumerateArray().Where(i => !i.TryGetProperty("pull_request", out _)).Select(ParseIssue).ToArray();
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or System.ComponentModel.Win32Exception)
        { warnings.WriteLine("main-red: flaky issues unreadable; coverage is unknown."); return null; }
    }

    internal IReadOnlyList<Suite> Tiers(string path)
    {
        string yaml;
        try { yaml = File.ReadAllText(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { warnings.WriteLine("main-red: cannot read the tier catalog; every failed job stays blocking."); return []; }
        // Keep the legacy conservative flow-list grammar, not the catalog selector's stricter schema.
        var jobs = new HashSet<string>(StringComparer.Ordinal);
        string? tier = null;
        string[] names = [];
        foreach (var line in Regex.Split(yaml, @"\r?\n").Append("end:"))
        {
            if (Regex.IsMatch(line, @"^(\S|  - )"))
            {
                if (Same(tier, "post-merge")) jobs.UnionWith(names);
                tier = null; names = [];
            }
            var match = Regex.Match(line, @"^    tier:\s*([\w-]+)\s*(#.*)?$", RegexOptions.IgnoreCase);
            if (match.Success) tier = match.Groups[1].Value;
            else
            {
                match = Regex.Match(line, @"^    tier_jobs:\s*\[([^\]]*)\]\s*(#.*)?$", RegexOptions.IgnoreCase);
                if (match.Success) names = Regex.Matches(match.Groups[1].Value, "'([^']*)'|\"([^\"]*)\"|([^,'\"]+)")
                    .SelectMany(m => m.Groups.Cast<Group>().Skip(1).Where(g => g.Success).Select(g => g.Value.Trim())).Where(n => n.Length > 0).ToArray();
            }
        }
        return [new() { Tier = "post-merge", TierJobs = jobs.ToList() }];
    }

    internal static string? TestFamily(string test)
    {
        var match = Regex.Match(test, @"^(?:[\w.-]+/)*([\w-]+\.spec\.mjs):\d+$");
        if (match.Success) return match.Groups[1].Value;
        var parts = test.Split('.');
        return !test.Contains(':') && parts.Length >= 2 && Regex.IsMatch(parts[^2], @"^[A-Za-z_]\w*$") ? parts[^2] : null;
    }
    internal static IReadOnlySet<string> EntryTests(string entry)
    {
        var tests = new HashSet<string>(StringComparer.Ordinal);
        var inJob = false;
        foreach (var line in Regex.Split(entry, @"\r?\n"))
        {
            if (line == "```") { if (inJob) break; continue; }
            if (Regex.IsMatch(line, @"^Job( \(post-merge-tier\))?: ")) { inJob = true; continue; }
            if (inJob && Regex.IsMatch(line, @"^  \S") && line[2..] is not ("no test name was found" or "log was unreadable"))
                tests.Add(line[2..]);
        }
        return tests;
    }
    internal static IEnumerable<string> EntryBodies(Issue? issue, IReadOnlyList<Comment> comments) =>
        new[] { issue?.Body }.Concat(comments.Select(c => c.Body)).OfType<string>().Where(b => b.Length > 0);
    internal static string SafeText(string text, int max = 300)
    {
        var clean = Regex.Replace(text.Replace("@", "[at]").Replace('`', '\'').Replace('|', '/'), @"\p{C}", "");
        clean = Regex.Replace(clean, @"[&\\\[\]()*_!<>~]", m => $"&#{(int)m.Value[0]};");
        return clean.Length > max ? clean[..max] + " [truncated]" : clean;
    }
}
