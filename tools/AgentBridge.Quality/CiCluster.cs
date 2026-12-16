using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace AgentBridge.Quality;

/// <summary>
/// The shared-failure detector's first slice, C1a (quality/README.md §5, "CI clusters"). GraphQL pages of the open pull
/// requests give the non-draft, auto-merge-armed ones and their head's failed product shards; each failed shard's
/// <c>test-hang-OS-K</c> artifact (sanitized TRX) names its failed tests. A test failing on two or more armed PRs inside
/// the window is a cluster, classified against main's newest completed ci.yml push runs: MAIN-RED, PR-LOCAL or UNKNOWN.
/// It only reads and reports: a summary table, one line per cluster, and with --out a JSON file. Every read is bounded
/// (calls, downloads, bytes); read failures warn and exit 0. Issues, comments and reruns come later.
/// </summary>
static partial class CiCluster
{
    const string Usage = """
          ci-cluster [--repository OWNER/REPO] [--hours 3] [--out FILE]
              Report tests failing on two or more auto-merge-armed pull requests' product
              shards in the last HOURS, each classified MAIN-RED, PR-LOCAL or UNKNOWN against
              main's newest 10 CI push runs. Read only; read failures warn and exit 0.
        """;
    internal const int MaxDownloads = 40, MainRuns = 10, MaxCalls = 150, MaxPrPages = 5, MaxContextPages = 5, MaxEntries = 200;
    internal const long MaxArtifactBytes = 25L << 20, MaxEntryBytes = 50L << 20, MaxTotalBytes = 100L << 20;
    const string Trx = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
    const string Checks = "pageInfo{hasNextPage endCursor} nodes{__typename ... on CheckRun{name conclusion completedAt detailsUrl}}";
    const string PrQuery = "query($owner:String!,$name:String!,$after:String){repository(owner:$owner,name:$name){pullRequests(states:OPEN,first:100,after:$after,orderBy:{field:UPDATED_AT,direction:DESC}){"
        + "pageInfo{hasNextPage endCursor} nodes{number isDraft autoMergeRequest{enabledAt} headRefOid commits(last:1){nodes{commit{oid "
        + "statusCheckRollup{id contexts(first:100){" + Checks + "}}}}}}}}}";
    const string ContextQuery = "query($id:ID!,$after:String){node(id:$id){... on StatusCheckRollup{contexts(first:100,after:$after){" + Checks + "}}}}";

    internal sealed record Failure(int Pr, string Head, string Os, int Shard, long Run, long Job, DateTimeOffset CompletedAt);
    internal sealed record Cluster(string Test, string Class, IReadOnlyList<Failure> Failures, long? MainRun, DateTimeOffset FirstSeen);
    sealed record MainRun(long Id, string Sha, string Conclusion, DateTimeOffset Created);
    sealed record Artifact(long Id, long Size);

    /// <summary>One invocation's reads: the call budget, both download caps, the inflated-byte cap, and what went unread.</summary>
    sealed class Session(string repository, Func<IReadOnlyList<string>, string> gh, Func<string, byte[]> download)
    {
        public string Repository { get; } = repository;
        public List<string> Warnings { get; } = [];
        public List<string> Incomplete { get; } = [];
        readonly StrongBox<long> inflated = new();
        int calls, prLeft = MaxDownloads, mainLeft = MaxDownloads;

        public string Gh(params string[] args)
        {
            if (++calls > MaxCalls)
            {
                if (calls == MaxCalls + 1) Incomplete.Add($"the {MaxCalls}-call budget was spent");
                throw new InvalidOperationException($"the {MaxCalls}-call budget is spent");
            }
            return gh(args);
        }

        public JsonElement Graph(string query, params string[] variables)
        {
            var root = JsonSerializer.Deserialize<JsonElement>(Gh(["api", "graphql", "-f", $"query={query}", .. variables]));
            if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
                throw new InvalidDataException($"GraphQL answered with errors: {errors}");
            return root.GetProperty("data");
        }

        /// <summary>An artifact's test outcomes, or null when it's over a limit or unreadable: warned and recorded as unread.</summary>
        public Dictionary<string, string>? Read(Artifact artifact, string what, bool main)
        {
            if ((main ? mainLeft : prLeft) <= 0) { Incomplete.Add($"{what} not read (past the {MaxDownloads}-download cap)"); return null; }
            try
            {
                if (artifact.Size > MaxArtifactBytes) throw new InvalidDataException($"it lists {artifact.Size} bytes, over {MaxArtifactBytes}");
                if (main) mainLeft--; else prLeft--;
                var zip = download($"repos/{Repository}/actions/artifacts/{artifact.Id}/zip");
                if (zip.LongLength > MaxArtifactBytes) throw new InvalidDataException($"the download is over {MaxArtifactBytes} bytes");
                return Outcomes(zip, inflated);
            }
            catch (Exception e) when (IsReadFailure(e))
            {
                Warnings.Add($"{what} not read ({e.Message}).");
                Incomplete.Add($"{what} not read");
                return null;
            }
        }
    }

    [QualityCommand("ci-cluster", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) =>
        Run(args, output, RerunKnownFlakesCommand.ExecuteGh, Download, Environment.GetEnvironmentVariable, () => DateTimeOffset.UtcNow);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<IReadOnlyList<string>, string> gh,
        Func<string, byte[]> download, Func<string, string?> env, Func<DateTimeOffset> now)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        string repository = env("GITHUB_REPOSITORY") ?? "", outFile = "";
        var hours = 3;
        try
        {
            for (var i = 0; i < args.Count; i += 2)
            {
                var value = i + 1 < args.Count ? args[i + 1] : throw new ArgumentException($"{args[i]} needs a value.");
                switch (args[i])
                {
                    case "--repository": repository = value; break;
                    case "--out": outFile = value; break;
                    case "--hours" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out hours) && hours is >= 1 and <= 24: break;
                    case "--hours": throw new ArgumentException("--hours must be a whole number from 1 to 24.");
                    default: throw new ArgumentException($"Unknown option {args[i]}.");
                }
            }
            if (!RepositoryPattern().IsMatch(repository)) throw new ArgumentException("Give --repository OWNER/REPO (or GITHUB_REPOSITORY).");
        }
        catch (ArgumentException e) { output.WriteLine($"ci-cluster: {Plain(e.Message)}"); return 1; }

        var at = now();
        var s = new Session(repository, gh, download);
        IReadOnlyList<Cluster> clusters = [];
        try { clusters = Classify(Group(FailedTests(Failures(s, at - TimeSpan.FromHours(hours)), s)), s); }
        catch (Exception e) when (IsReadFailure(e)) { s.Warnings.Add($"couldn't read the armed pull requests ({e.Message})."); }

        foreach (var warning in s.Warnings) output.WriteLine($"::warning::ci-cluster: {Plain(warning)}");
        foreach (var c in clusters)
            output.WriteLine($"ci-cluster: {c.Class} {Plain(c.Test)} on PRs {string.Join(", ", c.Failures.Select(f => $"#{f.Pr}").Distinct())}"
                + (c.MainRun is { } run ? $"; main run {run}" : "") + $"; first seen {Stamp(c.FirstSeen)}.");
        if (clusters.Count == 0) output.WriteLine($"ci-cluster: no test failed on two or more armed pull requests in the last {hours} h.");
        if (s.Incomplete.Count > 0) output.WriteLine($"ci-cluster: coverage incomplete: {Plain(string.Join("; ", s.Incomplete))}.");
        try
        {
            if (env("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary) File.AppendAllText(summary, Summary(repository, hours, clusters, s.Incomplete));
            if (outFile.Length > 0) File.WriteAllText(outFile, Json(repository, hours, at, clusters, s));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { output.WriteLine($"::warning::ci-cluster: couldn't write the summary or --out ({Plain(e.Message)})."); }
        return 0;
    }

    static bool IsReadFailure(Exception e) => e is InvalidOperationException or JsonException or IOException or InvalidDataException
        or KeyNotFoundException or FormatException or XmlException or System.ComponentModel.Win32Exception;

    static bool More(JsonElement connection, out string after)
    {
        var page = connection.GetProperty("pageInfo");
        after = page.GetProperty("endCursor").GetString() ?? "";
        return page.GetProperty("hasNextPage").GetBoolean() && after.Length > 0;
    }

    /// <summary>Failed <c>product (OS, K/N)</c> checks on the head of each open, non-draft, armed PR, completed since <paramref name="since"/>.</summary>
    static List<Failure> Failures(Session s, DateTimeOffset since)
    {
        var list = new List<Failure>();
        var (owner, name) = (s.Repository.Split('/')[0], s.Repository.Split('/')[1]);
        var after = "";
        for (var page = 1; ; page++)
        {
            var prs = s.Graph(PrQuery, ["-f", $"owner={owner}", "-f", $"name={name}", .. after.Length > 0 ? new[] { "-f", $"after={after}" } : []])
                .GetProperty("repository").GetProperty("pullRequests");
            foreach (var pr in prs.GetProperty("nodes").EnumerateArray())
            {
                if (pr.GetProperty("isDraft").GetBoolean() || pr.GetProperty("autoMergeRequest").ValueKind == JsonValueKind.Null) continue;
                var (number, head) = (pr.GetProperty("number").GetInt32(), pr.GetProperty("headRefOid").GetString() ?? "");
                foreach (var commit in pr.GetProperty("commits").GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("commit")))
                {
                    if (commit.GetProperty("oid").GetString() != head || commit.GetProperty("statusCheckRollup") is not { ValueKind: JsonValueKind.Object } rollup) continue;
                    var contexts = rollup.GetProperty("contexts");
                    for (var cp = 1; ; cp++)
                    {
                        Collect(contexts, number, head, since, list);
                        if (!More(contexts, out var next)) break;
                        if (cp == MaxContextPages) { s.Incomplete.Add($"PR #{number}'s checks past {MaxContextPages * 100}"); break; }
                        contexts = s.Graph(ContextQuery, "-f", $"id={rollup.GetProperty("id").GetString()}", "-f", $"after={next}").GetProperty("node").GetProperty("contexts");
                    }
                }
            }
            if (!More(prs, out after)) break;
            if (page == MaxPrPages) { s.Incomplete.Add($"open pull requests past {MaxPrPages * 100}"); break; }
        }
        return list;
    }

    static void Collect(JsonElement contexts, int pr, string head, DateTimeOffset since, List<Failure> list)
    {
        foreach (var check in contexts.GetProperty("nodes").EnumerateArray())
        {
            if (!check.TryGetProperty("name", out var name) || check.GetProperty("conclusion").GetString() != "FAILURE") continue;
            var shard = ShardPattern().Match(name.GetString() ?? "");
            var url = RunUrlPattern().Match(check.GetProperty("detailsUrl").GetString() ?? "");
            if (!shard.Success || !url.Success || check.GetProperty("completedAt").GetString() is not { } done) continue;
            var completed = DateTimeOffset.Parse(done, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
            if (completed >= since)
                list.Add(new(pr, head, shard.Groups["os"].Value, int.Parse(shard.Groups["k"].Value, CultureInfo.InvariantCulture),
                    long.Parse(url.Groups["run"].Value, CultureInfo.InvariantCulture), long.Parse(url.Groups["job"].Value, CultureInfo.InvariantCulture), completed));
        }
    }

    /// <summary>Each failure with the failed test names in its shard's <c>test-hang-OS-K</c> artifact; missing or expired gives none.</summary>
    static List<(Failure Failure, string Test)> FailedTests(List<Failure> failures, Session s)
    {
        var lists = new Dictionary<long, Dictionary<string, Artifact>>();
        var named = new List<(Failure, string)>();
        foreach (var f in failures)
        {
            try
            {
                if (!lists.TryGetValue(f.Run, out var list)) lists[f.Run] = list = Artifacts(s.Gh("api", $"repos/{s.Repository}/actions/runs/{f.Run}/artifacts?per_page=100"));
                var artifact = $"test-hang-{f.Os}-{f.Shard}";
                if (list.TryGetValue(artifact, out var a) && s.Read(a, $"PR #{f.Pr} run {f.Run} {artifact}", main: false) is { } results)
                    named.AddRange(results.Where(r => r.Value == "Failed").Select(r => (f, r.Key)));
            }
            catch (Exception e) when (IsReadFailure(e)) { s.Warnings.Add($"PR #{f.Pr} run {f.Run}'s artifacts unreadable ({e.Message})."); }
        }
        return named;
    }

    /// <summary>A test failing on two or more distinct PRs, with its failures, oldest first.</summary>
    internal static IReadOnlyList<(string Test, IReadOnlyList<Failure> Failures)> Group(IEnumerable<(Failure Failure, string Test)> named) =>
        [.. named.GroupBy(n => n.Test, StringComparer.Ordinal)
            .Select(g => (Test: g.Key, Failures: (IReadOnlyList<Failure>)[.. g.Select(n => n.Failure).Distinct().OrderBy(f => f.CompletedAt)]))
            .Where(g => g.Failures.Select(f => f.Pr).Distinct().Count() >= 2).OrderBy(g => g.Test, StringComparer.Ordinal)];

    /// <summary>
    /// Walk main's newest completed push runs, newest first. In each run a test's outcome is its worst across every shard
    /// (every shard's coverage TRX is read, a failure kept beside a passing retry in a green run counting as non-green),
    /// and Incomplete when a read was capped, too large or failed, or a failed product shard left no artifact. The newest
    /// run with the test decides MAIN-RED when it failed there; any
    /// other non-green or incomplete result there or after a pass is UNKNOWN, never walked past. A pass is PR-LOCAL only in
    /// a run created before the cluster's newest PR failure whose commit is an ancestor of every clustered PR's head (the
    /// compare API, once per commit and head); otherwise the walk goes on to older runs. Not resolved within 10 runs: UNKNOWN.
    /// </summary>
    static IReadOnlyList<Cluster> Classify(IReadOnlyList<(string Test, IReadOnlyList<Failure> Failures)> groups, Session s)
    {
        var verdict = new Dictionary<string, (string Class, long? Run)>(StringComparer.Ordinal);
        var passed = new Dictionary<string, long>(StringComparer.Ordinal);
        var ancestry = new Dictionary<(string, string), bool>();
        bool Contains(string sha, string head)
        {
            if (ancestry.TryGetValue((sha, head), out var known)) return known;
            try { known = s.Gh("api", $"repos/{s.Repository}/compare/{sha}...{head}", "--jq", ".status").Trim() is "ahead" or "identical"; }
            catch (Exception e) when (IsReadFailure(e)) { s.Warnings.Add($"couldn't compare {sha} with {head} ({e.Message})."); known = false; }
            return ancestry[(sha, head)] = known;
        }
        if (groups.Count > 0)
        {
            try
            {
                foreach (var run in MainRunsPage(s.Gh("api", $"repos/{s.Repository}/actions/workflows/ci.yml/runs?branch=main&event=push&status=completed&per_page={MainRuns}")))
                {
                    var open = groups.Where(g => !verdict.ContainsKey(g.Test)).ToList();
                    if (open.Count == 0) break;
                    var seen = RunOutcomes(run, open, s);
                    foreach (var g in open)
                    {
                        if (!seen.TryGetValue(g.Test, out var outcome)) continue;
                        if (outcome != "Passed") { verdict[g.Test] = (outcome == "Failed" && !passed.ContainsKey(g.Test) ? "MAIN-RED" : "UNKNOWN", run.Id); continue; }
                        passed.TryAdd(g.Test, run.Id);
                        if (run.Created < g.Failures.Max(f => f.CompletedAt) && g.Failures.Select(f => f.Head).Distinct().All(h => Contains(run.Sha, h)))
                            verdict[g.Test] = ("PR-LOCAL", run.Id);
                    }
                }
            }
            catch (Exception e) when (IsReadFailure(e)) { s.Warnings.Add($"couldn't read main's runs ({e.Message})."); }
        }
        return [.. groups.Select(g => verdict.TryGetValue(g.Test, out var v) ? new Cluster(g.Test, v.Class, g.Failures, v.Run, g.Failures[0].CompletedAt)
            : new Cluster(g.Test, "UNKNOWN", g.Failures, passed.TryGetValue(g.Test, out var r) ? r : null, g.Failures[0].CompletedAt))];
    }

    /// <summary>Each open test's worst outcome in one main run, "Incomplete" when the run's reads can't rule a failure out.</summary>
    static Dictionary<string, string> RunOutcomes(MainRun run, List<(string Test, IReadOnlyList<Failure> Failures)> open, Session s)
    {
        var artifacts = Artifacts(s.Gh("api", $"repos/{s.Repository}/actions/runs/{run.Id}/artifacts?per_page=100"));
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var complete = true;
        bool Take(string name)
        {
            if (s.Read(artifacts[name], $"main run {run.Id} {name}", main: true) is not { } outcomes) return complete = false;
            foreach (var g in open)
                if (outcomes.TryGetValue(g.Test, out var o)) result[g.Test] = Worse(result.GetValueOrDefault(g.Test), o);
            return true;
        }
        // Every shard's results, so a pass on one platform can't hide a failure on another: each coverage TRX (passed and
        // failed), and test-hang where a shard has no coverage. A failed run's failed shards must have left one of them.
        if (run.Conclusion != "success" && Unaccounted(run, artifacts, s)) complete = false;
        foreach (var name in artifacts.Keys.Where(n => n.StartsWith("coverage-", StringComparison.Ordinal)
                || (n.StartsWith("test-hang-", StringComparison.Ordinal) && !artifacts.ContainsKey("coverage-" + n["test-hang-".Length..])))
            .Order(StringComparer.Ordinal))
            if (!complete || !Take(name)) break;
        // A failure kept beside a passing retry (product-test-retry's known flake) left the run green; it isn't a pass, nor main red.
        foreach (var g in open)
            if (run.Conclusion == "success" && result.GetValueOrDefault(g.Test) == "Failed") result[g.Test] = "Retried";
        if (!complete)
            foreach (var g in open)
                if (result.GetValueOrDefault(g.Test) is null or "Passed") result[g.Test] = "Incomplete";
        return result;
    }

    /// <summary>Whether a product shard of the run failed (or wasn't seen) without a test-hang or coverage artifact that would name its failures.</summary>
    static bool Unaccounted(MainRun run, Dictionary<string, Artifact> artifacts, Session s)
    {
        var page = JsonSerializer.Deserialize<JsonElement>(s.Gh("api", $"repos/{s.Repository}/actions/runs/{run.Id}/jobs?filter=latest&per_page=100"));
        var jobs = page.GetProperty("jobs");
        if (page.GetProperty("total_count").GetInt32() > jobs.GetArrayLength()) return true;
        foreach (var job in jobs.EnumerateArray())
        {
            var name = job.GetProperty("name").GetString() ?? "";
            if (!name.StartsWith("product (", StringComparison.Ordinal) || job.GetProperty("conclusion").GetString() is "success" or "skipped") continue;
            var shard = ShardPattern().Match(name);
            var key = shard.Success ? $"{shard.Groups["os"].Value}-{shard.Groups["k"].Value}" : name["product (".Length..^1] + "-1";
            if (!artifacts.ContainsKey("test-hang-" + key) && !artifacts.ContainsKey("coverage-" + key))
                return true;
        }
        return false;
    }

    static IEnumerable<MainRun> MainRunsPage(string json) =>
        [.. JsonSerializer.Deserialize<JsonElement>(json).GetProperty("workflow_runs").EnumerateArray()
            .Select(r => new MainRun(r.GetProperty("id").GetInt64(), r.GetProperty("head_sha").GetString() ?? "", r.GetProperty("conclusion").GetString() ?? "",
                r.GetProperty("created_at").GetDateTimeOffset()))
            .OrderByDescending(r => r.Created).Take(MainRuns)];

    static Dictionary<string, Artifact> Artifacts(string json)
    {
        var named = new Dictionary<string, Artifact>(StringComparer.Ordinal);
        foreach (var a in JsonSerializer.Deserialize<JsonElement>(json).GetProperty("artifacts").EnumerateArray().Where(a => !a.GetProperty("expired").GetBoolean()))
            named.TryAdd(a.GetProperty("name").GetString() ?? "", new(a.GetProperty("id").GetInt64(), a.TryGetProperty("size_in_bytes", out var size) ? size.GetInt64() : 0));
        return named;
    }

    static int Rank(string? outcome) => outcome switch { null => 0, "Passed" => 1, "Failed" => 3, _ => 2 };
    static string Worse(string? a, string b) => Rank(a) >= Rank(b) ? a! : b;

    internal static Dictionary<string, string> Outcomes(byte[] zip) => Outcomes(zip, new StrongBox<long>());

    /// <summary>
    /// Each test's worst outcome across a zip's .trx entries, read in memory and streamed through XmlReader: Passed, Failed,
    /// or another non-green outcome (Timeout, Error, Aborted...); NotExecuted is ignored. Over <see cref="MaxEntries"/>
    /// entries, an entry inflating past <see cref="MaxEntryBytes"/> or the invocation past <see cref="MaxTotalBytes"/> throws.
    /// </summary>
    static Dictionary<string, string> Outcomes(byte[] zip, StrongBox<long> inflated)
    {
        var outcomes = new Dictionary<string, string>(StringComparer.Ordinal);
        using var archive = new ZipArchive(new MemoryStream(zip, writable: false), ZipArchiveMode.Read);
        if (archive.Entries.Count > MaxEntries) throw new InvalidDataException($"the zip has over {MaxEntries} entries");
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxEntryBytes };
        foreach (var entry in archive.Entries.Where(e => e.FullName.EndsWith(".trx", StringComparison.OrdinalIgnoreCase)))
        {
            using var reader = XmlReader.Create(new Bounded(entry.Open(), inflated), settings);
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "UnitTestResult" || reader.NamespaceURI != Trx) continue;
                var (name, outcome) = (reader.GetAttribute("testName") ?? "", reader.GetAttribute("outcome") ?? "");
                if (name.Length > 0 && outcome is not ("" or "NotExecuted")) outcomes[name] = Worse(outcomes.GetValueOrDefault(name), outcome);
            }
        }
        return outcomes;
    }

    sealed class Bounded(Stream inner, StrongBox<long> total) : Stream
    {
        long read;
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = inner.Read(buffer, offset, count);
            read += n;
            total.Value += n;
            if (read > MaxEntryBytes || total.Value > MaxTotalBytes)
                throw new InvalidDataException($"a TRX entry inflates past {MaxEntryBytes} bytes, or this run's past {MaxTotalBytes}");
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }

    static byte[] Download(string path)
    {
        var start = new ProcessStartInfo("gh") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in new[] { "api", path }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Couldn't start gh.");
        var error = process.StandardError.ReadToEndAsync();
        using var bytes = new MemoryStream();
        var buffer = new byte[81920];
        try
        {
            for (int n; (n = process.StandardOutput.BaseStream.Read(buffer)) > 0;)
            {
                bytes.Write(buffer, 0, n);
                if (bytes.Length > MaxArtifactBytes) throw new InvalidDataException($"the download is over {MaxArtifactBytes} bytes");
            }
            process.WaitForExit();
            _ = error.GetAwaiter().GetResult();
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        if (process.ExitCode != 0) throw new InvalidOperationException($"gh api {path} failed ({process.ExitCode}).");
        return bytes.ToArray();
    }

    static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    /// <summary>Untrusted text on one console line: no control characters, so no line can start a workflow command, no "::", no "##[" or "##vso[".</summary>
    internal static string Plain(string text)
    {
        var line = LegacyCommandPattern().Replace(ControlPattern().Replace(text, " ").Replace("::", ": :", StringComparison.Ordinal), "# #");
        return line.Length > 300 ? line[..300] + "..." : line;
    }

    /// <summary>Untrusted text in a markdown table cell: HTML-encoded, with no pipe, backtick, link bracket, backslash or @-mention.</summary>
    internal static string Cell(string text) => WebUtility.HtmlEncode(Plain(text)).Replace("\\", "&#92;", StringComparison.Ordinal)
        .Replace("|", "&#124;", StringComparison.Ordinal).Replace("`", "&#96;", StringComparison.Ordinal).Replace("@", "&#64;", StringComparison.Ordinal)
        .Replace("[", "&#91;", StringComparison.Ordinal).Replace("]", "&#93;", StringComparison.Ordinal);

    static string Summary(string repository, int hours, IReadOnlyList<Cluster> clusters, IReadOnlyList<string> incomplete)
    {
        var text = new StringBuilder($"### CI clusters (last {hours} h, armed pull requests)\n\n");
        if (clusters.Count == 0) text.Append("No test failed on two or more armed pull requests.\n");
        else text.Append("| Test | Class | PRs | Main evidence | First seen |\n|---|---|---|---|---|\n");
        foreach (var c in clusters)
        {
            var prs = string.Join(", ", c.Failures.Select(f => f.Pr).Distinct().Select(n => $"[#{n}](https://github.com/{repository}/pull/{n})"));
            var main = c.MainRun is { } run ? $"[run {run}](https://github.com/{repository}/actions/runs/{run})" : "none";
            text.Append(CultureInfo.InvariantCulture, $"| {Cell(c.Test)} | {c.Class} | {prs} | {main} | {Stamp(c.FirstSeen)} |\n");
        }
        if (incomplete.Count > 0) text.Append(CultureInfo.InvariantCulture, $"\n**Coverage incomplete:** {Cell(string.Join("; ", incomplete))}.\n");
        return text.Append('\n').ToString();
    }

    static string Json(string repository, int hours, DateTimeOffset at, IReadOnlyList<Cluster> clusters, Session s) =>
        JsonSerializer.Serialize(new
        {
            repository, hours, generatedAt = at, incomplete = s.Incomplete, warnings = s.Warnings,
            clusters = clusters.Select(c => new
            {
                test = c.Test, @class = c.Class, mainRun = c.MainRun, firstSeen = c.FirstSeen,
                prs = c.Failures.Select(f => f.Pr).Distinct(),
                failures = c.Failures.Select(f => new { pr = f.Pr, head = f.Head, os = f.Os, shard = f.Shard, run = f.Run, job = f.Job, completedAt = f.CompletedAt }),
            }),
        }, new JsonSerializerOptions { WriteIndented = true });

    [GeneratedRegex(@"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z")] private static partial Regex RepositoryPattern();
    [GeneratedRegex(@"\Aproduct \((?<os>[A-Za-z0-9_.-]+), (?<k>[1-9][0-9]?)/(?<n>[1-9][0-9]?)\)\z")] private static partial Regex ShardPattern();
    [GeneratedRegex(@"\Ahttps://github\.com/[^/]+/[^/]+/actions/runs/(?<run>[0-9]{1,19})/job/(?<job>[0-9]{1,19})")] private static partial Regex RunUrlPattern();
    [GeneratedRegex(@"[\p{Cc}\p{Zl}\p{Zp}]+")] private static partial Regex ControlPattern();
    // The runner matches ##[command] and ##vso[command] anywhere in a line.
    [GeneratedRegex(@"##(?=(?:vso)?\[)", RegexOptions.IgnoreCase)] private static partial Regex LegacyCommandPattern();
}
