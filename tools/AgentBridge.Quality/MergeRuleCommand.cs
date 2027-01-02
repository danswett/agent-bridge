using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using JobsRead = System.Threading.Tasks.Task<(System.Collections.Generic.List<System.Text.Json.JsonElement> Jobs, bool Unreadable)>;

namespace AgentBridge.Quality;

/// <summary>What the merge-rule command needs from GitHub, so tests can stand in for it.</summary>
interface IGitHub
{
    JsonDocument GraphQL(string query, IReadOnlyDictionary<string, object> variables);
    JsonDocument Rest(string path);
    /// <summary>A REST answer that isn't JSON, such as a job's log; only the weekly report reads one.</summary>
    string RestText(string path) => throw new NotSupportedException($"{path} can't be read as text here.");
    void PostStatus(string slug, string sha, string state, string context, string description, string? targetUrl);
}

/// <summary>
/// GitHub through the gh CLI, authenticated by GH_TOKEN in a workflow and by gh's own login locally.
/// Posts use MERGE_RULE_POST_TOKEN when it's set: the merge-rule App's token, which can post
/// statuses but not read checks (docs/merge-rule-app.md).
/// </summary>
/// <param name="exec">Runs gh: its exit code, stdout and stderr. A test hands in its own; the default starts the gh process.</param>
/// <param name="delay">Waits between transient read attempts; injectable so tests do not sleep.</param>
/// <param name="log">Logs a recovered read's attempt count.</param>
/// <param name="apiCall">Observes each transport attempt, including failed reads and posts.</param>
sealed class GhCli(Func<IReadOnlyList<string>, string?, (int Exit, string Out, string Err)>? exec = null,
    Action<TimeSpan>? delay = null, Action<string>? log = null, Action? apiCall = null) : IGitHub
{
    public static readonly GhCli Instance = new();
    readonly Func<IReadOnlyList<string>, string?, (int Exit, string Out, string Err)> run = exec ?? RunProcess;
    readonly Action<TimeSpan> wait = delay ?? Thread.Sleep;
    readonly Action<string> write = log ?? Console.Error.WriteLine;

    internal GhCli ObserveApiCalls(Action observer) => new(exec, delay, log, observer);

    public JsonDocument GraphQL(string query, IReadOnlyDictionary<string, object> variables)
    {
        var args = new List<string> { "api", "graphql", "-f", $"query={query}" };
        foreach (var (name, value) in variables)
            if (value is string[] list)
                // gh builds an array from repeated key[]=value fields.
                args.AddRange(list.SelectMany(item => new[] { "-f", $"{name}[]={item}" }));
            else
                args.AddRange(value is int n ? ["-F", $"{name}={n.ToString(CultureInfo.InvariantCulture)}"] : ["-f", $"{name}={value}"]);
        var doc = JsonDocument.Parse(Run(args, body: true));
        // GraphQL answers 200 with errors, and partial data would read as "no review", "no files".
        if (doc.RootElement.TryGetProperty("errors", out var errors) && errors.GetArrayLength() > 0)
            throw new InvalidOperationException($"GitHub's GraphQL API answered with errors: {errors}");
        return doc;
    }

    public JsonDocument Rest(string path) => JsonDocument.Parse(Run(["api", path], body: true));

    internal string RestHeaders(string path, string? etag, TimeSpan? timeout = null)
    {
        string[] args = etag is null ? ["api", "-i", path] : ["api", "-i", path, "-H", $"If-None-Match: {etag}"];
        var (exit, stdout, stderr) = exec is null && timeout is not null ? RunProcess(args, null, timeout) : run(args, null);
        // The watcher judges HTTP status itself, including gh versions that exit nonzero for 304.
        if (exit != 0 && !Regex.IsMatch(stdout, @"\AHTTP/\S+\s+\d{3}\b", RegexOptions.CultureInvariant))
            throw new InvalidOperationException($"gh api {path} failed ({exit}): {stderr.Trim()}");
        return stdout;
    }

    // A job's log holds the runner's colour codes, which newer gh versions refuse to print without
    // this flag; older ones don't know it, and print them anyway.
    public string RestText(string path)
    {
        try
        {
            return Run(["api", "--allow-escape-sequences", path]);
        }
        catch (InvalidOperationException e) when (e.Message.Contains("unknown flag", StringComparison.Ordinal))
        {
            return Run(["api", path]);
        }
    }

    public void PostStatus(string slug, string sha, string state, string context, string description, string? targetUrl)
    {
        var args = new List<string> { "api", "-X", "POST", $"repos/{slug}/statuses/{sha}", "-f", $"state={state}", "-f", $"context={context}", "-f", $"description={description}" };
        if (!string.IsNullOrEmpty(targetUrl))
            args.AddRange(["-f", $"target_url={targetUrl}"]);
        Run(args, Environment.GetEnvironmentVariable("MERGE_RULE_POST_TOKEN") is { Length: > 0 } token ? token : null);
    }

    // gh's own word for an answer that was cut short or never came: the API's response did not parse. One flaky read must not error every
    // pull request's merge-rule, so a read that gets this, or an empty body where a body is due, is asked for once more.
    static bool Truncated(int exit, string stdout, string stderr, bool body) =>
        exit != 0 ? stderr.Contains("unexpected end of JSON input", StringComparison.OrdinalIgnoreCase) || stderr.Contains("unexpected EOF", StringComparison.OrdinalIgnoreCase)
            : body && string.IsNullOrWhiteSpace(stdout);

    static readonly Regex PermanentHttp = new(@"\bHTTP (?!(?:50[0-4]|429)\b)[0-9]{3}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    static readonly Regex Transient = new(@"\bHTTP (?:50[0-4]|429)\b|\bconnection reset\b|\btimeout\b|\btimed out\b|\bEOF\b|TLS handshake|tls: handshake|context deadline exceeded|secondary rate limit",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    static readonly Regex RateLimited = new(@"rate limit|\bRATE_LIMITED\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>
    /// Whether a failed read should pass on its own: gh's own failure for a rate limit (primary, secondary or GraphQL's) or a
    /// transient error. A message built from data that was read (a record, a run) never is, nor is a permanent HTTP status.
    /// </summary>
    internal static bool Unavailable(string message) =>
        (message.StartsWith("gh ", StringComparison.Ordinal) || message.StartsWith("gh:", StringComparison.Ordinal)
            || message.StartsWith("GitHub's GraphQL API answered with errors:", StringComparison.Ordinal))
        && (RateLimited.IsMatch(message) || !PermanentHttp.IsMatch(message) && Transient.IsMatch(message));

    static readonly Regex RetryAfter = new(@"(?:^|\n)\s*Retry-After:\s*([^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    static TimeSpan Backoff(string stderr, int attempt)
    {
        var fallback = TimeSpan.FromSeconds(attempt == 1 ? 2 : 5);
        var header = RetryAfter.Match(stderr);
        if (!header.Success)
            return fallback;
        var value = header.Groups[1].Value.Trim();
        if (double.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0)
            return TimeSpan.FromSeconds(Math.Min(seconds, 30));
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
            return TimeSpan.FromSeconds(Math.Clamp((at - DateTimeOffset.UtcNow).TotalSeconds, 0, 30));
        return fallback;
    }

    // body: a read whose answer is JSON, so an empty one is a failure. A POST (a status) is never asked for again: it may have gone.
    string Run(IEnumerable<string> args, string? token = null, bool body = false)
    {
        var list = args.ToList();
        var retry = body && !list.Contains("-X", StringComparer.Ordinal);
        var attempts = 0;
        var truncatedRetryUsed = false;
        while (true)
        {
            attempts++;
            apiCall?.Invoke();
            var (exit, stdout, stderr) = run(list, token);
            var label = $"gh {string.Join(' ', list.Take(4))}";
            if (exit == 0 && !(body && string.IsNullOrWhiteSpace(stdout)))
            {
                if (attempts > 1)
                    write($"gh body read succeeded after {attempts} attempts");
                return stdout;
            }
            var truncated = Truncated(exit, stdout, stderr, body);
            if (retry && attempts < 3 && !PermanentHttp.IsMatch(stderr)
                && (truncated ? !truncatedRetryUsed : exit != 0 && Transient.IsMatch(stderr)))
            {
                if (truncated)
                    truncatedRetryUsed = true;
                if (!truncated || RetryAfter.IsMatch(stderr))
                    wait(Backoff(stderr, attempts));
                continue;
            }
            var after = attempts > 1 ? $" after {attempts} attempts" : "";
            throw new InvalidOperationException(exit == 0
                ? $"{label} returned an empty response{after}"
                : $"{label} failed ({exit}){after}: {stderr.Trim()}");
        }
    }

    internal static (int Exit, string Out, string Err) RunProcess(IReadOnlyList<string> args, string? token)
        => RunProcess(args, token, null);

    static (int Exit, string Out, string Err) RunProcess(IReadOnlyList<string> args, string? token, TimeSpan? timeout)
    {
        var elapsed = Stopwatch.StartNew();
        var start = new ProcessStartInfo("gh") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        if (token is not null)
            start.Environment["GH_TOKEN"] = token;
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Couldn't start gh.");
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEndAsync();
        if (!Task.WhenAll(stdout, stderr, process.WaitForExitAsync()).Wait(timeout is null ? Timeout.Infinite : (int)Math.Clamp(timeout.Value.TotalMilliseconds - elapsed.Elapsed.TotalMilliseconds, 0, int.MaxValue)))
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw new TimeoutException("GitHub read exceeded wake-watch deadline.");
        }
        return (process.ExitCode, stdout.Result, stderr.Result);
    }
}

/// <summary>
/// <c>merge-rule</c>: judges open pull requests into main against quality/merge-rule.yml and, with
/// --post, sets each head's `merge-rule` status (quality/README.md §4.9). Without --post it's a dry
/// run that only prints, so anyone can see what the workflow would post.
/// </summary>
static partial class MergeRuleCommand
{
    internal const string Usage = """
          merge-rule (--pr N | --sha SHA | --all) [--slug OWNER/REPO] [--config FILE]
                     [--post] [--coalesce] [--force-sweep] [--head-lock] [--target-url URL] [--summary FILE] [--allow-non-main] [--if-changed]
                     [--plan FILE] [--carry MAIN,PR,GENERATION]
              Judges open pull requests into main against quality/merge-rule.yml: those on the
              numbered one's head, those whose head is SHA, or all of them. Main's CI comes
              first: while the newest product evidence isn't green, or a newer finished run without it
              holds something, every pull request fails but one with an exempt label (main_green). Prints each verdict;
              with --post, also sets each head's merge-rule status to the worst verdict on it
              (unless the workflow already posted the same), and with --summary, appends a
              Markdown table to FILE. A dry run (no --post) changes nothing.
              The evaluator and its rules are this checkout's, so it refuses unless HEAD is
              origin/main's commit with no local changes to them: run it from a freshly
              fetched origin/main checkout, never a pull request's worktree, which would judge
              itself. --allow-non-main judges anyway, with a warning.
              --if-changed requires --all: skips a completed sweep while main and open PRs match
              its authorized marker, under an hour old. --force-sweep always judges.
              --head-lock (with --coalesce and --pr or --sha) is for a writer that holds only its own head's
              lock, not the global one: it judges that head alone, never drains, sweeps or checkpoints,
              and after posting a success reads main again, judging the head again if main changed
              meanwhile; after 3 such judgements it holds the head (pending) for a sweep instead.
              --check-stack (with --pr N, never --post) posts nothing: it judges N's native stack again now, every layer, and prints
              "stack-check: yes" only if that passes and the status poster's success on N's head names this exact
              chain of layer heads (the "Stack <fingerprint>:" its description starts with); otherwise "no" and why.
              --plan FILE (with --all, never --post) writes each open head's verdict for the main generation it
              read, and the publication manifest when that generation's checkpoint is identifiable; posts nothing.
              --carry MAIN,PR,GENERATION (with --sha COMMIT and --post) judges nothing: it records GENERATION as a pending
              checkpoint on COMMIT, the squash of PR onto MAIN, only where a sweep would record the same and COMMIT has none.
        """;

    // Two reads (#524's review, GITHUB_TOKEN's GraphQL budget): the open list without checks or
    // files, which decides every pull request it can fail; then, for those it can't, the pull
    // request again with its head's checks, and that head's files from REST. Both connections
    // report their totals, so a list cut short fails rather than passes. rateLimit is read with
    // every query, so a run can say what it cost.
    const string ChecksFields = """
            checkSuites(last: 80) { totalCount nodes {
              app { slug }
              workflowRun { databaseId event createdAt workflow { name } file { path } }
              status conclusion
              checkRuns(last: 60) { totalCount nodes { databaseId name status conclusion } }
            } }
        """;

    static string Fragment(bool checks) => """
        fragment pr on PullRequest {
          number title state isDraft baseRefName headRefOid createdAt
        """ + (checks ? " body" : "") + """

          labels(first: 100) { totalCount nodes { name } }
          reviews(last: 100) { nodes { author { __typename login } state body commit { oid } } }
          commits(last: 1) { nodes { commit {
            oid
            status { contexts { context state description createdAt targetUrl creator { login } } }
        """ + (checks ? ChecksFields : "") + """

          } } }
        }
        """;

    static string OneQuery(bool checks) => Fragment(checks) + """

        query($owner: String!, $name: String!, $number: Int!) {
          rateLimit { cost remaining }
          repository(owner: $owner, name: $name) { pullRequest(number: $number) { ...pr } }
        }
        """;

    static readonly string OpenQuery = Fragment(checks: false) + """

        query($owner: String!, $name: String!, $base: String!, $cursor: String) {
          rateLimit { cost remaining }
          repository(owner: $owner, name: $name) {
            pullRequests(states: OPEN, baseRefName: $base, first: 25, after: $cursor, orderBy: { field: CREATED_AT, direction: ASC }) {
              pageInfo { hasNextPage endCursor }
              nodes { ...pr }
            }
          }
        }
        """;

    // What a scoped run needs of the open list: which pull requests are on one head. A number and
    // a head each, so a page of a hundred costs a point, where the full list is read twenty-five
    // to a page. Every pull request on the head is then read in full, one at a time.
    static readonly string LightQuery = """
        query($owner: String!, $name: String!, $base: String!, $cursor: String) {
          rateLimit { cost remaining }
          repository(owner: $owner, name: $name) {
            pullRequests(states: OPEN, baseRefName: $base, first: 100, after: $cursor, orderBy: { field: CREATED_AT, direction: ASC }) {
              pageInfo { hasNextPage endCursor }
              nodes { number headRefOid }
            }
          }
        }
        """;

    static readonly string LightAnyBaseQuery = LightQuery.Replace("$base: String!, ", "", StringComparison.Ordinal).Replace("baseRefName: $base, ", "", StringComparison.Ordinal);

    /// <summary>One run's reads: what it cost, and each head's files, which never change, read once.</summary>
    sealed class Session(IGitHub github, MergeRuleConfig config, string slug, bool arm64Waiver)
    {
        /// <summary>The CODEX_WAIVER variable is "on" (codex_waiver); unset is off.</summary>
        public bool CodexWaiver { get; init; }
        /// <summary>The AB_CI_RELEASE_TRAIN variable is "true" (main_green.train_may_omit); unset is off.</summary>
        public bool ReleaseTrain { get; init; }
        /// <summary>The FRESHNESS_MAX_AGE_HOURS variable (default 24): the bound the freshness shadow says it would refuse over, and enforced freshness refuses over.</summary>
        public double FreshnessMaxAgeHours { get; init; } = 24;
        /// <summary>The FRESHNESS_RULE variable is "shadow" (or "on"): log the freshness line. Unset, "off" or anything else: no line and no read of main's history.</summary>
        public bool FreshnessShadow { get; init; }
        /// <summary>The FRESHNESS_RULE variable is "on": a stale or unreadable tested base fails the verdict.</summary>
        public bool FreshnessEnforce { get; init; }
        /// <summary>The MERGE_RULE_STACK_TOPS variable is "on": the top of a native stack on the base is judged, with every layer under it (StackVerdict). Off: only pull requests into the base, as before.</summary>
        public bool StackTops { get; init; }
        /// <summary>Each stack member's stack as first read in this evaluation (StackOf): what the judgement started from.</summary>
        public System.Collections.Concurrent.ConcurrentDictionary<int, StackRead> Stacks { get; } = new();
        /// <summary>Each stack layer's verdict at the head it was read at ("number@sha"), so a repeated judgement of the top reads no layer twice.</summary>
        public System.Collections.Concurrent.ConcurrentDictionary<string, (PullRequestFacts Pr, MergeVerdict? Verdict)> LayerVerdicts { get; } = new();
        /// <summary>--head-lock: the run holds only one head's lock, so it posts on no other head (a stack's top is left to the sweep).</summary>
        public bool HeadLock { get; init; }
        /// <summary>What the sweep couldn't do for stacks alone (their listing unread, a top unread): said as warnings and counted as problems, never a cut of the open list.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<(string? Sha, string Why)> StackFaults { get; } = new();
        /// <summary>Set once a sweep has read (or failed to read) the stacks listing: what any pull request the listing didn't name is taken for.</summary>
        public StackRead? Unlisted { get; set; }
        /// <summary>The time, for how long a main run has been unreadable.</summary>
        public Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;
        /// <summary>Starts one run's job-list read. A test passes one that has finished before the walk looks at it (#4704).</summary>
        public Func<Func<(List<JsonElement> Jobs, bool Unreadable)>, JobsRead> StartRead { get; init; } = OnOwnThread;
        public IGitHub GitHub { get; } = github;
        public MergeRuleConfig Config { get; } = config;
        public string Slug { get; } = slug;
        public bool Arm64Waiver { get; } = arm64Waiver;
        /// <summary>The catalog's post-merge job names (quality/README.md §4.9): shown, never counted.</summary>
        public IReadOnlySet<string> PostMerge { get; init; } = new HashSet<string>();
        public HashSet<string> MainEvidence { get; } = [];
        public HashSet<string> MainPlanFallbacks { get; } = [];
        readonly object gate = new();
        public int GraphQLPoints { get; private set; }
        public int? GraphQLRemaining { get; private set; }
        public int RestCalls { get; private set; }
        public System.Collections.Concurrent.ConcurrentDictionary<string, (List<string> Files, bool Complete, long? Whole)> FilesBySha { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<JsonElement>> CheckpointStatuses { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>main_green at each main commit judged (GreenAt), per evaluation, probes included (a commit's file never changes): a good
        /// read, or the failed reads so far.</summary>
        public System.Collections.Concurrent.ConcurrentDictionary<string, GreenRead> GreenBySha { get; init; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Main's job lists of COMPLETED runs, one read per run for the whole evaluation (#4604): each reliance hop walks main's history again from
        /// its newest run, and must not read a finished run's jobs again. A run still going is never kept (its jobs change), nor is a read that
        /// failed or found the run unreadable (RunJobsTask drops it), so the next walk reads it again. The task is lazy: it starts once, whoever asks first.
        /// </summary>
        public System.Collections.Concurrent.ConcurrentDictionary<long, Lazy<JobsRead>> RunJobs { get; } = new();

        readonly System.Collections.Concurrent.ConcurrentDictionary<string, JsonElement> restBodies = new(StringComparer.Ordinal);

        /// <summary>
        /// A REST read of main's CI whose answer the evaluation may reuse (a page of runs, a parent's runs, a plan job's annotations): kept, and
        /// served from memory, only once <paramref name="settled"/> says the answer can no longer change (the runs in it are all completed). A read
        /// that failed is not kept. The body is a copy that outlives the response.
        /// </summary>
        /// <summary>Keeps a body read once for this evaluation, settled or not, so a later RestOnce of the same path answers it unread.</summary>
        public void Keep(string path, JsonElement body) => restBodies[path] = body;

        public JsonElement RestOnce(string path, Func<JsonElement, bool> settled)
        {
            if (restBodies.TryGetValue(path, out var known)) { return known; }
            using var doc = Rest(path);
            var body = doc.RootElement.Clone();
            if (settled(body)) { restBodies[path] = body; }
            return body;
        }

        /// <summary>Main's CI, read once at the start of the run (ReadMain), so every verdict in it sees the same main.</summary>
        public MainFact Main { get; set; } = new("error", "main's CI wasn't read");

        public JsonDocument GraphQL(string query, Dictionary<string, object> variables)
        {
            var doc = GitHub.GraphQL(query, variables);
            lock (gate)
            {
                if (doc.RootElement.GetProperty("data").TryGetProperty("rateLimit", out var rate) && rate.ValueKind == JsonValueKind.Object)
                {
                    GraphQLPoints += rate.GetProperty("cost").GetInt32();
                    GraphQLRemaining = rate.GetProperty("remaining").GetInt32();
                }
                else
                    GraphQLPoints++;
            }
            return doc;
        }

        public JsonDocument Rest(string path)
        {
            lock (gate)
                RestCalls++;
            return GitHub.Rest(path);
        }

        public string Cost => $"GraphQL {GraphQLPoints} point(s){(GraphQLRemaining is { } left ? $", {left} left this hour" : "")}; REST {RestCalls} call(s)";

        public void AddCost(Session source)
        {
            lock (gate) { RestCalls += source.RestCalls; GraphQLPoints += source.GraphQLPoints; GraphQLRemaining = source.GraphQLRemaining ?? GraphQLRemaining; }
        }
    }

    /// <summary>
    /// Where the evaluator and its rules come from: the checkout's HEAD, the base branch's
    /// remote-tracking commit (null when it isn't fetched), whether the rules or the evaluator
    /// differ from HEAD in the working tree, and whether --config named rules from elsewhere.
    /// </summary>
    internal sealed record CheckoutFacts(string Head, string? BaseCommit, bool Dirty, bool OtherRules = false);

    static CheckoutFacts ReadCheckout(string baseBranch, string configPath)
    {
        var root = ChangedFiles.RepoRoot(Directory.GetCurrentDirectory());
        var otherRules = !string.Equals(Path.GetFullPath(configPath), Path.GetFullPath(Path.Combine(root, "quality", "merge-rule.yml")),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        var head = ChangedFiles.Git(root, "rev-parse", "HEAD").Trim();
        string? baseCommit;
        try
        {
            baseCommit = ChangedFiles.Git(root, "rev-parse", "--verify", "--quiet", $"refs/remotes/origin/{baseBranch}^{{commit}}").Trim();
        }
        catch (InvalidOperationException)
        {
            baseCommit = null;
        }
        var dirty = ChangedFiles.Git(root, "status", "--porcelain", "--", "quality/merge-rule.yml", "quality/catalog.yml", "tools/AgentBridge.Quality", "src/AgentBridge.Transport/ProfileFolders.cs", "src/AgentBridge.App.Core/SelfTestShard.cs").Trim().Length > 0;
        return new(head, baseCommit, dirty, otherRules);
    }

    [QualityCommand("merge-rule", Usage, 7)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output, GhCli.Instance);

    public static int Run(IReadOnlyList<string> args, TextWriter output, IGitHub github, Func<string, CheckoutFacts>? checkout = null,
        Func<DateTimeOffset>? utcNow = null, Func<string, string?>? variable = null,
        Func<Func<(List<JsonElement> Jobs, bool Unreadable)>, JobsRead>? startRead = null)
    {
        var counted = new GitHubApiCallCounter(github);
        var drainFailures = new List<Exception>();
        Exception? failure = null;
        try
        {
            var result = 0;
            var widened = false;
            bool dirty;
            // A scoped coalesced writer, head-locked or not, holds its head after HeadLockPasses judgements while main moves.
            var scoped = args.Contains("--head-lock") || args.Contains("--coalesce") && !args.Contains("--all");
            // With stack tops judged a sweep reads more, and a read that keeps failing leaves it undrained with no problem to
            // stop on: it would repeat until the job's timeout and never record its checkpoint (Dec 17: merge-rule silent for
            // seven hours; Dec 18: three test runs spun for twenty minutes on exactly this). So such a sweep is bounded.
            var bounded = args.Contains("--all") && !scoped && (variable ?? Environment.GetEnvironmentVariable)("MERGE_RULE_STACK_TOPS")?.Trim().ToLowerInvariant() == "on";
            var passes = 0;
            do
            {
                var lastPass = scoped && passes >= HeadLockPasses - 1;
                result |= RunPass(args, output, counted, checkout, utcNow, variable, startRead, drainFailures, ref widened, out dirty, lastPass);
                passes++;
                if (dirty && bounded && passes >= SweepPasses)
                {
                    // Incomplete, as a sweep with a problem ends: no checkpoint or marker was written, and the next event or cron sweeps again.
                    var gaveUp = $"the sweep was still not drained after {SweepPasses} passes; ended incomplete, with no checkpoint";
                    output.WriteLine($"::warning::merge-rule: {gaveUp}.");
                    if (args.ToList().IndexOf("--summary") is >= 0 and var at && at + 1 < args.Count)
                        File.AppendAllText(args[at + 1], $"{Environment.NewLine}merge-rule: {gaveUp}.{Environment.NewLine}");
                    return result | 1;
                }
            } while (dirty);
            return result;
        }
        catch (Exception error)
        {
            failure = error;
            throw;
        }
        finally
        {
            if (failure is not null && drainFailures.Count > 0)
                failure.Data["MergeRule drain failures"] = new AggregateException(drainFailures);
            try
            {
                foreach (var error in drainFailures)
                    output.WriteLine($"Read failures while draining merge-rule assessments: {error}");
                output.WriteLine($"GitHub API calls: {counted.Calls}.");
            }
            catch (Exception error) when (failure is not null)
            {
                failure.Data["MergeRule diagnostic output failure"] = error;
            }
        }
    }

    // Main's session as every pass and the merge step's recompute read it: the same switches, so the same evidence hashes alike.
    static Session NewSession(IGitHub github, MergeRuleConfig config, string configPath, string slug, Func<DateTimeOffset>? utcNow,
        Func<string, string?> variable, Func<Func<(List<JsonElement> Jobs, bool Unreadable)>, JobsRead>? startRead, TextWriter output, bool headLock) =>
        new(github, config, slug, config.Arm64Waiver?.Active() == true)
        {
            Now = utcNow ?? (() => DateTimeOffset.UtcNow),
            StartRead = startRead ?? OnOwnThread,
            CodexWaiver = config.CodexWaiver is { } codexWaiver && codexWaiver.Switch == "CODEX_WAIVER" && variable(codexWaiver.Switch) == "on",
            PostMerge = PostMergeJobs(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath))!, "catalog.yml"), output),
            // Case-insensitive, as ci.yml's vars.AB_CI_RELEASE_TRAIN == 'true' compares.
            ReleaseTrain = string.Equals(variable("AB_CI_RELEASE_TRAIN"), "true", StringComparison.OrdinalIgnoreCase),
            FreshnessMaxAgeHours = FreshnessMaxAge(variable("FRESHNESS_MAX_AGE_HOURS")),
            FreshnessShadow = FreshnessOn(variable("FRESHNESS_RULE")),
            FreshnessEnforce = FreshnessEnforced(variable("FRESHNESS_RULE")),
            StackTops = variable("MERGE_RULE_STACK_TOPS")?.Trim().ToLowerInvariant() == "on",
            HeadLock = headLock,
        };

    static string Generation(Session source) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(new { source.Main, Evidence = source.MainEvidence.Order(StringComparer.Ordinal) }))));

    /// <summary>
    /// Main's generation as a sweep starting now would compute it from main's CI evidence (the merge step's late-carry
    /// recompute), or null when main's CI can't be read. It reads with <paramref name="github"/> and never posts.
    /// </summary>
    internal static string? MainGeneration(IGitHub github, string configPath, string slug, Func<string, string?> variable, TextWriter output)
    {
        var session = NewSession(github, MergeRuleConfig.Load(configPath), configPath, slug, null, variable, null, output, headLock: false);
        session.Main = ReadMain(session, out _);
        return session.Main.State == "error" ? null : Generation(session);
    }

    static int RunPass(IReadOnlyList<string> args, TextWriter output, IGitHub github, Func<string, CheckoutFacts>? checkout,
        Func<DateTimeOffset>? utcNow, Func<string, string?>? variable,
        Func<Func<(List<JsonElement> Jobs, bool Unreadable)>, JobsRead>? startRead, List<Exception> drainFailures, ref bool widened, out bool dirty,
        bool lastPass = false)
    {
        dirty = false;
        var clock = Stopwatch.StartNew();
        var options = ParseOptions(args);
        var modes = new[] { "pr", "sha", "all" }.Count(options.ContainsKey);
        if (modes != 1)
            throw new ArgumentException("merge-rule needs exactly one of --pr N, --sha SHA or --all.");
        if (options.ContainsKey("if-changed") && !options.ContainsKey("all"))
            throw new ArgumentException("--if-changed requires --all.");
        if (options.ContainsKey("plan") && (!options.ContainsKey("all") || options.ContainsKey("post")))
            throw new ArgumentException("--plan judges every open head and writes nothing: it needs --all and no --post.");
        var headLock = options.ContainsKey("head-lock");
        if (headLock && (!options.ContainsKey("coalesce") || options.ContainsKey("all") || options.ContainsKey("force-sweep")))
            throw new ArgumentException("--head-lock requires --coalesce with --pr or --sha, and no --force-sweep.");
        var configPath = options.GetValueOrDefault("config")
            ?? Path.Combine(ChangedFiles.RepoRoot(Directory.GetCurrentDirectory()), "quality", "merge-rule.yml");
        var config = MergeRuleConfig.Load(configPath);

        // Run from a pull request's worktree, the pull request's own evaluator and rules would
        // judge it (#524's delta review): say whose they are, and refuse unless they're main's.
        var origin = checkout is not null ? checkout(config.Base) : ReadCheckout(config.Base, configPath);
        var where = $"{origin.Head}{(origin.Dirty ? " with local changes" : "")}{(origin.OtherRules ? $", rules from {configPath}" : "")}";
        output.WriteLine($"Evaluator and rules from {where}; origin/{config.Base} is {origin.BaseCommit ?? "not fetched"}.");
        if (origin.Dirty || origin.OtherRules || origin.BaseCommit is null || !SameSha(origin.Head, origin.BaseCommit))
        {
            if (!options.ContainsKey("allow-non-main"))
            {
                output.WriteLine($"Refusing: these aren't origin/{config.Base}'s evaluator and rules, so a pull request could be judging itself. Run it from a freshly fetched origin/{config.Base} checkout (git fetch origin, then git switch --detach origin/{config.Base} in a worktree kept for it), never a pull request's worktree, or pass --allow-non-main to judge with these anyway.");
                return 2;
            }
            output.WriteLine($"::warning::merge-rule: judging with the evaluator and rules from {where}, not origin/{config.Base}'s.");
        }
        var slug = options.GetValueOrDefault("slug") ?? Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") ?? "danswett/agent-bridge";
        var post = options.ContainsKey("post");
        var coalesce = options.ContainsKey("coalesce");
        if (coalesce && (!post || origin.Dirty || origin.OtherRules || origin.BaseCommit is null || !SameSha(origin.Head, origin.BaseCommit)))
            throw new ArgumentException("--coalesce requires --post with main's unmodified evaluator and rules.");
        if (options.ContainsKey("force-sweep") && !coalesce)
            throw new ArgumentException("--force-sweep requires --coalesce.");
        var now = (utcNow ?? (() => DateTimeOffset.UtcNow))();
        var session = NewSession(github, config, configPath, slug, utcNow, variable ?? Environment.GetEnvironmentVariable, startRead, output, headLock);
        var problems = 0;

        session.Main = ReadMain(session, out var mainLog);
        if (options.ContainsKey("check-stack"))
            return CheckStack(session, options, post, output);
        output.WriteLine(mainLog);
        foreach (var fallback in session.MainPlanFallbacks) { output.WriteLine(fallback); }
        output.WriteLine($"Timing main-ready elapsed_ms={clock.ElapsedMilliseconds} state={session.Main.State}");
        if (session.Main.State == "error")
            problems++;

        var generation = Generation(session);
        if (options.TryGetValue("carry", out var carry))
            return Carry(session, origin, options, carry, generation, configPath, output);
        if (options.TryGetValue("plan", out var planFile))
            return WritePlan(session, origin, configPath, generation, planFile, output, clock, drainFailures, variable ?? Environment.GetEnvironmentVariable);
        var postUrl = WithGeneration(options.GetValueOrDefault("target-url"), generation);
        var markerHead = !origin.Dirty && !origin.OtherRules
            && origin.BaseCommit is not null && SameSha(origin.Head, origin.BaseCommit) && IsCommitSha(origin.Head)
            && (options.ContainsKey("all") || widened || !coalesce && session.Main.State != "success") ? origin.Head : null;
        var markerReadable = true;
        var marker = markerHead is null ? null : ReadSweepMarker(session, markerHead, output, out markerReadable);
        var markerCoversMain = marker is { State: "success" } && marker.Main == generation[..16];
        string? openDigest = null;
        // Barrier slice 3 (Chief ruling, Dec 14): merge-rule posts success only on a generation recorded as main's current one,
        // the merge-rule-generation checkpoint on main's commit (pending or success, not a retained one), so an armer that
        // reads only success (the Chief watcher) never arms on a generation main has left. Known from Checkpoint or
        // CompletedGeneration when they ran; read once otherwise.
        bool? recorded = null;
        bool Recorded()
        {
            if (recorded is { } known) return known;
            try
            {
                if (origin.BaseCommit is null) return (recorded = false).Value;
                var history = ReadCheckpointHistory(session, origin.BaseCommit, "merge-rule-generation");
                var current = history.Current;
                recorded = history.Count < CheckpointStatusLimit - 1
                    && current.ValueKind == JsonValueKind.Object && current.GetProperty("description").GetString() == generation
                    && current.GetProperty("state").GetString() is "pending" or "success";
            }
            catch (Exception e) when (IsReadFailure(e))
            {
                output.WriteLine($"::warning::merge-rule: generation checkpoint unreadable ({e.Message}); no success can be posted.");
                recorded = false;
            }
            return recorded.Value;
        }
        bool CompletedGeneration()
        {
            try
            {
                if (origin.BaseCommit is null) return false;
                var history = ReadCheckpointHistory(session, origin.BaseCommit, "merge-rule-generation");
                var current = history.Current;
                var completed = history.Count < CheckpointStatusLimit - 1
                    && current.ValueKind == JsonValueKind.Object && current.GetProperty("description").GetString() == generation
                    && current.GetProperty("state").GetString() == "success";
                if (completed) recorded = true;
                return completed;
            }
            catch (Exception e) when (IsReadFailure(e))
            {
                output.WriteLine($"::warning::merge-rule: generation checkpoint unreadable ({e.Message}); sweeping conservatively.");
                return false;
            }
        }
        if (markerHead is not null && options.ContainsKey("if-changed") && !options.ContainsKey("force-sweep"))
        {
            openDigest = ReadHeadsFingerprint(session, output);
            if (markerCoversMain && marker!.Heads == openDigest && marker.At is { } at
                && now >= at && now - at < TimeSpan.FromHours(1) && CompletedGeneration())
            {
                output.WriteLine($"Nothing has changed since the last full judgement; not judging. API: {session.Cost}.");
                return 0;
            }
        }
        // A head-locked writer runs beside the global one, so it never drains: the sweeps, under the global lock, do.
        var sweep = coalesce && !headLock && (widened || options.ContainsKey("force-sweep") || options.ContainsKey("if-changed") || !CompletedGeneration());
        if (coalesce && options.ContainsKey("all") && !sweep)
        {
            output.WriteLine($"Main evidence generation already drained; duplicate sweep coalesced. API: {session.Cost}.");
            return problems == 0 ? 0 : 1;
        }
        if (sweep && markerHead is null && !origin.Dirty && !origin.OtherRules
            && origin.BaseCommit is not null && SameSha(origin.Head, origin.BaseCommit) && IsCommitSha(origin.Head))
        {
            markerHead = origin.Head;
            marker = ReadSweepMarker(session, markerHead, output, out markerReadable);
        }
        var markerCheckpoint = markerHead is not null && (marker is not null || !markerReadable);
        var legacyDrain = !coalesce && (options.ContainsKey("pr") || options.ContainsKey("sha"))
            && session.Main.State != "success" && (!markerCoversMain || !CompletedGeneration());
        var legacyCheckpoint = markerHead is not null && !coalesce && (legacyDrain || widened);
        bool Checkpoint(string state)
        {
            try
            {
                if (origin.BaseCommit is null) throw new InvalidOperationException("main's commit is not fetched");
                var history = ReadCheckpointHistory(session, origin.BaseCommit, "merge-rule-generation");
                if (RetainPendingCheckpoint(history, state, "merge-rule-generation", output))
                {
                    // The retained checkpoint no longer names main's current generation, and arm-check reads it as current:
                    // post verdicts untagged, which arm-check refuses, so nothing arms on this main commit by the tag.
                    postUrl = WithGeneration(options.GetValueOrDefault("target-url"), null);
                    recorded = false;
                    return true;
                }
                var current = history.Current;
                if (current.ValueKind == JsonValueKind.Object && current.GetProperty("description").GetString() == generation
                    && current.GetProperty("state").GetString() is "pending" or "success"
                    && (state == "pending" || current.GetProperty("state").GetString() == state)
                    && !(state == "pending" && (marker is { State: "success" } || !markerReadable) && current.GetProperty("state").GetString() == "success"))
                    return (recorded = true).Value;
                // Late carry: a checkpoint posted for a generation main's evidence no longer hashes to (a late G1 over G2) is replaced.
                if (current.ValueKind == JsonValueKind.Object && current.GetProperty("description").GetString() is { } named && named != generation)
                    output.WriteLine($"merge-rule: restoring generation {generation[..16]} over {MergeRule.Printable(named[..Math.Min(16, named.Length)])}, which main's evidence no longer hashes to.");
                github.PostStatus(slug, origin.BaseCommit, state, "merge-rule-generation", generation, options.GetValueOrDefault("target-url"));
                RecordCheckpoint(session, origin.BaseCommit, "merge-rule-generation", state, generation);
                return (recorded = true).Value;
            }
            catch (Exception e) when (IsReadFailure(e))
            {
                problems++;
                output.WriteLine($"::warning::merge-rule: generation checkpoint not posted ({e.Message}); heads are still judged.");
                return false;
            }
        }
        var invalidated = !post || !(options.ContainsKey("all") || sweep || legacyCheckpoint || markerCheckpoint && !markerCoversMain) || Checkpoint("pending");
        var probedAt = session.Now();
        bool EvidenceChanged()
        {
            // A probe cannot reuse settled answers from the generation being drained; main_green at a commit (GreenAt) never changes, so it may.
            var fresh = new Session(github, config, slug, session.Arm64Waiver)
                { Now = session.Now, StartRead = session.StartRead, PostMerge = session.PostMerge, GreenBySha = session.GreenBySha, ReleaseTrain = session.ReleaseTrain };
            fresh.Main = ReadMain(fresh, out _);
            session.AddCost(fresh);
            probedAt = session.Now();
            return Generation(fresh) != generation;
        }

        // The status belongs to a commit, not a pull request, and two open pull requests can share
        // a head: so every mode judges all open pull requests on the head it's about, and posts the
        // worst of their verdicts. A held or unreviewed one then can't ride on another's success.
        // Legacy red-main runs always sweep. Coalesced writers drain each changed generation,
        // red or recovered, before queued duplicates; a matching completed generation stays scoped.
        widened |= (options.ContainsKey("pr") || options.ContainsKey("sha")) && (coalesce ? sweep : legacyDrain);
        if (widened)
            output.WriteLine(session.Main.State == "success" ? "Main evidence needs a full drain after recovery."
                : $"Main isn't green ({session.Main.State}): judging every open pull request, not only the one asked for.");
        var completeMarker = marker is not null || options.ContainsKey("if-changed") || widened && !coalesce;
        if (post && markerHead is not null && (options.ContainsKey("all") || widened || sweep))
        {
            if (completeMarker) openDigest ??= ReadHeadsFingerprint(session, output);
            if ((marker is { State: "success" } || !markerReadable) && !PostSweepMarker(session, markerHead,
                marker?.Main ?? generation[..16], marker?.Heads ?? openDigest ?? "", "pending", output, options.GetValueOrDefault("target-url")))
                problems++;
        }
        List<PullRequestFacts> prs;
        string? listCut = null;
        if (!widened && options.TryGetValue("pr", out var number))
        {
            if (!int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                throw new ArgumentException($"--pr {number} is not a pull request number.");
            var one = FetchOne(session, n, checks: false, history: true, out var oneLight);
            // A layer under a stack's top is never judged by itself: what happened to it is judged on the top.
            if (one.StackLayer && StackOf(session, one)?.Top is { } top)
            {
                output.WriteLine($"#{n} is a layer of the native stack whose top is #{top}: judging #{top}.");
                one = FetchOne(session, top, checks: false, history: true, out oneLight);
            }
            if (one.StackLayer || MergeRule.Evaluate(config, session.Main, one) is null)
            {
                output.WriteLine($"#{one.Number}: not judged ({one.State.ToLowerInvariant()}, into {one.BaseRef}).");
                prs = [];
            }
            else
            {
                (prs, listCut) = FetchOnHead(session, one.HeadSha, oneLight);
                problems += Report(output, listCut);
            }
        }
        else
        {
            if (!widened && options.TryGetValue("sha", out var sha))
                (prs, listCut) = FetchOnHead(session, sha, null);
            else
                (prs, listCut) = FetchOpen(session);
            problems += Report(output, listCut);
            // Stack faults are the stacks' alone: said here and in the summary, but no problem of the run, so the sweep of the
            // pull requests into the base still records its checkpoint and marker.
            foreach (var (faulted, why) in session.StackFaults)
            {
                output.WriteLine($"::warning::merge-rule: {MergeRule.Printable(why)}");
                // A top that couldn't be read fails alone, at the head the stacks listed for it.
                if (post && faulted is { Length: > 0 })
                    try
                    {
                        var says = MergeRule.Truncate(MergeRule.Printable($"Stack: {why}"));
                        using var statuses = session.Rest($"repos/{session.Slug}/commits/{faulted}/statuses?per_page=100");
                        var newest = statuses.RootElement.EnumerateArray().FirstOrDefault(s => s.GetProperty("context").GetString() == MergeRule.StatusContext);
                        if (newest.ValueKind != JsonValueKind.Object || newest.GetProperty("state").GetString() != "error" || newest.GetProperty("description").GetString() != says)
                            session.GitHub.PostStatus(session.Slug, faulted, "error", MergeRule.StatusContext, says, postUrl);
                    }
                    catch (Exception e) { output.WriteLine($"::error::merge-rule: could not post on {MergeRule.Short(faulted)} ({e.Message})."); }
            }
        }
        output.WriteLine($"Timing open-list elapsed_ms={clock.ElapsedMilliseconds} complete={listCut is null} prs={prs.Count}");

        var rows = new List<string>();
        var drained = listCut is null;
        var publicationCancelled = false;
        var heads = prs.GroupBy(p => p.HeadSha.ToLowerInvariant()).ToList();
        var scoped = sweep ? heads.FindIndex(h => options.TryGetValue("sha", out var sha) && SameSha(h.Key, sha)
            || options.TryGetValue("pr", out var pr) && h.Any(p => p.Number.ToString(CultureInfo.InvariantCulture) == pr)) : -1;
        if (scoped >= 0)
        {
            var first = heads[scoped];
            heads.RemoveAt(scoped);
            heads.Insert(0, first);
        }
        // Finish the shared scoped head before starting the rest, regardless of read completion order.
        var assessments = scoped < 0 ? AssessCompleted(session, heads, clock, drainFailures)
            : AssessCompleted(session, heads.Take(1).ToList(), clock, drainFailures)
                .Concat(AssessCompleted(session, heads.Skip(1).ToList(), clock, drainFailures));
        foreach (var answer in assessments)
        {
            if (sweep && session.Now() - probedAt >= TimeSpan.FromSeconds(20) && EvidenceChanged())
            {
                dirty = true;
                break;
            }
            var sha = answer.Sha;
            var consumedAt = clock.ElapsedMilliseconds;
            void Timing(string action, string state = "none")
            {
                var doneAt = clock.ElapsedMilliseconds;
                output.WriteLine($"Timing head={sha} assessment_ready_ms={answer.ReadyMs} consume_ms={consumedAt} action_done_ms={doneAt} ready_to_action_ms={doneAt - answer.ReadyMs} state={state} action={action}");
            }
            drained &= answer.Facts.All(f => f.Verdict is not null && SameSha(f.Pr.HeadSha, sha));
            var judged = Judged(answer.Facts, sha, listCut);
            if (judged.Count == 0)
            {
                Timing("not judged");
                continue;
            }
            var publication = PublishHead(session, sha, judged, post, invalidated, listCut, EvidenceChanged, postUrl, recheck: coalesce, recorded: Recorded);
            dirty = publication.MainChanged;
            // Writers of one head may now run beside each other, so a newer verdict may have landed after this run's last
            // read of main: a scoped writer (head-locked or not) reads main again after a success, and if it changed,
            // judges again with it. A sweep has its own end-of-drain probe.
            if (!dirty && coalesce && !sweep && post && publication.Action == "posted" && publication.Combined.State == "success" && EvidenceChanged())
            {
                output.WriteLine($"Main changed while {MergeRule.Short(sha)} was posted; judging it again.");
                dirty = true;
            }
            // A scoped writer (head-locked or not) judges at most 3 times, main moving before or after a post alike; then it
            // holds the head, never leaving a success judged against a generation that has moved on (barrier slice 2).
            if ((headLock || coalesce && !sweep) && post && dirty)
            {
                dirty = false;
                if (!lastPass)
                    dirty = true;
                else
                {
                    // Never leave a success judged against a main generation that has moved on: hold the head until a sweep,
                    // under the global lock, judges it against the main it will merge onto.
                    problems++;
                    output.WriteLine($"::warning::merge-rule: main kept changing across {HeadLockPasses} judgements of {MergeRule.Short(sha)}; holding it for a sweep.");
                    try
                    {
                        session.GitHub.PostStatus(session.Slug, sha, "pending", MergeRule.StatusContext,
                            HoldDescription, postUrl);
                    }
                    catch (Exception e) when (e is InvalidOperationException or OperationCanceledException)
                    {
                        output.WriteLine($"::error::merge-rule: could not hold {MergeRule.Short(sha)} ({e.Message}).");
                    }
                }
            }
            if (dirty) break;
            drained &= publication.Drained;
            judged = publication.Judged;
            if (judged.Count == 0)
            {
                Timing("head moved or no longer judged");
                continue;
            }
            problems += publication.Problems;
            var combined = publication.Combined;
            var action = publication.Action;
            Timing(action, combined.State);
            foreach (var (pr, verdict) in judged)
            {
                output.WriteLine($"#{pr.Number} {MergeRule.Short(pr.HeadSha)} {verdict.State}: {verdict.Description} ({action})");
                foreach (var reason in verdict.Reasons)
                    output.WriteLine($"    reason: {MergeRule.Printable(reason)}");
                foreach (var file in verdict.SensitiveFiles)
                    output.WriteLine($"    sensitive: {MergeRule.Printable(file)}");
                if (session.FreshnessShadow)
                    output.WriteLine($"    {FreshnessLine(session, pr, verdict.State)}");
                rows.Add($"| #{pr.Number} | `{MergeRule.Short(pr.HeadSha)}` | {verdict.State} | {MergeRule.Cell(verdict.Description)} | {string.Join("<br>", verdict.Reasons.Select(r => MergeRule.Cell(MergeRule.Printable(r))))} | {MergeRule.Cell(action)} |");
            }
            if (judged.Count > 1)
                output.WriteLine($"    {judged.Count} pull requests share {MergeRule.Short(sha)}; its status is the worst verdict, {combined.State}: {combined.Description}");
            if (publication.Cancelled) { publicationCancelled = true; break; }
        }
        if (post && !publicationCancelled && (options.ContainsKey("all") || widened))
        {
            dirty = dirty || EvidenceChanged();
            dirty |= sweep && !drained && listCut is null && problems == 0;
            if (!dirty && drained && problems == 0 && (options.ContainsKey("all") || sweep || markerCheckpoint || legacyCheckpoint)) Checkpoint("success");
            if (dirty) output.WriteLine("Main evidence changed during the drain; judging again before releasing the writer.");
            if (!dirty && drained && problems == 0 && markerHead is not null && openDigest is not null
                && completeMarker)
                PostSweepMarker(session, markerHead, generation[..16], openDigest, "success", output, options.GetValueOrDefault("target-url"));
        }
        if (prs.Count == 0 && !(options.ContainsKey("pr") && !widened))
            output.WriteLine(options.TryGetValue("sha", out var s) ? $"No open pull request into {config.Base} has head {s}." : $"No open pull requests into {config.Base}.");
        output.WriteLine($"API: {session.Cost}.");
        // A run that can't read fails its heads with error, so say why before the budget runs out.
        if (session.GraphQLRemaining is < 200)
            output.WriteLine($"::warning::merge-rule: only {session.GraphQLRemaining} GraphQL points left this hour; runs may fail with error until it resets.");

        if (options.TryGetValue("summary", out var summary) && summary.Length > 0)
        {
            var md = new StringBuilder();
            md.AppendLine($"### merge-rule: {rows.Count} pull request(s) judged by main's quality/merge-rule.yml");
            md.AppendLine();
            if (rows.Count > 0)
            {
                md.AppendLine("| PR | Head | Verdict | Why | Reasons | Status |");
                md.AppendLine("|---|---|---|---|---|---|");
                foreach (var row in rows)
                    md.AppendLine(row);
            }
            md.AppendLine();
            foreach (var (_, why) in session.StackFaults)
                md.AppendLine($"Stacks: {MergeRule.Cell(MergeRule.Printable(why))}").AppendLine();
            md.AppendLine($"API: {session.Cost}.");
            File.AppendAllText(summary, md.ToString());
        }
        return problems == 0 ? 0 : 1;
    }

    /// <summary>
    /// How many heads' reads are in flight at once: a head's full read is a query and a compare, each
    /// a round trip, so the heads of a sweep are read together, a few at a time.
    /// </summary>
    internal const int HeadsAtOnce = 4;

    /// <summary>How many times a head-locked writer judges its head while main keeps changing under it.</summary>
    internal const int HeadLockPasses = 3;
    /// <summary>How many passes a sweep makes while stack tops are judged before it ends incomplete (Run).</summary>
    internal const int SweepPasses = 3;
    internal const string HoldDescription = "Main changed while this head was judged; waiting for a sweep to judge it again";
    internal const string UnrecordedDescription = "Judged on a main generation not recorded yet; waiting for a sweep to record and judge it";

    sealed record HeadAssessment(string Sha, List<(PullRequestFacts Pr, MergeVerdict? Verdict)> Facts, long ReadyMs);

    /// <summary>
    /// Assess complete shared-head groups, yielding whichever bounded read finishes first.
    /// Refill only after the caller's fresh reread/post, reserving that finished read's slot
    /// for the single writer so assessment plus revalidation never exceeds HeadsAtOnce.
    /// </summary>
    static IEnumerable<HeadAssessment> AssessCompleted(Session session, List<IGrouping<string, PullRequestFacts>> heads, Stopwatch clock, List<Exception> drainFailures)
    {
        var pending = new List<Task<HeadAssessment>>();
        var next = 0;
        try
        {
            while (next < heads.Count || pending.Count > 0)
            {
                while (next < heads.Count && pending.Count < HeadsAtOnce)
                {
                    var head = heads[next++];
                    pending.Add(Task.Run(() =>
                    {
                        var facts = head.Select(p => Assess(session, p)).ToList();
                        return new HeadAssessment(head.Key, facts, clock.ElapsedMilliseconds);
                    }));
                }
                var done = Task.WhenAny(pending).GetAwaiter().GetResult();
                pending.Remove(done);
                var answer = done.GetAwaiter().GetResult();
                yield return answer;
            }
        }
        finally
        {
            // No reads or counter writes may outlive Run, even if a reader or the writer throws.
            // Defer diagnostics until Run can preserve both the primary failure and any output failure.
            Task drain = Task.WhenAll(pending);
            drain.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
            if (drain.Exception is { } error)
                drainFailures.AddRange(error.Flatten().InnerExceptions);
        }
    }

    static int Report(TextWriter output, string? error)
    {
        if (error is null)
            return 0;
        output.WriteLine($"The open list stopped partway ({error}); judged only the pull requests read before it, none to success.");
        return 1;
    }

    // By kind, not exact type: JsonDocument.Parse throws JsonReaderException, a JsonException
    // that an exact match missed, so a garbled answer crashed the run instead of failing closed.
    const int FreshnessLookback = 100;

    /// <summary>FRESHNESS_RULE: "shadow" logs the freshness line; "on" (enforcement, slice 2) logs it too. Default off.</summary>
    internal static bool FreshnessOn(string? value) => FreshnessValue(value) is "shadow" or "on";

    /// <summary>FRESHNESS_RULE is "on": the tested base's age is judged, in merge-rule and in arm-check (owner, Dec 17).</summary>
    internal static bool FreshnessEnforced(string? value) => FreshnessValue(value) is "on";

    // Case and surrounding spaces don't matter: a repository variable typed "On" must not leave the rule off without a word.
    static string? FreshnessValue(string? value) => value?.Trim().ToLowerInvariant();

    /// <summary>
    /// Enforced freshness: why this pull request's tested base is refused, or null. Older than the bound refuses; an age that can't be
    /// read refuses too (fail closed); nothing is exempt. Dec 17: #6141 and #6602 merged on CI from Dec 10 and broke main.
    /// The same reading as the shadow line (TestedAt), so the two can't disagree. The age is worded coarsely, up to the hour and
    /// past 72 h down to the day: merge-rule posts again whenever its words change, and a commit holds 1,000 statuses.
    /// </summary>
    internal static string? Stale(PullRequestFacts pr, DateTimeOffset now, double maxAgeHours)
    {
        if (pr.TestedAt is not { } testedAt) { return "stale: tested base age unreadable"; }
        var hours = (now - testedAt).TotalHours;
        if (!(hours > maxAgeHours)) { return null; }
        var shown = hours < 72 ? Math.Ceiling(hours) : Math.Floor(hours / 24) * 24;
        return string.Create(CultureInfo.InvariantCulture, $"stale: tested base {shown:0.0} h old (max {maxAgeHours:0.#} h)");
    }

    /// <summary>FRESHNESS_MAX_AGE_HOURS: a finite positive number of hours, else 24.</summary>
    internal static double FreshnessMaxAge(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var hours) && double.IsFinite(hours) && hours > 0 ? hours : 24;

    /// <summary>
    /// Freshness shadow (#8304 D3, Chief S54 09:40): how old the tested base is, in hours and in main commits, for every judgement.
    /// Logged only; it never changes a verdict, and a read that fails says so. The base is approximated by the CI run's creation time
    /// (a re-run keeps it), and commits behind counts main's commits since then (one read of main per evaluation).
    /// The line carries the pull request, its head and the answer (verdict= or arm=), so the pass rates are one grep.
    /// </summary>
    internal static string FreshnessLine(PullRequestFacts pr, string answer, DateTimeOffset now, double maxAgeHours, Func<IReadOnlyList<DateTimeOffset>?> mainCommitTimes)
    {
        var who = string.Create(CultureInfo.InvariantCulture, $"freshness (shadow): pr={pr.Number} head={pr.HeadSha} {answer}");
        if (pr.TestedRunId is not { } runId || pr.TestedAt is not { } testedAt)
            return $"{who} run={(pr.TestedRunId?.ToString(CultureInfo.InvariantCulture) ?? "none")} unreadable (no CI pull_request run time)";
        var hours = (now - testedAt).TotalHours;
        string behind;
        var times = mainCommitTimes();
        if (times is null) { behind = "unreadable"; }
        else
        {
            var count = times.Count(t => t > testedAt);
            behind = count >= times.Count && times.Count >= FreshnessLookback ? $">={count}" : count.ToString(CultureInfo.InvariantCulture);
        }
        return string.Create(CultureInfo.InvariantCulture,
            $"{who} run={runId} tested_at={testedAt.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ} hours={hours:0.0} commits_behind={behind} would_refuse={(hours > maxAgeHours ? "yes" : "no")} (over {maxAgeHours:0.#}h)");
    }

    static string FreshnessLine(Session session, PullRequestFacts pr, string verdict) => FreshnessLine(pr, $"verdict={verdict}", session.Now(), session.FreshnessMaxAgeHours, () =>
    {
        try
        {
            var commits = session.RestOnce($"repos/{session.Slug}/commits?sha={Uri.EscapeDataString(session.Config.Base)}&per_page={FreshnessLookback}", _ => true);
            if (commits.ValueKind != JsonValueKind.Array) { return null; }
            return commits.EnumerateArray().Select(c => DateTimeOffset.Parse(
                c.GetProperty("commit").GetProperty("committer").GetProperty("date").GetString()!, CultureInfo.InvariantCulture)).ToList();
        }
        catch (Exception e) when (IsReadFailure(e) || e is ArgumentNullException or HttpRequestException) { return null; }
    });

    static bool IsReadFailure(Exception e) => e is InvalidOperationException or JsonException or KeyNotFoundException or FormatException;

    /// <summary>
    /// The verdict on a pull request read from the open list: its light facts' failure (or error,
    /// when main's CI couldn't be read), if they have one and its receipts are all in view (a hold
    /// or a red main takes effect without anything more to read), otherwise the verdict on a full
    /// read. A full read that fails gives the light
    /// failure if there is one, otherwise error, never the light read's pending, so the head
    /// doesn't keep an earlier success.
    /// </summary>
    static (PullRequestFacts Pr, MergeVerdict? Verdict) Assess(Session session, PullRequestFacts light)
    {
        var (pr, verdict) = AssessOne(session, light);
        if (!light.StackTop || verdict is null)
            return (pr, verdict);
        try { return (pr, StackVerdict(session, pr, verdict)); }
        catch (Exception e) when (e is not OperationCanceledException) { return (pr, MergeRule.ReadError(pr, $"stack: {e.GetType().Name}: {e.Message}")); }
    }

    static (PullRequestFacts Pr, MergeVerdict? Verdict) AssessOne(Session session, PullRequestFacts light)
    {
        var verdict = MergeRule.Evaluate(session.Config, session.Main, light);
        if (verdict is null || (verdict.State is ("failure" or "error") && !ReceiptsHidden(session.Config, light)))
            return (light, verdict);
        try
        {
            var full = FetchFull(session, light.Number);
            return (full, MergeRule.Evaluate(session.Config, session.Main, full));
        }
        catch (Exception e) when (IsReadFailure(e))
        {
            return (light, verdict.State is "failure" or "error" ? verdict : MergeRule.ReadError(light, e.Message));
        }
    }

    static (PullRequestFacts Pr, MergeVerdict? Verdict) Reread(Session session, PullRequestFacts known)
    {
        PullRequestFacts light;
        try
        {
            light = FetchOne(session, known.Number, checks: false, history: false);
        }
        catch (Exception e) when (IsReadFailure(e))
        {
            return (known, MergeRule.ReadError(known, e.Message));
        }
        return Assess(session, light);
    }

    /// <summary>
    /// The catalog beside the rules' post-merge job names. Missing or unreadable, every job blocks.
    /// </summary>
    static IReadOnlySet<string> PostMergeJobs(string path, TextWriter output)
    {
        try
        {
            return Catalog.Load(path).PostMergeJobs();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or YamlDotNet.Core.YamlException)
        {
            output.WriteLine($"::warning::merge-rule: no post-merge tier ({e.Message}); every job counts.");
            return new HashSet<string>();
        }
    }

    /// <summary>
    /// Main's newest completed product evidence, with each named job's latest attempt.
    /// Missing or unreadable facts never grant green.
    /// </summary>
    static MainFact ReadMain(Session session, out string log)
    {
        var fact = ReadMainEvidence(session, out log, out var decided);
        if (fact.State != "success" || decided is not { } by) { return fact; }
        try
        {
            if (FailedAhead(session, by) is not { } held) { return fact; }
            log += $"\nMain: {held.Log}";
            return fact with { State = "failure", Reason = MergeRule.Printable(held.Reason) };
        }
        catch (Exception e) when (IsReadFailure(e))
        {
            log += $"\nMain: couldn't read the runs newer than run {by}: {e.Message}";
            return new MainFact("error", MergeRule.Printable($"couldn't read {session.Config.Base}'s CI: {e.Message}")) { Transient = GhCli.Unavailable(e.Message) };
        }
    }

    // A main run still going, or cancelled, is never evidence, so older finished runs decide past it. But a required job it already failed
    // is a red main that a pass over would hide (#10436: #8248 merged on 733b729's green while 94d337a0's Windows 8/9 had failed and its
    // Linux shards were still queued). So once older evidence reads green, each such run newer than it is read for a required job whose last
    // real result, in any attempt, failed or was cancelled. A failed-jobs re-run keeps the hold until the job passes: the re-run is still
    // going, and the failure it re-runs is still its last real result. Infra-only failures and waived arm64 jobs hold nothing, as in Judge.
    static (string Reason, string Log)? FailedAhead(Session session, long decided)
    {
        var config = session.Config;
        var seen = 0;
        for (var page = 1; page <= 5; page++)
        {
            var doc = session.RestOnce($"repos/{session.Slug}/actions/workflows/{Uri.EscapeDataString(config.MainGreen.Workflow)}/runs?branch={Uri.EscapeDataString(config.Base)}&event=push&per_page=20&page={page}", RunsCompleted);
            var runs = doc.GetProperty("workflow_runs").EnumerateArray().OrderByDescending(r => r.GetProperty("id").GetInt64()).ToList();
            foreach (var run in runs.Where(r => r.GetProperty("id").GetInt64() > decided && UnfinishedOrCancelled(r)))
            {
                // Only a run whose jobs were read can hold: one unreadable (a fresh run can 404 briefly, a cancelled one may never answer) is
                // passed over, as RunningGreen and the walk pass one over.
                List<JsonElement> jobs;
                try
                {
                    (jobs, var unreadable) = RunJobsTask(session, run).GetAwaiter().GetResult();
                    if (unreadable) { continue; }
                }
                catch (Exception e) when (IsReadFailure(e)) { continue; }
                var sha = run.GetProperty("head_sha").GetString();
                if (!IsCommitSha(sha)) { throw new InvalidOperationException("CI run has no valid commit SHA"); }
                var green = GreenAt(session, sha!).Green;
                var stems = green.LegFamilies.SelectMany(f => f).Select(n => n.Split(" (", StringSplitOptions.None)[0]).ToHashSet(StringComparer.Ordinal);
                bool Required(string name) => name == "plan" || (!session.PostMerge.Contains(name)
                    && (stems.Contains(name.Split(" (", StringSplitOptions.None)[0]) || green.Jobs.Any(n =>
                        n == name || (!n.Contains(" (", StringComparison.Ordinal) && name.StartsWith($"{n} (", StringComparison.Ordinal)))));
                bool Waived(string name, string? conclusion) => session.Arm64Waiver && config.Arm64Waiver?.Allows(name, conclusion) == true;
                foreach (var name in jobs.Select(j => j.GetProperty("name").GetString()!).Distinct(StringComparer.Ordinal).Where(Required).Order(StringComparer.Ordinal))
                {
                    // Newest attempt first, stopping at the first real result: an older failure a re-run already passed is never read, so its
                    // annotations can't fail the read (#10440 review).
                    var real = jobs.Where(j => j.GetProperty("name").GetString() == name && j.GetProperty("status").GetString() == "completed")
                        .OrderByDescending(RunAttempt).ThenByDescending(j => j.GetProperty("id").GetInt64()).Cast<JsonElement?>()
                        .FirstOrDefault(j => j!.Value.GetProperty("conclusion").GetString() == "success"
                            || (j!.Value.GetProperty("conclusion").GetString() is not (null or "skipped" or "neutral") && !InfraOnly(session, j!.Value)));
                    if (real is not { } last || last.GetProperty("conclusion").GetString() is not { } ended || ended == "success" || Waived(name, ended)) { continue; }
                    var id = run.GetProperty("id").GetInt64();
                    var state = Cancelled(run) ? "was cancelled" : "is still going";
                    var how = ended == "failure" ? "failed" : $"ended {ended}";
                    return ($"{config.Base} is red (CI {MergeRule.Short(sha!)}): named job {name} {how} in run {id}, which {state}",
                        $"{config.MainGreen.Workflow} run {id} on {MergeRule.Short(sha!)} {state}, newer than run {decided}; its required job {name} {how} (attempt {RunAttempt(last)}), so main is red.");
                }
            }
            seen += runs.Count;
            if (runs.Count == 0 || runs.Any(r => r.GetProperty("id").GetInt64() <= decided) || seen >= doc.GetProperty("total_count").GetInt32()) { return null; }
        }
        return null;
    }

    static MainFact ReadMainEvidence(Session session, out string log, out long? decided)
    {
        var config = session.Config;
        decided = null;
        try
        {
            // A run still going, newer than main's newest finished run, counts once its own jobs make it green and its reliance is covered
            // (owner P0, Dec 13 2026): every required job finished and passed, so a slow job that doesn't hold main (an Arm64 installer,
            // publish) no longer leaves main judged by an older finished run. Judged as the walk below would judge it, against finished older
            // runs only. Any other verdict passes it over, and the walk below, which never reads a run still going, decides as before.
            if (RunningGreen(session) is { } running) { log = running.Log; decided = running.Run; return running.Fact; }
            var skipped = new List<long>();
            string? relied = null;
            using var evidence = CompletedMain(session, skipped).GetEnumerator();
            var found = false;
            var waiting = new List<string>();
            var passed = new List<(JsonElement Run, Dictionary<string, JsonElement> Jobs, List<JsonElement> All)>();
            while (!found && evidence.MoveNext())
            {
                if (!evidence.Current.Usable)
                {
                    var (run, jobs, all, _) = evidence.Current;
                    if (Incomplete(run)) { continue; }
                    // A finished run with no product evidence is passed over only when nothing it owes failed or is missing (#4104): it is
                    // judged as any run is, and holds main red otherwise. Only an older run's answer can make main green past it.
                    using var from = From(session, evidence.Current).GetEnumerator();
                    from.MoveNext();
                    string? unrecorded = null;
                    var verdict = Judge(session, from, skipped, out var judged, () => PassedSince(session, passed, hold => unrecorded = hold));
                    if (unrecorded is not null)
                    {
                        log = $"Main: {config.MainGreen.Workflow} run {run.GetProperty("id").GetInt64()}: {unrecorded}.";
                        return new("failure", MergeRule.Printable($"{config.Base} is red (CI {MergeRule.Short(run.GetProperty("head_sha").GetString() ?? "")}): {unrecorded}"));
                    }
                    if (verdict.State != "success") { log = judged; return verdict; }
                    passed.Add((run, jobs, all));
                    continue;
                }
                // A run that relied on a parent still running is not green yet: the judge reads on to an older run, as for a run still going.
                var (state, why) = CheckReliance(session, evidence.Current.Run, evidence.Current.Jobs, evidence.Current.All);
                if (state == Reliance.Pending)
                {
                    // Only a run that is green by its own jobs is passed over: a red one holds main red whatever its parent turns out to be.
                    var runId = evidence.Current.Run.GetProperty("id").GetInt64();
                    var own = JudgeRun(session, runId, out log);
                    if (own.State != "success") { return own; }
                    waiting.Add($"run {runId} {why}");
                    continue;
                }
                found = true;
                relied = state == Reliance.Red ? why : null;
            }
            if (!found)
            {
                log = $"Main: no completed product evidence in {config.MainGreen.Workflow}'s push history.";
                return new("failure", $"no completed CI product evidence on {config.Base}: waiting for one"
                    + (skipped.Count == 0 ? "" : $" (skipped unreadable run {string.Join(", ", skipped)})"));
            }
            if (relied is not null)
            {
                // The run passed, but what it relied on to test only its own change did not, or it can't say: its pass doesn't stand for that change.
                var reliedRun = evidence.Current.Run;
                log = $"Main: {config.MainGreen.Workflow} run {reliedRun.GetProperty("id").GetInt64()}: {relied}.";
                return new("failure", MergeRule.Printable($"{config.Base} is red (CI {MergeRule.Short(reliedRun.GetProperty("head_sha").GetString() ?? "")}): {relied}"));
            }
            decided = evidence.Current.Run.GetProperty("id").GetInt64();
            var fact = Judge(session, evidence, skipped, out log);
            if (waiting.Count > 0) { log += $"\nMain: passed over for an older run, waiting on a relied-on parent: {string.Join("; ", waiting)}."; }
            return fact;
        }
        catch (Exception e) when (IsReadFailure(e))
        {
            log = $"Main: couldn't read {config.MainGreen.Workflow}'s runs on {config.Base}: {e.Message}";
            return new MainFact("error", MergeRule.Printable($"couldn't read {config.Base}'s CI: {e.Message}")) { Transient = GhCli.Unavailable(e.Message) };
        }
    }

    // One main run judged by its own jobs, as main itself is: a fresh walk of main's history to it, so the caller's own walk keeps its place.
    static MainFact JudgeRun(Session session, long id, out string log)
    {
        using var history = CompletedMain(session).GetEnumerator();
        while (history.MoveNext())
            if (history.Current.Run.GetProperty("id").GetInt64() == id)
                return history.Current.Usable ? Judge(session, history, [], out log) : throw new InvalidOperationException($"run {id} is not usable evidence");
        throw new InvalidOperationException($"run {id} is not in main's recent runs");
    }

    // The newest run still going that is green by its own jobs and covered by its reliance, if one is newer than every finished run.
    // The runs list is the walk's own first read, so its failure is the walk's error. Anything after it that can't be read or judged
    // (a run still going is read afresh, and the walk never reads one) leaves the decision to the walk.
    static (MainFact Fact, string Log, long Run)? RunningGreen(Session session)
    {
        // Only when main's newest (not cancelled) run is still going: otherwise nothing more is read than the walk reads.
        var config = session.Config;
        var path = $"repos/{session.Slug}/actions/workflows/{Uri.EscapeDataString(config.MainGreen.Workflow)}/runs?branch={Uri.EscapeDataString(config.Base)}&event=push&per_page=20&page=1";
        // The walk's own first page: kept when its runs are all finished, so then the walk doesn't read it again.
        var page = session.RestOnce(path, RunsCompleted);
        var newest = page.GetProperty("workflow_runs").EnumerateArray().OrderByDescending(r => r.GetProperty("id").GetInt64())
            .Where(r => !Cancelled(r)).Cast<JsonElement?>().FirstOrDefault();
        if (newest is not { } first || !Unfinished(first)) { return null; }
        // Its own session: nothing it reads or fails to read (job lists, main_green reads) is left for the walk, which decides as before.
        var probe = new Session(session.GitHub, config, session.Slug, session.Arm64Waiver)
            { Now = session.Now, StartRead = session.StartRead, PostMerge = session.PostMerge, CodexWaiver = session.CodexWaiver, ReleaseTrain = session.ReleaseTrain };
        probe.Keep(path, page);
        try
        {
            foreach (var candidate in CompletedMain(probe, includeUnfinished: true))
            {
                if (!candidate.Usable) { continue; }
                // Judged alone, reading no finished run: green only by its own jobs, and relying on no parent. One that would need an older run's
                // result (a job with no real result here) or a parent's is passed over, and the walk decides.
                var (parent, hold) = ReliedParent(probe, candidate.Run, candidate.Jobs, candidate.All);
                if (parent is not null || hold is not null) { continue; }
                using var alone = new OwnRunOnly(candidate);
                alone.MoveNext();
                var fact = Judge(probe, alone, [], out var log);
                if (fact.State != "success" || alone.AskedForOlder) { continue; }
                return (fact, log + $"\nMain: run {candidate.Run.GetProperty("id").GetInt64()} is still going; its required jobs all finished green.", candidate.Run.GetProperty("id").GetInt64());
            }
        }
        catch (Exception e) when (IsReadFailure(e)) { }
        finally { session.AddCost(probe); }
        return null;
    }

    // One run as the whole history: Judge asking for an older run (a job with no real result in it) is recorded, so a run still going is
    // never green by what it can't see.
    sealed class OwnRunOnly((JsonElement Run, Dictionary<string, JsonElement> Jobs, List<JsonElement> All, bool Usable) run)
        : IEnumerator<(JsonElement Run, Dictionary<string, JsonElement> Jobs, List<JsonElement> All, bool Usable)>
    {
        int at = -1;
        public bool AskedForOlder { get; private set; }
        public (JsonElement Run, Dictionary<string, JsonElement> Jobs, List<JsonElement> All, bool Usable) Current => run;
        object System.Collections.IEnumerator.Current => Current;
        public bool MoveNext()
        {
            if (++at == 0) { return true; }
            AskedForOlder = true;
            return false;
        }
        public void Reset() => at = -1;
        public void Dispose() { }
    }

    // A run, then the runs below it in main's history, which are read only if its judgement needs them.
    static IEnumerable<(JsonElement Run, Dictionary<string, JsonElement> Jobs, List<JsonElement> All, bool Usable)> From(Session session, (JsonElement Run, Dictionary<string, JsonElement> Jobs, List<JsonElement> All, bool Usable) start)
    {
        yield return start;
        var id = start.Run.GetProperty("id").GetInt64();
        foreach (var older in CompletedMain(session))
            if (older.Run.GetProperty("id").GetInt64() < id) { yield return older; }
    }

    // The jobs that succeeded in newer finished runs already passed over, so a later success clears an older run's failure. A run that relied
    // on a parent tested only its own change, so it clears nothing. One that should record what it relied on and doesn't holds main (#4615).
    static HashSet<string> PassedSince(Session session, List<(JsonElement Run, Dictionary<string, JsonElement> Jobs, List<JsonElement> All)> newer, Action<string> held) =>
        newer.Where(r =>
            {
                if (r.Jobs["plan"].GetProperty("conclusion").GetString() != "success") { return false; }
                var (parent, hold) = ReliedParent(session, r.Run, r.Jobs, r.All);
                if (hold is not null) { held(hold); }
                return parent is null && hold is null;
            })
            .SelectMany(r => r.Jobs.Where(j => j.Value.GetProperty("conclusion").GetString() == "success").Select(j => j.Key))
            .ToHashSet(StringComparer.Ordinal);

    // main_green as the run's own commit had it, so a job renamed or split since then holds no run that predates the change (#6961). Its file
    // unreadable, unparsable or for another workflow, today's list judges the run, as before, so a failed read never passes what today's would
    // hold. Only a good read is kept; a failed one is tried once more the next time the commit is judged, then today's list stands.
    static (MainGreenConfig Green, string? Fallback) GreenAt(Session session, string sha)
    {
        var today = session.Config.MainGreen;
        var known = session.GreenBySha.GetOrAdd(sha, _ => new());
        lock (known)
        {
            if (known.Own is { } kept) { return (kept, null); }
            if (known.Failures >= 2) { return (today, known.Why); }
            try
            {
                using var file = session.Rest($"repos/{session.Slug}/contents/quality/merge-rule.yml?ref={sha}");
                var own = MergeRuleConfig.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(file.RootElement.GetProperty("content").GetString()!))).MainGreen;
                if (own.Workflow != today.Workflow) { throw new FormatException($"its main_green is for {own.Workflow}"); }
                known.Own = own;
                return (own, null);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                known.Failures++;
                known.Why = e.Message;
                return (today, e.Message);
            }
        }
    }

    sealed class GreenRead
    {
        public MainGreenConfig? Own;
        public int Failures;
        public string? Why;
    }

    // The verdict on the run the enumerator stands at: its named jobs, the older runs for a job with no real result, its alerts. It reads what
    // ReadMain reads, so a relied-on parent is judged by the same rule as main itself. (Its body keeps the indent it had inside ReadMain's try.)
    static MainFact Judge(Session session, IEnumerator<(JsonElement Run, Dictionary<string, JsonElement> Jobs, List<JsonElement> All, bool Usable)> evidence, List<long> skipped, out string log, Func<HashSet<string>>? cleared = null)
    {
        var config = session.Config;
        {
            var (run, latest, all, _) = evidence.Current;
            var sha = run.GetProperty("head_sha").GetString();
            if (!IsCommitSha(sha))
                throw new InvalidOperationException("CI run has no valid commit SHA");
            var (green, fallback) = GreenAt(session, sha!);
            var id = run.GetProperty("id").GetInt64();
            var attempt = RunAttempt(run);
            var planGreen = latest.TryGetValue("plan", out var plan)
                && plan.GetProperty("status").GetString() == "completed" && plan.GetProperty("conclusion").GetString() == "success";
            // An infra-only failure never blocks: it alerts for the one rerun, then escalates as
            // INFRA-PERSISTENT. A real failure in any attempt holds until a later attempt of that job
            // succeeds, so a rerun failing in setup can't erase attempt 1's test failure.
            bool RerunUsed(JsonElement job) => Math.Max(attempt, RunAttempt(job)) > 1;
            var memo = new Dictionary<string, bool>(StringComparer.Ordinal);
            bool Infra(JsonElement job)
            {
                var key = job.GetRawText();
                if (!memo.TryGetValue(key, out var infra))
                    memo[key] = infra = InfraOnly(session, job);
                return infra;
            }
            // A job's last real result in one run, across its attempts: a success, or a failure that
            // isn't infra-only. Null when every attempt was infra-only, skipped or neutral.
            JsonElement? LastReal(string name, List<JsonElement> jobs) => jobs
                .Where(j => j.GetProperty("name").GetString() == name && (j.GetProperty("conclusion").GetString() == "success"
                    || (j.GetProperty("conclusion").GetString() is not (null or "skipped" or "neutral") && !Infra(j))))
                .OrderBy(RunAttempt).ThenBy(j => j.GetProperty("id").GetInt64()).Cast<JsonElement?>().LastOrDefault();
            bool Waived(string name, string? conclusion) => session.Arm64Waiver && config.Arm64Waiver?.Allows(name, conclusion) == true;
            // A real result holds unless it passed or is a waived arm64 failure, wherever it was found.
            bool Holds(string name, JsonElement? real) => real is { } r && r.GetProperty("conclusion").GetString() is var c && c != "success" && !Waived(name, c);
            bool Unresolved(JsonElement job) => Holds(job.GetProperty("name").GetString()!, LastReal(job.GetProperty("name").GetString()!, all));
            bool Exempt(JsonElement job) => Infra(job) && !Unresolved(job);
            bool Green(JsonElement job) => session.PostMerge.Contains(job.GetProperty("name").GetString() ?? "")
                || (job.GetProperty("status").GetString() == "completed"
                && (job.GetProperty("conclusion").GetString() == "success"
                    || (job.GetProperty("conclusion").GetString() == "skipped" && !Unresolved(job))
                    || Exempt(job)
                    || Waived(job.GetProperty("name").GetString() ?? "", job.GetProperty("conclusion").GetString())));
            static bool SkippedFamily(string name, string family, JsonElement job) =>
                (name == family || (name.StartsWith($"{family} (${{{{ matrix.", StringComparison.Ordinal)
                    && name.EndsWith(" }})", StringComparison.Ordinal)))
                && job.GetProperty("status").GetString() == "completed" && job.GetProperty("conclusion").GetString() == "skipped";
            bool Passed(string name)
            {
                // An exact post-merge job never holds main, run or not; a family name still checks its instances.
                if (session.PostMerge.Contains(name) && !latest.Keys.Any(k => k.StartsWith($"{name} (", StringComparison.Ordinal)))
                    return true;
                if (!name.Contains(" (", StringComparison.Ordinal))
                {
                    var instances = latest.Where(j => j.Key == name || j.Key.StartsWith($"{name} (", StringComparison.Ordinal)).ToList();
                    return instances.Count > 0 && instances.All(j => Green(j.Value));
                }
                if (latest.TryGetValue(name, out var job))
                    return Green(job);
                var family = name.Split(" (", StringSplitOptions.None)[0];
                // A release-train push leaves these legs to the release dispatch (design §3.10); a sibling that ran shows the family wasn't lost.
                if (session.ReleaseTrain && green.TrainMayOmit.Contains(name, StringComparer.Ordinal)
                    && latest.Keys.Any(k => k.StartsWith($"{family} (", StringComparison.Ordinal)))
                    return true;
                // GitHub doesn't expand a matrix when the selector skips the whole family.
                return latest.Any(j => SkippedFamily(j.Key, family, j.Value));
            }
            var held = green.Jobs.Where(name => !Passed(name)).ToList();
            if (!planGreen) { held.Insert(0, "plan"); }
            var families = green.LegFamilies;
            var legs = families.SelectMany(f => f).ToHashSet(StringComparer.Ordinal);
            var stems = legs.Select(n => n.Split(" (", StringSplitOptions.None)[0]).ToHashSet(StringComparer.Ordinal);
            var present = latest.Keys.Where(n => stems.Contains(n.Split(" (", StringSplitOptions.None)[0]))
                .ToHashSet(StringComparer.Ordinal);
            // An absent post-merge name is allowed, but its renamed replacement is not an exemption.
            var pinned = green.Jobs.Concat(legs).ToHashSet(StringComparer.Ordinal);
            foreach (var family in green.Jobs.Where(n => n.Contains(" (", StringComparison.Ordinal))
                .Select(n => n.Split(" (", StringSplitOptions.None)[0]).Distinct(StringComparer.Ordinal).Where(f => !pinned.Contains(f)))
                held.AddRange(latest.Where(j => (j.Key == family || j.Key.StartsWith($"{family} (", StringComparison.Ordinal))
                    && !pinned.Contains(j.Key) && !SkippedFamily(j.Key, family, j.Value)).Select(j => $"unexpected leg {j.Key}"));
            if (families.Count > 0)
            {
                var exact = families.Where(f => present.SetEquals(f)).ToList();
                var possible = families.Where(f => present.IsSubsetOf(f)).ToList();
                var unexpected = present.Except(legs, StringComparer.Ordinal).ToList();
                if (present.Count == 0)
                    held.Add("no leg family");
                else if (unexpected.Count > 0)
                    held.Add($"unexpected leg {string.Join(", ", unexpected)}");
                else if (exact.Count == 1)
                    held.AddRange(exact[0].Where(n => !session.PostMerge.Contains(n)
                        && latest[n].GetProperty("conclusion").GetString() != "success" && !Exempt(latest[n])));
                else if (exact.Count > 1)
                    held.Add("mixed or ambiguous leg families");
                else if (possible.Count > 0)
                {
                    held.AddRange(present.Where(n => !session.PostMerge.Contains(n)
                        && latest[n].GetProperty("conclusion").GetString() != "success" && !Exempt(latest[n])));
                    held.AddRange(possible.SelectMany(f => f).Except(present, StringComparer.Ordinal).Where(n => !session.PostMerge.Contains(n)));
                }
                else
                    held.Add("mixed leg families");
            }
            bool Required(string name) => !session.PostMerge.Contains(name) && (present.Contains(name) || green.Jobs.Any(n =>
                n == name || (!n.Contains(" (", StringComparison.Ordinal) && name.StartsWith($"{n} (", StringComparison.Ordinal))));
            var alerts = latest.Where(j => Required(j.Key) && Exempt(j.Value))
                .OrderBy(j => !RerunUsed(j.Value)).ThenBy(j => j.Key, StringComparer.Ordinal)
                .Select(j => RerunUsed(j.Value) ? $"INFRA-PERSISTENT {j.Key}: rerun used, open an issue" : $"ALERT infra-only {j.Key}: rerun needed (once)")
                .ToList();
            // A job with no real result in this run (only infra-only or skipped after a retry) proved
            // nothing about this commit: the newest older run with a real result decides, so a failure
            // holds until a success, and a success stops the lookup.
            var pending = latest.Where(j => Required(j.Key) && LastReal(j.Key, all) is null && (Infra(j.Value) || (j.Value.GetProperty("conclusion").GetString() == "skipped"
                && all.Any(a => a.GetProperty("name").GetString() == j.Key && a.GetProperty("conclusion").GetString() != "skipped"))))
                .Select(j => j.Key).ToHashSet(StringComparer.Ordinal);
            // What a newer finished run has since passed no longer holds, and needs no older result.
            if (held.Count + pending.Count > 0 && cleared?.Invoke() is { } since)
            {
                held.RemoveAll(since.Contains);
                pending.ExceptWith(since);
            }
            while (pending.Count > 0 && evidence.MoveNext())
                foreach (var name in pending.Where(evidence.Current.Jobs.ContainsKey).ToList())
                {
                    // An older run's unfinished retry is no result, but its earlier attempts still are.
                    if (LastReal(name, evidence.Current.All) is not { } real)
                        continue;
                    pending.Remove(name);
                    if (Holds(name, real))
                        held.Add($"{name} (run {evidence.Current.Run.GetProperty("id").GetInt64()})");
                }
            session.MainEvidence.Add(JsonSerializer.Serialize(new { Run = id, Sha = sha, Held = held.Order(StringComparer.Ordinal),
                Jobs = latest.Where(j => j.Key == "plan" || Required(j.Key)).OrderBy(j => j.Key, StringComparer.Ordinal)
                    .Select(j => new { j.Key, Status = j.Value.GetProperty("status").GetString(), Conclusion = j.Value.GetProperty("conclusion").GetString() }) }));
            log = $"Main: {config.MainGreen.Workflow} run {id} (attempt {attempt}) on {MergeRule.Short(sha!)}; "
                + (held.Count == 0 ? "named jobs passed." : $"named jobs not green: {string.Join(", ", held)}.")
                + "\n" + string.Join("\n", latest.OrderBy(j => j.Key, StringComparer.Ordinal).Select(j =>
                    $"Main job [{(j.Key == "plan" || Required(j.Key) ? "required" : session.PostMerge.Contains(j.Key) ? "post-merge" : "non-gating")}]: {j.Key}: {j.Value.GetProperty("status").GetString()}/{j.Value.GetProperty("conclusion").GetString() ?? "pending"} (attempt {RunAttempt(j.Value)})."))
                + string.Concat(alerts.Select(a => $"\n{a}"))
                + (fallback is null ? "" : $"\nMain: judged with today's main_green: {MergeRule.Short(sha!)}'s own couldn't be used ({fallback.ReplaceLineEndings(" ")}).")
                + (skipped.Count == 0 ? "" : $"\nMain: skipped unreadable run(s) {string.Join(", ", skipped)}: their jobs could not be read for over {UnreadableGrace.TotalMinutes:0} minutes.");
            var fact = held.Count == 0
                ? new("success", $"{config.Base}'s CI {MergeRule.Short(sha!)} named jobs passed")
                : new MainFact("failure", $"{config.Base} is red (CI {MergeRule.Short(sha!)}): named job {held[0]} is not green");
            // A run whose jobs stayed unreadable past the grace was passed over for an older readable one: the status says which, so it is
            // never silent (alerts follow the blocking reasons in the description).
            // First, ahead of any infra alert: the description shows the first alert and counts the rest, and cuts at 140 characters.
            return fact with { Alerts = skipped.Count == 0 ? alerts : [$"skipped unreadable run {string.Join(", ", skipped)}", .. alerts] };
        }
    }

    /// <summary>A relied-on parent still running after this long is a zombie: it counts as failed, never as passed and never as skipped.</summary>
    internal static readonly TimeSpan ReliedParentCap = TimeSpan.FromHours(2);

    const int MaxRelianceDepth = 20;

    enum Reliance { Covered, Pending, Red }

    static readonly Regex PlanBase = new(@"^base=[0-9a-f]{40} relied-parent=(?<parent>none|[0-9a-f]{40})$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // The attempt of a run's plan job that ran. A failed-jobs-only re-run lists a COPY of each job it didn't run: a new id and attempt, the same
    // start, end and runner, and none of its annotations (#4780: runs 45463848636 and 46343663334). So the note is on the earliest attempt with
    // all three the same. A job lacking any of them is read as itself: it can't borrow another attempt's note.
    static JsonElement PlanThatRan(JsonElement plan, List<JsonElement> all)
    {
        static (string, string, long)? Execution(JsonElement job) =>
            job.TryGetProperty("started_at", out var start) && start.ValueKind == JsonValueKind.String && start.GetString() is { Length: > 0 } from
            && job.TryGetProperty("completed_at", out var end) && end.ValueKind == JsonValueKind.String && end.GetString() is { Length: > 0 } to
            && job.TryGetProperty("runner_id", out var runner) && runner.ValueKind == JsonValueKind.Number && runner.TryGetInt64(out var on) && on > 0
                ? (from, to, on) : null;
        return Execution(plan) is { } ran
            ? all.Where(j => j.GetProperty("name").GetString() == "plan" && Execution(j) == ran).OrderBy(RunAttempt).First()
            : plan;
    }

    // The parent run a main run relied on (item A, #2454): the "plan-base" notice annotation of its plan job, from the attempt that ran it. No
    // parent when it relied on none, or recorded nothing and is older than main_green.reliance_record_from (from before the record). From then on
    // a missing record holds main, with what clears it: the annotation may not have landed, and "relied on nothing" would fail open. A record not
    // in the shape, or a second one, is an error.
    static (string? Parent, string? Hold) ReliedParent(Session session, JsonElement run, Dictionary<string, JsonElement> jobs, List<JsonElement> all)
    {
        (string? Parent, string? Hold) Record(string? parent, string? hold)
        {
            session.MainEvidence.Add(JsonSerializer.Serialize(new { Run = run.GetProperty("id").GetInt64(), Parent = parent, Hold = hold }));
            return (parent, hold);
        }
        // CompletedMain refuses a job list with no plan job; should one ever reach here, the lookup throws rather than read "relied on nothing".
        var plan = PlanThatRan(jobs["plan"], all);
        // A plan job that has finished has written its annotations for good.
        var notes = session.RestOnce($"repos/{session.Slug}/check-runs/{plan.GetProperty("id").GetInt64()}/annotations?per_page=100", _ => plan.GetProperty("status").GetString() == "completed");
        var records = notes.EnumerateArray().Where(n => n.TryGetProperty("title", out var title) && title.GetString() == "plan-base").ToList();
        if (records.Count > 1) { throw new InvalidOperationException($"{records.Count} plan-base records on one run"); }
        if (records.Count == 0)
        {
            var from = session.Config.MainGreen.RelianceRecordFrom;
            var older = from is not null && run.TryGetProperty("created_at", out var created) && created.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(created.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                && at < DateTimeOffset.Parse(from, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
            return Record(null, from is null || older ? null : $"HOLD, no plan-base record on run {run.GetProperty("id").GetInt64()}; rerun its plan job");
        }
        var text = records[0].TryGetProperty("message", out var message) ? message.GetString() ?? "" : "";
        var match = PlanBase.Match(text);
        // The raw text reaches the log: control characters escaped and the length capped, so it can't add a workflow command or fill a line.
        if (!match.Success) { throw new InvalidOperationException($"unreadable plan-base record '{MergeRule.Printable(text.Length > 80 ? text[..80] + "…" : text)}'"); }
        return Record(match.Groups["parent"].Value == "none" ? null : match.Groups["parent"].Value, null);
    }

    /// <summary>
    /// A run counts green only if every in-flight parent it relied on, back to a run that relied on none, is green by the same rule: a parent that
    /// failed, was cancelled or ran past the cap keeps main red even though the child passed, until a later run whose base covers that change passes.
    /// A parent still running within the cap is no verdict yet (the run is passed over).
    /// </summary>
    static (Reliance State, string Why) CheckReliance(Session session, JsonElement run, Dictionary<string, JsonElement> jobs, List<JsonElement> all)
    {
        var config = session.Config;
        var (parent, hold) = ReliedParent(session, run, jobs, all);
        if (hold is not null) { return (Reliance.Red, hold); }
        for (var depth = 0; parent is not null; depth++)
        {
            var name = $"relied on parent {MergeRule.Short(parent)}";
            var asked = name;
            if (depth >= MaxRelianceDepth) { return (Reliance.Red, $"{name}: its chain of reliance is deeper than {MaxRelianceDepth}"); }
            var listed = session.RestOnce($"repos/{session.Slug}/actions/workflows/{Uri.EscapeDataString(config.MainGreen.Workflow)}/runs?branch={Uri.EscapeDataString(config.Base)}&event=push&head_sha={parent}", RunsCompleted);
            var runs = listed.GetProperty("workflow_runs").EnumerateArray().OrderByDescending(r => r.GetProperty("id").GetInt64()).ToList();
            if (runs.Count == 0) { return (Reliance.Red, $"{name}, which has no CI run"); }
            var parentRun = runs[0];
            var id = parentRun.GetProperty("id").GetInt64();
            name += $" (run {id})";
            if (parentRun.GetProperty("status").GetString() != "completed")
            {
                var started = parentRun.TryGetProperty("created_at", out var created) && created.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(created.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : (DateTimeOffset?)null;
                return started is { } s && session.Now() - s <= ReliedParentCap
                    ? (Reliance.Pending, $"{name} is still running")
                    : (Reliance.Red, $"{name} is still running after 2 hours: treated as failed");
            }
            if (parentRun.GetProperty("conclusion").GetString() == "cancelled") { return (Reliance.Red, $"{name} was cancelled: its change is not covered"); }
            // Judged by the rule main itself is, so that "green" means the same for it.
            using var history = CompletedMain(session).GetEnumerator();
            var found = false;
            while (!found && history.MoveNext())
                found = history.Current.Run.GetProperty("id").GetInt64() == id;
            if (!found) { return (Reliance.Red, $"{name} is not in main's recent runs"); }
            var (_, parentJobs, parentAll, _) = history.Current;
            if (!history.Current.Usable || Judge(session, history, [], out _).State != "success") { return (Reliance.Red, $"{name} is not green"); }
            (parent, hold) = ReliedParent(session, parentRun, parentJobs, parentAll);
            // The hold names the run itself: said without it again, so the line stays whole where it is cut at 140 characters.
            if (hold is not null) { return (Reliance.Red, $"{asked}: {hold}"); }
        }
        return (Reliance.Covered, "");
    }

    /// <summary>
    /// How long a main run's jobs must have been unreadable before it is passed over (a fresh run can 404 briefly): until then the judge errors,
    /// as it always has. A zombie run the API never serves must not hold every pull request's merge-rule for good.
    /// </summary>
    internal static readonly TimeSpan UnreadableGrace = TimeSpan.FromMinutes(15);

    /// <summary>
    /// A run old enough to skip is read once more after this pause before it is: one transient 404 or 5xx must not skip a main run (they take
    /// 26 to 35 minutes, so most are older than the grace). There is no memory between walks of main's history, or between evaluations: a run unreadable on both reads of one walk is skipped by that walk, and the next walk reads it again.
    /// </summary>
    internal static TimeSpan UnreadableRetryAfter { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>How many of main's older runs are read together once the newest has not answered.</summary>
    internal const int RunsAtOnce = 4;

    /// <summary>One run's job list, all its pages; or that it can't be read (skipped only when it may be).</summary>
    static (List<JsonElement> Jobs, bool Unreadable) ReadRunJobs(Session session, JsonElement run)
    {
        var id = run.GetProperty("id").GetInt64();
        var jobs = new List<JsonElement>();
        for (var jobPage = 1; ; jobPage++)
        {
            JsonDocument listed;
            JsonElement batch;
            var jobsPath = $"repos/{session.Slug}/actions/runs/{id}/jobs?filter=all&per_page=100&page={jobPage}";
            try
            {
                (listed, batch) = ReadJobs(session, jobsPath);
            }
            // A 404 or other non-2xx (gh exits 1 and says so), an empty or cut-short body, or a body with no jobs: unreadable.
            catch (Exception e) when (e is InvalidOperationException or JsonException or KeyNotFoundException)
            {
                // Skipped only once unreadable for over the grace, never a failure or a state not known (it would hide a red main),
                // and never when the run's age isn't known: those error, as before. An old enough run is read once more first.
                if (!MayBeSkipped(session, run)) { throw; }
                Thread.Sleep(UnreadableRetryAfter);
                try
                {
                    (listed, batch) = ReadJobs(session, jobsPath);
                }
                catch (Exception again) when (again is InvalidOperationException or JsonException or KeyNotFoundException)
                {
                    return (jobs, true);
                }
            }
            using var held = listed;
            jobs.AddRange(batch.EnumerateArray().Select(j => j.Clone()));
            if (jobs.Count >= listed.RootElement.GetProperty("total_count").GetInt32())
                return (jobs, false);
            if (batch.GetArrayLength() == 0 || jobPage >= 20)
                throw new InvalidOperationException("CI job list is incomplete");
        }
    }

    // Whether every run in a list answer has completed: only then can the answer no longer change, and the evaluation may keep it (Session.RestOnce).
    static bool RunsCompleted(JsonElement body) =>
        body.TryGetProperty("workflow_runs", out var runs) && runs.ValueKind == JsonValueKind.Array && runs.GetArrayLength() > 0
        && runs.EnumerateArray().All(r => r.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.GetString() == "completed");

    // A job-list read has a thread of its own: it blocks on a gh process, and on a busy or small pool it would queue behind other work and the
    // reads would not overlap after all.
    static JobsRead OnOwnThread(Func<(List<JsonElement> Jobs, bool Unreadable)> read) =>
        Task.Factory.StartNew(read, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    // One run's job list. A COMPLETED run's task is shared by every walk of the evaluation (#4604), started once; a run
    // still going is read afresh each time (its jobs change), and so is one whose last read failed or found it unreadable.
    static JobsRead RunJobsTask(Session session, JsonElement run)
    {
        JobsRead Start() => session.StartRead(() => ReadRunJobs(session, run));
        if (!run.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String || status.GetString() != "completed") { return Start(); }
        var id = run.GetProperty("id").GetInt64();
        // Only a read that was here before this call is judged. One started now is this walk's own, however fast it ends: judging it too read
        // a run again whenever the read finished first, so a run unreadable on both reads could answer a third and not be skipped (#4704).
        if (session.RunJobs.TryGetValue(id, out var earlier) && earlier.IsValueCreated && earlier.Value is { IsCompleted: true } done
            && (!done.IsCompletedSuccessfully || done.Result.Unreadable))
        {
            session.RunJobs.TryRemove(new KeyValuePair<long, Lazy<JobsRead>>(id, earlier));
        }
        return session.RunJobs.GetOrAdd(id, _ => new Lazy<JobsRead>(Start)).Value;
    }

    // The runs read ahead (CompletedMainCore) are all finished when this ends, whether the walk reached
    // them or found its answer first: nothing is read, counted or recorded once a caller has its verdict,
    // so what it then enumerates (the reads it made, the points it spent) is not written under it. A read
    // that was never reached and failed is nothing to say: it is only waited for.
    static IEnumerable<(JsonElement Run, Dictionary<string, JsonElement> Jobs, List<JsonElement> All, bool Usable)> CompletedMain(Session session, List<long>? skipped = null, bool includeUnfinished = false)
    {
        var started = new List<Task>();
        try
        {
            foreach (var evidence in CompletedMainCore(session, skipped, started, includeUnfinished))
                yield return evidence;
        }
        finally
        {
            try { Task.WaitAll([.. started]); }
            catch (AggregateException) { }
        }
    }

    // Windows x64's legs were N/4 before Dec 12, N/6 from #7095 and are N/9 since; main runs from each are judged.
    static readonly Regex ProductLegName = new(@"\Aproduct \((?:ubuntu-latest(?:, [1-4]/4)?|windows-latest(?:, (?:[1-4]/4|[1-6]/6|[1-9]/9))?|windows-11-arm)\)\z", RegexOptions.CultureInvariant);
    const string LegacyProductName = "${{ matrix.os == 'windows-11-arm' && 'product (windows-11-arm)' || format('product ({0}, {1}/4)', matrix.os, matrix.shard) }}";

    static string MainJobName(JsonElement job)
    {
        var name = job.GetProperty("name").GetString()!;
        if (name != LegacyProductName) return name;
        // GitHub retained this exact unevaluated name when skipping the old conditional matrix.
        if (!Incomplete(job) && job.GetProperty("conclusion").GetString() != "skipped")
            throw new InvalidOperationException("CI product placeholder was not skipped");
        return "product";
    }

    static IEnumerable<(JsonElement Run, Dictionary<string, JsonElement> Jobs, List<JsonElement> All, bool Usable)> CompletedMainCore(Session session, List<long>? skipped, List<Task> started, bool includeUnfinished)
    {
        var config = session.Config;
        var seen = 0;
        HashSet<string>? planCommits = null;
        string? missingPlan = null;
        var yielded = false;
        const int PlanLookback = 10;
        for (var page = 1; ; page++)
        {
            var doc = session.RestOnce($"repos/{session.Slug}/actions/workflows/{Uri.EscapeDataString(config.MainGreen.Workflow)}/runs?branch={Uri.EscapeDataString(config.Base)}&event=push&per_page=20&page={page}", RunsCompleted);
            var runs = doc.GetProperty("workflow_runs");
            // The newest run is read alone: it usually answers, and a read is a quota point. Once a run has
            // not, the runs below it are read together, a few at a time, and each answer is used in order,
            // so the answer is the one reading them one after another gave. A failed read of a run not yet
            // reached is raised when that run is, not before.
            var ordered = runs.EnumerateArray().OrderByDescending(r => r.GetProperty("id").GetInt64())
                .Where(r => !Cancelled(r) && (includeUnfinished || !Unfinished(r))).Select(r => r.Clone()).ToList();
            // RunningGreen's pass reads only the runs still going ahead of the newest finished one, never a finished run's jobs.
            if (includeUnfinished) { ordered = ordered.TakeWhile(Unfinished).ToList(); }
            var ahead = new JobsRead?[ordered.Count];
            for (var at = 0; at < ordered.Count; at++)
            {
                if (planCommits is not null && !planCommits.Contains(ordered[at].GetProperty("head_sha").GetString() ?? ""))
                    throw new InvalidOperationException("CI job list has no plan");
                if (ahead[at] is null)
                    for (var next = at; next < Math.Min(ordered.Count, at + (at == 0 ? 1 : RunsAtOnce)); next++)
                    {
                        if (planCommits is not null && !planCommits.Contains(ordered[next].GetProperty("head_sha").GetString() ?? "")) { break; }
                        started.Add(ahead[next] = RunJobsTask(session, ordered[next]));
                    }
                var run = ordered[at];
                var id = run.GetProperty("id").GetInt64();
                var (jobs, unreadable) = ahead[at]!.GetAwaiter().GetResult();
                if (unreadable)
                {
                    skipped?.Add(id);
                    continue;
                }
                // A startup failure can create no jobs at all. Bound discovery by actual commits,
                // not runs: commits without a CI run must consume the lookback too.
                if (!yielded && jobs.Count == 0
                    && run.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.GetString() == "completed"
                    && run.TryGetProperty("conclusion", out var conclusion) && conclusion.ValueKind == JsonValueKind.String
                    && conclusion.GetString() is "startup_failure" or "success")
                {
                    if (!run.TryGetProperty("created_at", out var created) || created.ValueKind != JsonValueKind.String
                        || !DateTimeOffset.TryParse(created.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _))
                        throw new InvalidOperationException("CI job list has no plan");
                    if (planCommits is null)
                    {
                        // The newest run can trail main: newer commits may have no run or only a skipped one.
                        var tip = session.RestOnce($"repos/{session.Slug}/git/ref/heads/{Uri.EscapeDataString(config.Base)}", _ => true);
                        var sha = tip.GetProperty("object").GetProperty("sha").GetString();
                        if (!IsCommitSha(sha)) { throw new InvalidOperationException("Main branch has no valid commit SHA"); }
                        var commits = session.RestOnce($"repos/{session.Slug}/commits?sha={sha}&per_page={PlanLookback}", _ => true);
                        if (commits.ValueKind != JsonValueKind.Array || commits.GetArrayLength() is 0 or > PlanLookback)
                            throw new InvalidOperationException("CI job list has no plan");
                        var shas = commits.EnumerateArray().Select(c => c.GetProperty("sha").GetString()).ToArray();
                        if (shas.Any(s => !IsCommitSha(s)) || shas[0] != sha || shas.Distinct(StringComparer.Ordinal).Count() != shas.Length)
                            throw new InvalidOperationException("CI job list has no plan");
                        planCommits = shas.Select(s => s!).ToHashSet(StringComparer.Ordinal);
                        missingPlan = run.GetProperty("head_sha").GetString();
                    }
                    if (!planCommits.Contains(run.GetProperty("head_sha").GetString() ?? ""))
                        throw new InvalidOperationException("CI job list has no plan");
                    continue;
                }
                if (jobs.Any(j => !j.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(name.GetString())))
                    throw new InvalidOperationException("CI job has missing or invalid name");
                // Failed-jobs-only reruns retain earlier successful instances.
                var latest = jobs.GroupBy(MainJobName, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.OrderByDescending(RunAttempt).ThenByDescending(j => j.GetProperty("id").GetInt64()).First(), StringComparer.Ordinal);
                // A failed plan's unexpanded skipped family is replaced when a retry expands it.
                foreach (var placeholder in latest.Where(j => j.Value.GetProperty("conclusion").GetString() == "skipped"
                    && (!j.Key.Contains(" (", StringComparison.Ordinal) || j.Key.Contains(" (${{ matrix.", StringComparison.Ordinal))).ToList())
                    if (latest.Any(j => j.Key.StartsWith(placeholder.Key.Split(" (", StringSplitOptions.None)[0] + " (", StringComparison.Ordinal)
                        && j.Key != placeholder.Key && RunAttempt(j.Value) > RunAttempt(placeholder.Value)))
                        latest.Remove(placeholder.Key);
                // A run still going (only ReadMain's walk reads one) with no plan yet, or below a jobless tip whose plan fallback must come from a finished run, is passed over.
                if (Unfinished(run) && (missingPlan is not null || !latest.ContainsKey("plan"))) { continue; }
                if (!latest.TryGetValue("plan", out var plan))
                    throw new InvalidOperationException("CI job list has no plan");
                if (missingPlan is not null)
                {
                    var sha = run.GetProperty("head_sha").GetString();
                    session.MainPlanFallbacks.Add($"Main: no plan on commit {missingPlan}; using CI plan from commit {sha} ({PlanLookback}-commit lookback).");
                    session.MainEvidence.Add(JsonSerializer.Serialize(new { PlanFallbackFrom = missingPlan, PlanFallbackTo = sha }));
                    missingPlan = null;
                    planCommits = null;
                }
                var planPending = Incomplete(plan);
                var planConclusion = plan.GetProperty("conclusion").GetString();
                if (!planPending && planConclusion is null)
                    throw new InvalidOperationException("completed plan has no conclusion");
                // An unusable run (plan, product or required jobs) still answers an older-failure lookup.
                var usable = !planPending && planConclusion == "success";
                static bool Product(string? name) => name == "product" || name?.StartsWith("product (", StringComparison.Ordinal) == true;
                var product = latest.Where(j => Product(j.Key)).ToList();
                if (product.Any(j => j.Key != "product" && !ProductLegName.IsMatch(j.Key)
                    && !((j.Key.StartsWith("product (${{", StringComparison.Ordinal) && j.Key.EndsWith("}})", StringComparison.Ordinal))
                        && (Incomplete(j.Value) || j.Value.GetProperty("conclusion").GetString() == "skipped"))))
                    throw new InvalidOperationException("CI job list has an unknown product leg");
                // A run still going may not have created its product jobs yet: passed over, not malformed.
                if (Unfinished(run) && product.Count == 0) { continue; }
                if (usable && product.Count == 0)
                    throw new InvalidOperationException("CI job list has no product family");
                // A classification-skipped family passes over; a retry skipped after any instance ran
                // doesn't. A post-merge instance still running doesn't hold the evidence back.
                usable = usable && !product.Any(j => Incomplete(j.Value) && !session.PostMerge.Contains(j.Key)) && (product.All(j => j.Value.GetProperty("conclusion").GetString() != "skipped")
                    || jobs.Any(a => Product(a.GetProperty("name").GetString()) && a.GetProperty("conclusion").GetString() != "skipped"));
                // Judged by the run's own main_green (GreenAt), read only for a run still usable here: the read Judge needs next, kept.
                var headSha = run.GetProperty("head_sha").GetString();
                var green = usable && IsCommitSha(headSha) ? GreenAt(session, headSha!).Green : config.MainGreen;
                usable = usable && !latest.Any(j => (green.Jobs.Any(n => n.Split(" (", StringSplitOptions.None)[0] == j.Key.Split(" (", StringSplitOptions.None)[0])
                    || green.LegFamilies.Any(f => f.Contains(j.Key, StringComparer.Ordinal)))
                    && Incomplete(j.Value) && !session.PostMerge.Contains(j.Key));
                yielded = true;
                yield return (run.Clone(), latest, jobs, usable);
            }
            if (includeUnfinished) { yield break; }
            seen += runs.GetArrayLength();
            if (seen >= doc.GetProperty("total_count").GetInt32())
            {
                if (missingPlan is not null) { throw new InvalidOperationException("CI job list has no plan"); }
                yield break;
            }
            if (runs.GetArrayLength() == 0 || page >= 5)
                throw new InvalidOperationException("CI run history is incomplete (100-run window)");
        }
    }

    // Ignore superseded runs before reading jobs, but leave unknown/malformed states to fail closed.
    static bool UnfinishedOrCancelled(JsonElement run) => Unfinished(run) || Cancelled(run);

    static bool Unfinished(JsonElement run) =>
        run.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String
        && status.GetString() is "queued" or "in_progress" or "waiting" or "pending" or "requested";

    static bool Cancelled(JsonElement run) =>
        run.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.GetString() == "completed"
        && run.TryGetProperty("conclusion", out var conclusion) && conclusion.ValueKind == JsonValueKind.String && conclusion.GetString() == "cancelled";

    // A page of a run's jobs, the document disposed if its body turns out to have no jobs.
    static (JsonDocument Doc, JsonElement Jobs) ReadJobs(Session session, string path)
    {
        var doc = session.Rest(path);
        try
        {
            return (doc, doc.RootElement.GetProperty("jobs"));
        }
        catch
        {
            doc.Dispose();
            throw;
        }
    }

    // A run may be passed over when its jobs can't be read only if it is old enough and isn't a completed failure.
    // An ALLOW-list, so what isn't known fails closed: a run not yet completed, or one that ended in a conclusion GitHub documents as not a failure.
    // An unknown status or conclusion, a completed run with none, and a failure of any kind are never skipped.
    static bool MayBeSkipped(Session session, JsonElement run)
    {
        if (!run.TryGetProperty("status", out var statusNode) || statusNode.ValueKind != JsonValueKind.String)
            return false;
        if (statusNode.GetString() == "completed")
        {
            if (!run.TryGetProperty("conclusion", out var conclusion) || conclusion.ValueKind != JsonValueKind.String
                || conclusion.GetString() is not ("cancelled" or "success" or "neutral" or "skipped" or "stale" or "action_required"))
                return false;
        }
        else if (statusNode.GetString() is not ("queued" or "in_progress" or "waiting" or "pending" or "requested"))
            return false;
        return run.TryGetProperty("created_at", out var created) && created.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(created.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
            && session.Now() - at > UnreadableGrace;
    }

    // Network or runner evidence in a failed job's annotations; a step's name only locates the failure.
    static readonly Regex InfraEvidence = new(@"exit code 124\b|timed out|ETIMEDOUT|exceeded the maximum execution time"
        + @"|\b(?:HTTP|status|returned error)\b[^\n\d]{0,40}\b(?:429|5\d\d)\b|ECONNRESET|connection (?:was )?reset"
        + @"|ENOTFOUND|EAI_AGAIN|name resolution|could not resolve host|lost communication with the server"
        + @"|runner has received a shutdown signal", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    static bool InfraOnly(Session session, JsonElement job)
    {
        var config = session.Config.MainGreen;
        if (job.GetProperty("status").GetString() != "completed"
            || job.GetProperty("conclusion").GetString() is not ("failure" or "timed_out" or "cancelled" or "startup_failure")
            || !job.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array || steps.GetArrayLength() == 0)
            return false;
        var name = job.GetProperty("name").GetString() ?? "";
        if (!config.InfraSteps.TryGetValue(name, out var patterns)
            && !config.InfraSteps.TryGetValue(name.Split(" (", StringSplitOptions.None)[0], out patterns))
            return false;
        var globs = patterns.Select(p => new Glob(p)).ToList();
        var cancelled = job.GetProperty("conclusion").GetString() == "cancelled";
        var failedInfra = 0;
        var hasInfra = false;
        var tested = false;
        var allSkipped = true;
        foreach (var step in steps.EnumerateArray())
        {
            if (step.ValueKind != JsonValueKind.Object
                || !step.TryGetProperty("name", out var stepName) || stepName.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(stepName.GetString())
                || !step.TryGetProperty("status", out var status) || status.GetString() != "completed"
                || !step.TryGetProperty("conclusion", out var result) || result.ValueKind != JsonValueKind.String)
                return false;
            var infra = globs.Any(g => g.IsMatch(stepName.GetString()!));
            hasInfra |= infra;
            allSkipped &= result.GetString() == "skipped";
            tested |= !infra && result.GetString() != "skipped";
            if (result.GetString() is "success" or "neutral" or "skipped")
                continue;
            if (!infra || result.GetString() is not ("failure" or "timed_out" or "cancelled"))
                return false;
            // In a cancelled job the step running at the cancel shows cancelled; that is no failure.
            if (!cancelled || result.GetString() != "cancelled")
                failedInfra++;
        }
        // A cancellation can be exempt only before any test/build step started, and a step that failed
        // before it is still judged by its own evidence below. A never-assigned runner still needs a
        // nonempty step manifest; absent step data is not proof of infra.
        if (cancelled && (!hasInfra || tested))
            return false;
        if (hasInfra && allSkipped && job.TryGetProperty("runner_id", out var runner)
            && runner.TryGetInt64(out var runnerId) && runnerId == 0)
            return true;
        if (failedInfra == 0)
            return cancelled;
        // Annotations don't name their step, so one step's evidence can't vouch for another's: a job
        // with more than one failed step holds.
        if (failedInfra > 1)
            return false;
        // The job id is its check run id; a truncated list proves nothing. Every failure annotation
        // needs infra evidence.
        using var notes = session.Rest($"repos/{session.Slug}/check-runs/{job.GetProperty("id").GetInt64()}/annotations?per_page=100");
        if (notes.RootElement.ValueKind != JsonValueKind.Array || notes.RootElement.GetArrayLength() >= 100)
            return false;
        var failures = notes.RootElement.EnumerateArray().Where(n => n.ValueKind != JsonValueKind.Object
            || !n.TryGetProperty("annotation_level", out var level) || level.ValueKind != JsonValueKind.String || level.GetString() == "failure").ToList();
        return failures.Count > 0 && failures.All(n => n.ValueKind == JsonValueKind.Object && n.TryGetProperty("message", out var message)
            && message.ValueKind == JsonValueKind.String && InfraEvidence.IsMatch(message.GetString()!));
    }

    static bool Incomplete(JsonElement job) => job.GetProperty("status").GetString() switch
    {
        "completed" => false,
        "queued" or "in_progress" or "waiting" or "pending" or "requested" => true,
        _ => throw new InvalidOperationException("CI job has missing or invalid status"),
    };

    static int RunAttempt(JsonElement run) =>
        run.TryGetProperty("run_attempt", out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var attempt) && attempt > 0
            ? attempt
            : throw new InvalidOperationException("CI run has missing or invalid run_attempt");

    // REST names a bot "app[bot]" and GraphQL "app"; read both the GraphQL way.
    static string? Login(JsonElement actor) =>
        actor.ValueKind == JsonValueKind.Object && actor.GetProperty("login").GetString() is { } login
            ? (login.EndsWith("[bot]", StringComparison.Ordinal) ? login[..^5] : login)
            : null;

    static bool SameSha(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    static bool IsCommitSha(string? sha) => sha is { Length: 40 } && sha.All(char.IsAsciiHexDigitLower);

    // Only the workflow's own post counts as already said: the ruleset requires merge-rule from one
    // poster, so the same words posted by a person (a local --post) don't satisfy it.
    // A success judged against another main generation (its target_url's tag) is not the same success: post it again.
    static bool Unchanged(MergeRuleConfig config, PullRequestFacts pr, MergeVerdict verdict, string? postUrl = null) =>
        Previous(config, pr) is { } current && current.State == verdict.State && current.Description == verdict.Description
        && !(verdict.State == "success" && GenerationTag(current.TargetUrl) != GenerationTag(postUrl));

    // The head's latest merge-rule status, if the workflow's own poster posted it.
    static StatusFact? Previous(MergeRuleConfig config, PullRequestFacts pr) =>
        pr.Statuses.Where(s => s.Context == MergeRule.StatusContext).OrderByDescending(s => s.CreatedAt).FirstOrDefault() is { } current
        && current.Creator == config.StatusPoster ? current : null;

    static PullRequestFacts FetchOne(Session session, int number, bool checks, bool history) =>
        FetchOne(session, number, checks, history, out _);

    /// <summary>
    /// <paramref name="light"/> is the same pull request read as the open list reads it (no waivers,
    /// no receipt history), so a scoped run judges it as a sweep would have.
    /// </summary>
    static PullRequestFacts FetchOne(Session session, int number, bool checks, bool history, out PullRequestFacts light)
    {
        var (owner, name) = Split(session.Slug);
        using var doc = session.GraphQL(OneQuery(checks), new Dictionary<string, object> { ["owner"] = owner, ["name"] = name, ["number"] = number });
        var node = doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest");
        if (node.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"{session.Slug} has no pull request #{number}.");
        light = ParseFacts(node, session.Config);
        var facts = ParseFacts(node, session.Config, session.Arm64Waiver, session.PostMerge) with { CodexWaiverOn = session.CodexWaiver };
        // Only a full read has the CI run: a light read would always look unreadable.
        if (session.FreshnessEnforce && checks)
            facts = facts with { Stale = Stale(facts, session.Now(), session.FreshnessMaxAgeHours) };
        if (session.StackTops && light.State == "OPEN" && light.BaseRef != session.Config.Base)
        {
            var (top, layer, problem) = StackRole(session, light);
            light = light with { StackTop = top, StackLayer = layer, StackProblem = problem };
            facts = facts with { StackTop = top, StackLayer = layer, StackProblem = problem };
        }
        return history ? WithReceiptHistory(session, facts) : facts;
    }

    /// <summary>
    /// The pull request with its head's checks, and the files of that same head: compare against
    /// the base, for the exact commit judged, not the pull request's files, which may already be
    /// a newer push's.
    /// </summary>
    static PullRequestFacts FetchFull(Session session, int number)
    {
        var facts = FetchOne(session, number, checks: true, history: true);
        var (files, complete, whole) = FilesOf(session, SizeBase(session, facts), facts.HeadSha);
        facts = facts with { Files = files, FilesComplete = complete, Whole = whole };
        return facts with { MissingDocs = MissingDocs(session, facts) };
    }

    /// <summary>
    /// design_line's typo guard: the docs the Design: line names that the diff doesn't change, looked up at the head. Only a 404 means
    /// missing; any other failed read throws, so the verdict errors rather than guesses.
    /// </summary>
    static List<string> MissingDocs(Session session, PullRequestFacts facts)
    {
        var missing = new List<string>();
        if (session.Config.DesignLine is not { } rule || !rule.Applies(facts))
            return missing;
        foreach (var doc in DesignLineConfig.Docs(facts.Body).Where(d => !facts.Files.Contains(d, StringComparer.Ordinal)))
        {
            try { using var _ = session.Rest($"repos/{session.Slug}/contents/{doc}?ref={facts.HeadSha}"); }
            catch (InvalidOperationException e) when (e.Message.Contains("(HTTP 404)", StringComparison.Ordinal)) { missing.Add(doc); }
        }
        return missing;
    }

    /// <summary>
    /// What a commit changes since it left the base: compare base...sha, three dots, as a pull
    /// request's own diff does. GitHub lists at most 300 files there, so 300 means "maybe more",
    /// which counts as incomplete, as a missing list does. Renamed files' old paths count too.
    /// </summary>
    /// <summary>What a pull request's size is measured from: the base; for a stack's layer, the head the stack listed for the layer under it (the commit, not the branch, which may have moved), or its base branch when the stack doesn't say.</summary>
    static string SizeBase(Session session, PullRequestFacts pr)
    {
        if (!pr.StackTop && !pr.StackLayer)
            return session.Config.Base;
        var layers = session.Stacks.TryGetValue(pr.Number, out var stack) ? stack.Layers.ToList() : [];
        var at = layers.FindIndex(l => l.Number == pr.Number);
        return at > 0 ? layers[at - 1].Sha : pr.BaseRef;
    }

    static (List<string> Files, bool Complete, long? Whole) FilesOf(Session session, string @base, string sha)
    {
        // A stack's layer is measured on its own base branch (the layer under it), so the key names the base too.
        var key = @base == session.Config.Base ? sha : $"{@base}...{sha}";
        if (session.FilesBySha.TryGetValue(key, out var known))
            return known;
        using var doc = session.Rest(ComparePath(session.Slug, @base, sha));
        return session.FilesBySha[key] = CompareFiles(doc.RootElement);
    }

    internal static string ComparePath(string slug, string @base, string sha) => $"repos/{slug}/compare/{Uri.EscapeDataString(@base)}...{sha}";

    /// <summary>The files, completeness and WHOLE of a compare answer (FilesOf; merge-rule-static reads the same).</summary>
    internal static (List<string> Files, bool Complete, long? Whole) CompareFiles(JsonElement root)
    {
        var files = new List<string>();
        long? whole = 0;
        var complete = root.TryGetProperty("files", out var list) && list.ValueKind == JsonValueKind.Array;
        if (complete)
        {
            foreach (var file in list.EnumerateArray())
            {
                files.Add(file.GetProperty("filename").GetString()!);
                // The three-dot compare is the own delta, not the commits' cumulative stats.
                if (whole is not null && file.TryGetProperty("additions", out var added) && added.TryGetInt64(out var additions)
                    && file.TryGetProperty("deletions", out var removed) && removed.TryGetInt64(out var deletions)
                    && additions >= 0 && deletions >= 0 && additions <= long.MaxValue - deletions
                    && whole.Value <= long.MaxValue - additions - deletions)
                    whole += additions + deletions;
                else
                    whole = null;
                if (file.TryGetProperty("previous_filename", out var previous) && previous.GetString() is { } old)
                    files.Add(old);
            }
            complete = list.GetArrayLength() < 300;
        }
        return (files, complete, complete ? whole : null);
    }

    /// <summary>
    /// The open list, light: no checks, files or receipt history (Assess reads them, where a read
    /// that fails becomes the head's error). A page that fails after others were read gives what
    /// was read and the error, so the pull requests already known are still judged.
    /// </summary>
    static (List<PullRequestFacts> Prs, string? Error) FetchOpen(Session session)
    {
        var (owner, name) = Split(session.Slug);
        var prs = new List<PullRequestFacts>();
        string? cursor = null;
        do
        {
            var variables = new Dictionary<string, object> { ["owner"] = owner, ["name"] = name, ["base"] = session.Config.Base };
            if (cursor is not null)
                variables["cursor"] = cursor;
            try
            {
                using var doc = session.GraphQL(OpenQuery, variables);
                var page = doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequests");
                foreach (var node in page.GetProperty("nodes").EnumerateArray())
                    prs.Add(ParseFacts(node, session.Config));
                var info = page.GetProperty("pageInfo");
                cursor = info.GetProperty("hasNextPage").GetBoolean() ? info.GetProperty("endCursor").GetString() : null;
            }
            catch (Exception e) when (IsReadFailure(e) && prs.Count > 0)
            {
                return (prs, e.Message);
            }
        }
        while (cursor is not null);
        // Nothing of the stacks may cost a pull request into the base its judgement: whatever goes wrong there is a stack fault.
        if (session.StackTops)
        {
            try { AddStackTops(session, prs); }
            catch (Exception e) when (e is not OperationCanceledException) { session.StackFaults.Enqueue((null, $"stacks: {e.GetType().Name}: {e.Message}")); }
            // Whatever happened above, the sweep's list holds only what it judges: one not into the base and no top would never drain.
            prs.RemoveAll(p => p.BaseRef != session.Config.Base && !p.StackTop);
        }
        return (prs, null);
    }

    internal const int StackPages = 10;
    static readonly string OffBaseQuery = """
        query($owner: String!, $name: String!, $cursor: String) {
          rateLimit { cost remaining }
          repository(owner: $owner, name: $name) {
            pullRequests(states: OPEN, first: 100, after: $cursor, orderBy: { field: CREATED_AT, direction: ASC }) {
              pageInfo { hasNextPage endCursor }
              nodes { number baseRefName headRefOid commits(last: 1) { nodes { commit { status { contexts { context state creator { login } } } } } } }
            }
          }
        }
        """;

    /// <summary>
    /// The sweep's stacks: every top the stacks listing names is judged; and every open pull request not into the base that
    /// the status poster left a success on is judged too, so one that is no longer a top, or whose stack can't be read (the
    /// listing failed), fails in place of that success. A failure here is the stacks' alone (StackFaults): pull requests into
    /// the base are judged exactly as with the rule off.
    /// </summary>
    static void AddStackTops(Session session, List<PullRequestFacts> prs)
    {
        var tops = new Dictionary<int, string>();
        string? unread = null;
        try
        {
            long? first = null;
            for (var page = 1; ; page++)
            {
                if (page > StackPages)
                    throw new InvalidOperationException($"more than {StackPages * 100} native stacks");
                using var doc = session.Rest($"repos/{session.Slug}/stacks?per_page=100&page={page}");
                var leads = doc.RootElement.EnumerateArray().Select(s => (long?)s.GetProperty("number").GetInt64()).FirstOrDefault();
                if (page > 1 && leads is not null && leads == first)
                    throw new InvalidOperationException("the stacks listing repeats a page");
                first = leads;
                foreach (var stack in doc.RootElement.EnumerateArray())
                    if (ReadStack(session, stack) is { Top: { } top } read && read.Layers.Count > 1)
                    {
                        foreach (var (member, _, _) in read.Layers) session.Stacks.TryAdd(member, read);
                        tops[top] = read.Layers[^1].Sha;
                    }
                if (doc.RootElement.GetArrayLength() == 0) break;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            unread = $"couldn't read the native stacks: {e.Message}";
            session.StackFaults.Enqueue((null, unread));
            tops.Clear();
        }
        session.Unlisted = new(null, [], unread);
        var standing = new Dictionary<int, string>();
        try
        {
            var (owner, name) = Split(session.Slug);
            string? cursor = null;
            do
            {
                var variables = new Dictionary<string, object> { ["owner"] = owner, ["name"] = name };
                if (cursor is not null) variables["cursor"] = cursor;
                using var doc = session.GraphQL(OffBaseQuery, variables);
                var page = doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequests");
                foreach (var node in page.GetProperty("nodes").EnumerateArray())
                    if (StandingSuccess(node, session.Config))
                        standing[node.GetProperty("number").GetInt32()] = node.GetProperty("headRefOid").GetString() ?? "";
                var info = page.GetProperty("pageInfo");
                cursor = info.GetProperty("hasNextPage").GetBoolean() ? info.GetProperty("endCursor").GetString() : null;
            }
            while (cursor is not null);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            session.StackFaults.Enqueue((null, $"couldn't list the pull requests off {session.Config.Base}, so a former top may keep a success: {e.Message}"));
        }
        foreach (var number in tops.Keys.Union(standing.Keys).Order())
        {
            try
            {
                FetchOne(session, number, checks: false, history: false, out var light);
                if (light.StackTop)
                {
                    prs.RemoveAll(p => p.Number == number);
                    prs.Add(light);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                session.StackFaults.Enqueue((tops.GetValueOrDefault(number) ?? standing.GetValueOrDefault(number), $"couldn't read #{number}: {e.Message}"));
            }
        }
    }

    /// <summary>An open pull request not into the base whose head carries the status poster's merge-rule success; one with no commit or no status has none.</summary>
    internal static bool StandingSuccess(JsonElement node, MergeRuleConfig config) =>
        node.GetProperty("baseRefName").GetString() != config.Base
        && node.GetProperty("commits").GetProperty("nodes").EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } last
        && last.TryGetProperty("commit", out var commit) && commit.ValueKind == JsonValueKind.Object
        && commit.GetProperty("status") is { ValueKind: JsonValueKind.Object } status
        && status.GetProperty("contexts").EnumerateArray().Any(s => s.GetProperty("context").GetString() == MergeRule.StatusContext
            && s.GetProperty("state").GetString() == "SUCCESS" && Login(s.GetProperty("creator")) == config.StatusPoster);

    /// <summary>The chain a verdict is about: the ordered layer heads, in sixteen hex digits. The top's success says it; a merge by hand or by the merge step checks it again first (--check-stack).</summary>
    internal static string StackFingerprint(IEnumerable<(int Number, string Sha, string Ref)> layers) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(" ", layers.Select(l => $"{l.Number}@{l.Sha.ToLowerInvariant()}")))))[..16];

    static int CheckStack(Session session, Dictionary<string, string> options, bool post, TextWriter output)
    {
        if (post || !options.TryGetValue("pr", out var asked) || !int.TryParse(asked, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            throw new ArgumentException("--check-stack needs --pr N and never --post.");
        int No(string why) { output.WriteLine($"stack-check: no #{number} reason={MergeRule.Printable(why)}"); return 1; }
        if (!session.StackTops)
            return No("MERGE_RULE_STACK_TOPS is not on");
        try
        {
            // Judged now, as the sweep would: every layer's evidence as it is at this moment, not only the heads.
            FetchOne(session, number, checks: false, history: false, out var light);
            if (!light.StackTop || light.StackProblem is not null)
                return No(light.StackProblem ?? (light.StackLayer ? "it is a layer under its native stack's top" : "it is not the top of a native stack"));
            var (pr, now) = Assess(session, light);
            var print = StackFingerprint(session.Stacks[number].Layers);
            if (now is not { State: "success" } || !now.Description.StartsWith($"Stack {print}: ", StringComparison.Ordinal))
                return No($"judged now it is {now?.State ?? "not judged"}: {now?.Description}");
            if (Previous(session.Config, pr) is not { State: "success" } standing || standing.Description?.StartsWith($"Stack {print}: ", StringComparison.Ordinal) != true)
                return No($"the status poster's merge-rule on {MergeRule.Short(pr.HeadSha)} is not a success for the chain {print}");
            output.WriteLine($"stack-check: yes #{number} head={pr.HeadSha} stack={print} layers={string.Join(",", session.Stacks[number].Layers.Select(l => $"#{l.Number}@{MergeRule.Short(l.Sha)}"))}");
            return 0;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return No($"unreadable: {e.Message}");
        }
    }


    internal const int MaxStackLayers = 40;

    /// <summary>A pull request's native stack on the base: its top and its open layers, lowest first, each with the head the listing gave; Top is null when it is in none. Error: the read failed, or the chain doesn't reach the base whole.</summary>
    internal sealed record StackRead(int? Top, IReadOnlyList<(int Number, string Sha, string Ref)> Layers, string? Error);

    /// <summary>One stack of GitHub's stacks answer, if it is open and on the base: null otherwise. The chain is whole when every member under the lowest open one has merged and none above it is closed.</summary>
    static StackRead? ReadStack(Session session, JsonElement stack)
    {
        if (!stack.GetProperty("open").GetBoolean() || stack.GetProperty("base").GetProperty("ref").GetString() != session.Config.Base)
            return null;
        var members = stack.GetProperty("pull_requests").EnumerateArray().ToList();
        static bool Open(JsonElement m) => m.GetProperty("state").GetString() == "open";
        var layers = members.Where(Open).Select(m => (m.GetProperty("number").GetInt32(), m.GetProperty("head").GetProperty("sha").GetString() ?? "", m.GetProperty("head").GetProperty("ref").GetString() ?? "")).ToList();
        if (layers.Count == 0)
            return null;
        var first = members.FindIndex(Open);
        var whole = members.Take(first).All(m => m.TryGetProperty("merged_at", out var merged) && merged.ValueKind == JsonValueKind.String) && members.Skip(first).All(Open);
        return new(layers[^1].Item1, layers, !whole ? "a layer of its native stack was closed without merging"
            : layers.Count > MaxStackLayers ? $"its native stack has {layers.Count} open layers (at most {MaxStackLayers} are judged)" : null);
    }

    /// <summary>The stack a pull request is in, read now (not from the evaluation's memory): a failed read is an Error with no top.</summary>
    static StackRead ReadStack(Session session, int number)
    {
        try
        {
            using var doc = session.Rest($"repos/{session.Slug}/stacks?pull_request={number}");
            foreach (var stack in doc.RootElement.EnumerateArray())
                if (ReadStack(session, stack) is { } read && read.Layers.Any(l => l.Number == number))
                    return read;
            return new(null, [], null);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new(null, [], $"couldn't read #{number}'s native stack: {e.Message}");
        }
    }

    /// <summary>A pull request's stack as this evaluation first read it, every member remembered from the one read; null with the rule off.</summary>
    static StackRead? StackOf(Session session, PullRequestFacts pr)
    {
        if (!session.StackTops || pr.State != "OPEN")
            return null;
        if (session.Stacks.TryGetValue(pr.Number, out var known))
            return known;
        // In a sweep the listing has said it all: a pull request it didn't name is in no stack (or, the listing unread, unknown), without a read each.
        if (session.Unlisted is { } unlisted)
            return session.Stacks.GetOrAdd(pr.Number, unlisted);
        var read = ReadStack(session, pr.Number);
        foreach (var (member, _, _) in read.Layers) session.Stacks.TryAdd(member, read);
        return session.Stacks.GetOrAdd(pr.Number, read);
    }

    /// <summary>
    /// What a pull request not into the base is: a stack's top (judged), a layer under one (judged only on its top), or neither.
    /// Fail closed: one the status poster already judged, whose stack can no longer be read or no longer has it on top, is still
    /// judged, to a failure that replaces what it had.
    /// </summary>
    static (bool Top, bool Layer, string? Problem) StackRole(Session session, PullRequestFacts pr)
    {
        var stack = StackOf(session, pr)!;
        if (stack.Top == pr.Number)
            return (true, false, stack.Error);
        var problem = stack.Error ?? (stack.Top is { } top ? $"#{top} is now the top of its native stack" : "it is no longer in a native stack");
        return Previous(session.Config, pr) is not null ? (true, false, problem) : (false, stack.Top is not null, null);
    }

    /// <summary>
    /// The verdict on a stack's top: its own, unless a layer under it doesn't pass at the exact head the stack listed, lowest
    /// first, each judged as a pull request into the base is but sized on its own base. The stack is read again afterwards:
    /// a head, a layer or the top that changed meanwhile fails it, as anything unreadable does. Never success on a guess.
    /// </summary>
    static MergeVerdict StackVerdict(Session session, PullRequestFacts top, MergeVerdict own)
    {
        MergeVerdict Fail(string why) => new("failure", MergeRule.Truncate(MergeRule.Printable($"Stack: {why}")), [why], []);
        if (top.StackProblem is { } problem)
            return Fail(problem);
        if (own.State is "failure" or "error")
            return own;
        var before = StackOf(session, top)!;
        // Each layer is into the head branch of the one under it, the lowest into the base: what GitHub lists as a stack must link so.
        string Under(int at) => at == 0 ? session.Config.Base : before.Layers[at - 1].Ref;
        if (top.BaseRef != Under(before.Layers.Count - 1))
            return Fail($"chain does not link: #{top.Number} is into {top.BaseRef}, not {Under(before.Layers.Count - 1)}");
        for (var at = 0; at < before.Layers.Count - 1; at++)
        {
            var (number, sha, _) = before.Layers[at];
            MergeVerdict? verdict;
            PullRequestFacts layer;
            try
            {
                // A layer read at this head earlier in this run (the judgement before a post is repeated) is not read again.
                (layer, verdict) = session.LayerVerdicts.GetOrAdd($"{number}@{sha}", _ =>
                {
                    FetchOne(session, number, checks: false, history: false, out var light);
                    return AssessOne(session, light.BaseRef == session.Config.Base ? light : light with { StackLayer = true, StackTop = false, StackProblem = null });
                });
            }
            catch (Exception e) when (IsReadFailure(e))
            {
                return MergeRule.ReadError(top with { Number = number, HeadSha = sha }, e.Message);
            }
            if (verdict is null || !SameSha(layer.HeadSha, sha))
            {
                session.LayerVerdicts.TryRemove($"{number}@{sha}", out _);
                return Fail($"layer #{number} moved or closed while it was judged");
            }
            if (layer.BaseRef != Under(at))
                return Fail($"chain does not link: #{number} is into {layer.BaseRef}, not {Under(at)}");
            if (verdict.State != "success")
                return verdict with { Description = MergeRule.Truncate($"Stack layer #{number}: {verdict.Description}") };
        }
        var after = ReadStack(session, top.Number);
        if (after.Top != top.Number || !after.Layers.SequenceEqual(before.Layers) || !SameSha(before.Layers[^1].Sha, top.HeadSha))
            return Fail(after.Error ?? "it moved while it was judged");
        // The verdict names the chain it is about: a merge is made only while the stack still reads to this fingerprint (--check-stack).
        return own with
        {
            Description = own.State == "success" ? MergeRule.Truncate($"Stack {StackFingerprint(before.Layers)}: {own.Description}") : own.Description,
            Reasons = [.. own.Reasons, $"native stack: {before.Layers.Count} layers judged at their heads ({string.Join(", ", before.Layers.Select(l => $"#{l.Number} {MergeRule.Short(l.Sha)}"))})"],
        };
    }

    /// <summary>
    /// The open pull requests whose head is <paramref name="head"/>, as the open list would give
    /// them (light facts), from the light list: only these are read in full, one query each, where
    /// the whole list is read twenty-five to a page. <paramref name="known"/> is the pull request
    /// the run is about, already read: it is among them whether or not the list has it yet. A list
    /// that fails after a page was read, or a pull request on the head that can't be read, gives
    /// the error with what was read, as FetchOpen does: no head gets success from it.
    /// </summary>
    static (List<PullRequestFacts> Prs, string? Error) FetchOnHead(Session session, string head, PullRequestFacts? known, bool tops = true)
    {
        var (owner, name) = Split(session.Slug);
        var numbers = new List<int>();
        string? error = null, cursor = null;
        var read = 0;
        do
        {
            var variables = new Dictionary<string, object> { ["owner"] = owner, ["name"] = name };
            if (!session.StackTops)
                variables["base"] = session.Config.Base;
            if (cursor is not null)
                variables["cursor"] = cursor;
            try
            {
                // With stack tops judged, a head may be a layer's: every base is listed, and StackJudged keeps what is judged.
                using var doc = session.GraphQL(session.StackTops ? LightAnyBaseQuery : LightQuery, variables);
                var page = doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequests");
                foreach (var node in page.GetProperty("nodes").EnumerateArray())
                {
                    read++;
                    if (SameSha(node.GetProperty("headRefOid").GetString() ?? "", head))
                        numbers.Add(node.GetProperty("number").GetInt32());
                }
                var info = page.GetProperty("pageInfo");
                cursor = info.GetProperty("hasNextPage").GetBoolean() ? info.GetProperty("endCursor").GetString() : null;
            }
            catch (Exception e) when (IsReadFailure(e) && read > 0)
            {
                error = e.Message;
                cursor = null;
            }
        }
        while (cursor is not null);
        var prs = new List<PullRequestFacts>();
        foreach (var number in numbers)
        {
            if (known is not null && known.Number == number)
            {
                prs.Add(known);
                continue;
            }
            try
            {
                FetchOne(session, number, checks: false, history: false, out var light);
                prs.Add(light);
            }
            catch (Exception e) when (IsReadFailure(e))
            {
                error ??= e.Message;
            }
        }
        if (known is not null && prs.All(p => p.Number != known.Number))
            prs.Add(known);
        return session.StackTops ? StackJudged(session, prs, error, tops) : (prs, error);
    }

    /// <summary>
    /// What is judged for the pull requests on one head: one into the base or a stack's top, itself; and for any member of a
    /// native stack, its top, since a layer's review, checks or push change the top's verdict. A layer by itself, or a pull
    /// request into another branch that is in no stack, is not judged.
    /// </summary>
    static (List<PullRequestFacts> Prs, string? Error) StackJudged(Session session, List<PullRequestFacts> prs, string? error, bool tops)
    {
        var judged = prs.Where(p => p.BaseRef == session.Config.Base || p.StackTop).ToList();
        foreach (var pr in prs)
            if (tops && !session.HeadLock && StackOf(session, pr) is { Top: { } top } && judged.All(j => j.Number != top))
                try
                {
                    FetchOne(session, top, checks: false, history: false, out var light);
                    judged.Add(light);
                }
                catch (Exception e) when (IsReadFailure(e))
                {
                    error ??= e.Message;
                }
        return (judged, error);
    }

    /// <summary>
    /// GraphQL gives only each context's newest status: when the newest receipt isn't from a
    /// listed poster, an earlier one from a poster still counts (a failure above all), so the
    /// history comes from REST.
    /// </summary>
    static PullRequestFacts WithReceiptHistory(Session session, PullRequestFacts facts)
    {
        if (!ReceiptsHidden(session.Config, facts))
            return facts;
        var contexts = ReceiptContexts(session.Config);
        var history = RestPages(session, $"repos/{session.Slug}/commits/{facts.HeadSha}/statuses")
            .Where(s => s.GetProperty("context").GetString() is { } c && contexts.Contains(c))
            .Select(s => new StatusFact(
                s.GetProperty("context").GetString()!,
                s.GetProperty("state").GetString() ?? "",
                s.GetProperty("description").GetString(),
                Login(s.GetProperty("creator")),
                DateTimeOffset.Parse(s.GetProperty("created_at").GetString()!, CultureInfo.InvariantCulture),
                s.TryGetProperty("target_url", out var url) && url.ValueKind == JsonValueKind.String ? url.GetString() : null))
            .ToList();
        return facts with { Statuses = facts.Statuses.Where(s => !contexts.Contains(s.Context)).Concat(history).ToList() };
    }

    /// <summary>The receipt contexts: the independent review's, and the second review's.</summary>
    static HashSet<string> ReceiptContexts(MergeRuleConfig config) =>
        new[] { config.IndependentReview.Context, config.CopilotWaiver.SecondReview }
            .Where(c => !string.IsNullOrWhiteSpace(c)).ToHashSet(StringComparer.Ordinal);

    /// <summary>Whether the newest receipt GraphQL shows isn't a listed poster's, so it may hide one that is.</summary>
    internal static bool ReceiptsHidden(MergeRuleConfig config, PullRequestFacts facts)
    {
        var contexts = ReceiptContexts(config);
        return facts.Statuses.Any(s => contexts.Contains(s.Context)
            && (s.Creator is null || !config.IndependentReview.Posters.Contains(s.Creator, StringComparer.OrdinalIgnoreCase)));
    }

    static IEnumerable<JsonElement> RestPages(Session session, string path)
    {
        for (var page = 1; ; page++)
        {
            using var doc = session.Rest($"{path}?per_page=100&page={page}");
            var items = doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
            foreach (var item in items)
                yield return item;
            if (items.Count < 100)
                yield break;
        }
    }

    /// <summary>
    /// One pull request's facts from the GraphQL fragment above. Its files come from FetchFull;
    /// read without checks, it's marked not fully read, which can fail it but never pass it.
    /// </summary>
    internal static PullRequestFacts ParseFacts(JsonElement pr, MergeRuleConfig config, bool arm64Waiver = false, IReadOnlySet<string>? postMerge = null)
    {
        var head = pr.GetProperty("headRefOid").GetString()!;
        var reviews = pr.GetProperty("reviews").GetProperty("nodes").EnumerateArray()
            .Select(r => new ReviewFact(
                r.GetProperty("author") is { ValueKind: JsonValueKind.Object } a ? a.GetProperty("login").GetString() ?? "" : "",
                r.GetProperty("author") is { ValueKind: JsonValueKind.Object } b && b.GetProperty("__typename").GetString() == "Bot",
                r.GetProperty("state").GetString() ?? "",
                r.GetProperty("commit") is { ValueKind: JsonValueKind.Object } c ? c.GetProperty("oid").GetString() : null,
                // A body that isn't there reads as one that says nothing, which doesn't count.
                r.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.String ? body.GetString() : null))
            .ToList();

        var statuses = new List<StatusFact>();
        var checks = new List<CheckFact>();
        RunFact? run = null, codeScanning = null;
        long? testedRunId = null;
        DateTimeOffset? testedAt = null;
        var checksRead = false;
        var commits = pr.GetProperty("commits").GetProperty("nodes").EnumerateArray().ToList();
        // The last commit is the head, unless the head moved between GraphQL's reads; then judge
        // nothing on it rather than another commit's statuses and checks.
        if (commits.Count == 1 && commits[0].GetProperty("commit") is var commit && SameSha(commit.GetProperty("oid").GetString() ?? "", head))
        {
            if (commit.GetProperty("status") is { ValueKind: JsonValueKind.Object } status)
                statuses = status.GetProperty("contexts").EnumerateArray()
                    .Select(s => new StatusFact(
                        s.GetProperty("context").GetString() ?? "",
                        (s.GetProperty("state").GetString() ?? "").ToLowerInvariant(),
                        s.GetProperty("description").GetString(),
                        Login(s.GetProperty("creator")),
                        DateTimeOffset.Parse(s.GetProperty("createdAt").GetString()!, CultureInfo.InvariantCulture),
                        s.TryGetProperty("targetUrl", out var url) && url.ValueKind == JsonValueKind.String ? url.GetString() : null))
                    .ToList();
            checksRead = commit.TryGetProperty("checkSuites", out var suites);
            if (checksRead)
                (run, codeScanning, checks) = ReadChecks(suites, config, arm64Waiver, postMerge, out testedRunId, out testedAt);
            // Every other status counts like a check; merge-rule is this verdict, and the receipts
            // are judged on their own terms above.
            var receiptContexts = ReceiptContexts(config);
            checks.AddRange(statuses
                .Where(s => s.Context != MergeRule.StatusContext && s.Context != SweepContext && !receiptContexts.Contains(s.Context))
                .Select(s => new CheckFact(s.Context, s.State switch { "success" => "success", "pending" or "expected" => "pending", _ => "failure" }, s.State)));
        }

        var labels = pr.GetProperty("labels").GetProperty("nodes").EnumerateArray().Select(l => l.GetProperty("name").GetString() ?? "").ToList();
        return new PullRequestFacts(
            pr.GetProperty("number").GetInt32(),
            pr.GetProperty("state").GetString() ?? "",
            pr.GetProperty("isDraft").GetBoolean(),
            pr.GetProperty("baseRefName").GetString() ?? "",
            head,
            labels,
            Files: [],
            FilesComplete: true,
            reviews,
            statuses,
            run,
            codeScanning)
        {
            Title = pr.TryGetProperty("title", out var title) ? title.GetString() ?? "" : "",
            Body = pr.TryGetProperty("body", out var prBody) && prBody.ValueKind == JsonValueKind.String ? prBody.GetString() ?? "" : "",
            CreatedAt = pr.TryGetProperty("createdAt", out var opened) && opened.ValueKind == JsonValueKind.String
                ? DateTimeOffset.Parse(opened.GetString()!, CultureInfo.InvariantCulture) : null,
            Checks = checks,
            FullyRead = checksRead,
            LabelsComplete = !Truncated(pr.GetProperty("labels"), labels.Count),
            TestedRunId = testedRunId,
            TestedAt = testedAt,
        };
    }

    /// <summary>
    /// A run of an ignore_workflow_paths file, by its executed file's path (a name anyone can take),
    /// under an event that runs main's copy, never one a pull request's edit of the file could start.
    /// </summary>
    static bool IgnoredRun(MergeRuleConfig config, JsonElement run) =>
        run.GetProperty("event").GetString() is "pull_request_target" or "workflow_run" or "schedule"
        && run.TryGetProperty("file", out var file) && file.ValueKind == JsonValueKind.Object
        && config.IgnoreWorkflowPaths.Contains(file.GetProperty("path").GetString() ?? "", StringComparer.Ordinal);

    /// <summary>
    /// Copilot's own review run (owner ruling Dec 18): GitHub starts it as a dynamic workflow whose one job is named
    /// copilot_reviewer, and under a hosted backlog it sits queued for long after everything else is green. The review
    /// it posts is still judged as a review (or waived); its check run is not judged as a check. Only GitHub starts a
    /// dynamic run, so a pull request's workflow can't take this exemption by naming a job so.
    /// </summary>
    static bool CopilotReviewRun(MergeRuleConfig config, JsonElement run, JsonElement suite)
    {
        if (run.GetProperty("event").GetString() != "dynamic")
            return false;
        var checkRuns = suite.GetProperty("checkRuns");
        var jobs = checkRuns.GetProperty("nodes");
        return jobs.GetArrayLength() > 0 && !Truncated(checkRuns, jobs.GetArrayLength())
            && jobs.EnumerateArray().All(cr => cr.GetProperty("name").GetString() == config.CopilotReviewer);
    }

    const string QualityGate = "quality-gate";
    const string FastRingGate = "quality-gate (fast ring)";

    /// <summary>
    /// The head's check runs, as the verdict reads them. A workflow that ran more than once on the
    /// head (a draft's run, then ready for review's; a cancelled run, then its replacement) counts
    /// by its latest run only, and a job retried within a run by its latest attempt. A run that finished
    /// cancelled never hides an older run of the same workflow that didn't (Dec 15: a newer duplicate,
    /// cancelled, hid the older run's green re-run and held armed pull requests on failure); only when
    /// every run was cancelled does the newest count. The merge
    /// rule's own workflows are left out (they're running while it judges), and CodeQL's workflow
    /// and code scanning's check are read apart, for their own messages.
    /// </summary>
    static (RunFact? CodeQlRun, RunFact? CodeQlCheck, List<CheckFact> Checks) ReadChecks(JsonElement connection, MergeRuleConfig config, bool arm64Waiver, IReadOnlySet<string>? postMerge,
        out long? testedRunId, out DateTimeOffset? testedAt)
    {
        testedRunId = null;
        testedAt = null;
        var suites = connection.GetProperty("nodes");
        RunFact? codeqlRun = null, codeqlCheck = null;
        long codeqlRunId = -1, codeqlCheckId = -1;
        var latestRun = new Dictionary<string, (long Id, JsonElement Suite)>(StringComparer.Ordinal);
        var otherApps = new Dictionary<string, (long Id, CheckFact Check)>(StringComparer.Ordinal);
        foreach (var suite in suites.EnumerateArray())
        {
            var slug = suite.GetProperty("app") is { ValueKind: JsonValueKind.Object } app ? app.GetProperty("slug").GetString() ?? "" : "";
            if (suite.GetProperty("workflowRun") is { ValueKind: JsonValueKind.Object } wr)
            {
                var workflow = wr.GetProperty("workflow").GetProperty("name").GetString() ?? "";
                var id = wr.GetProperty("databaseId").GetInt64();
                if (workflow == config.Codeql.Workflow)
                {
                    // The latest pull_request run: a ready-for-review rerun supersedes the draft's,
                    // which skipped everything. One that finished cancelled never hides an older one that didn't (Dec 15).
                    var cancelled = suite.GetProperty("status").GetString() == "COMPLETED" && suite.GetProperty("conclusion").GetString() == "CANCELLED";
                    var heldCancelled = codeqlRun is { Status: "COMPLETED", Conclusion: "CANCELLED" };
                    if (wr.GetProperty("event").GetString() == "pull_request"
                        && (codeqlRun is null || (cancelled == heldCancelled ? id > codeqlRunId : heldCancelled)))
                    {
                        codeqlRunId = id;
                        codeqlRun = new RunFact(suite.GetProperty("status").GetString() ?? "", suite.GetProperty("conclusion").GetString());
                    }
                    continue;
                }
                if (config.IgnoreWorkflows.Contains(workflow, StringComparer.Ordinal) || IgnoredRun(config, wr) || CopilotReviewRun(config, wr, suite))
                    continue;
                static bool Cancelled(JsonElement s) => s.GetProperty("status").GetString() == "COMPLETED" && s.GetProperty("conclusion").GetString() == "CANCELLED";
                if (!latestRun.TryGetValue(workflow, out var current)
                    || (Cancelled(suite) == Cancelled(current.Suite) ? id > current.Id : Cancelled(current.Suite)))
                    latestRun[workflow] = (id, suite);
                continue;
            }
            if (Truncated(suite.GetProperty("checkRuns"), suite.GetProperty("checkRuns").GetProperty("nodes").GetArrayLength()))
                otherApps[slug + "/"] = (long.MaxValue, new CheckFact(slug, "failure", "more checks than the rule reads"));
            foreach (var cr in suite.GetProperty("checkRuns").GetProperty("nodes").EnumerateArray())
            {
                var id = cr.GetProperty("databaseId").GetInt64();
                var name = cr.GetProperty("name").GetString() ?? "";
                // Code scanning's check comes from its own app, not from a workflow, so a workflow
                // job can't stand in for it by taking its name.
                if (slug == "github-advanced-security" && name == config.Codeql.Check)
                {
                    if (id > codeqlCheckId)
                    {
                        codeqlCheckId = id;
                        codeqlCheck = new RunFact(cr.GetProperty("status").GetString() ?? "", cr.GetProperty("conclusion").GetString());
                    }
                    continue;
                }
                var key = slug + "/" + name;
                if (!otherApps.TryGetValue(key, out var current) || id > current.Id)
                    otherApps[key] = (id, Classify(name, cr));
            }
        }
        // Freshness (shadow): the CI pull_request run the verdict counts, and when it was created, which approximates the main its merge was built on.
        if (latestRun.TryGetValue("CI", out var ci) && ci.Suite.GetProperty("workflowRun") is var ciRun
            && ciRun.GetProperty("event").GetString() == "pull_request")
        {
            testedRunId = ci.Id;
            if (ciRun.TryGetProperty("createdAt", out var created) && created.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(created.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
                testedAt = at;
        }
        var checks = new List<CheckFact>();
        if (Truncated(connection, suites.GetArrayLength()))
            checks.Add(new CheckFact("the head's checks", "failure", "more than the rule reads"));
        foreach (var (id, suite) in latestRun.Values)
        {
            var workflow = suite.GetProperty("workflowRun").GetProperty("workflow").GetProperty("name").GetString() ?? "";
            var status = suite.GetProperty("status").GetString();
            var conclusion = suite.GetProperty("conclusion").GetString();
            var runs = suite.GetProperty("checkRuns").GetProperty("nodes").EnumerateArray().ToList();
            if (Truncated(suite.GetProperty("checkRuns"), runs.Count))
                checks.Add(new CheckFact(workflow, "failure", "more jobs than the rule reads"));
            // A run still going is pending even when every job so far passed: a later job (one
            // that needs the others) hasn't started yet.
            if (status != "COMPLETED")
                checks.Add(new CheckFact(workflow, "pending", status?.ToLowerInvariant()));
            // A fast-ring attempt names its gate "quality-gate (fast ring)"; the full re-run that
            // promotes it (#8337) names it "quality-gate". Grouping by name would keep the retired
            // fast-ring gate's failure next to the green full gate, so a later full gate retires it,
            // but only once it is green: a pending or red full gate leaves the fast-ring gate standing.
            var fullGate = runs.Where(cr => cr.GetProperty("name").GetString() == QualityGate)
                .OrderByDescending(cr => cr.GetProperty("databaseId").GetInt64()).FirstOrDefault();
            var retiredBelow = fullGate.ValueKind == JsonValueKind.Object
                && fullGate.GetProperty("status").GetString() == "COMPLETED"
                && fullGate.GetProperty("conclusion").GetString() == "SUCCESS"
                    ? fullGate.GetProperty("databaseId").GetInt64() : long.MinValue;
            var jobs = runs.Where(cr => cr.GetProperty("name").GetString() != FastRingGate
                    || cr.GetProperty("databaseId").GetInt64() > retiredBelow)
                .GroupBy(cr => cr.GetProperty("name").GetString() ?? "")
                .Select(g => Classify(g.Key, g.MaxBy(cr => cr.GetProperty("databaseId").GetInt64())))
                .Select(c => arm64Waiver && id > 0 && workflow == "CI"
                    && suite.GetProperty("app") is { ValueKind: JsonValueKind.Object } source
                    && source.GetProperty("slug").GetString() == "github-actions"
                    && c.State == "failure" && config.Arm64Waiver?.Allows(c.Name, c.Detail) == true
                        ? c with { State = "success", WaivedRunId = id } : c)
                // A post-merge CI job (the catalog's tier) is shown, not counted: after the waiver,
                // so a waived job still needs its receipt.
                .Select(c => c.State != "success" && workflow == "CI" && postMerge?.Contains(c.Name) == true
                    && suite.GetProperty("app") is { ValueKind: JsonValueKind.Object } source
                    && source.GetProperty("slug").GetString() == "github-actions"
                        ? c with { State = "success", PostMerge = true } : c).ToList();
            checks.AddRange(jobs);
            var waivedFailure = conclusion == "FAILURE" && jobs.Any(c => c.WaivedRunId is not null || c.PostMerge)
                && jobs.All(c => c.State == "success")
                && jobs.Any(c => c.Name == "quality-gate" && c.Detail == "success")
                && !Truncated(suite.GetProperty("checkRuns"), runs.Count);
            // The run's own result counts too, jobs or none: one cancelled between jobs, or failed
            // expanding a later matrix, ends red with every job it made green; one that ended
            // before any job (a workflow file that doesn't parse) is startup_failure. GitHub
            // updates it when failed jobs are rerun, so a green retry clears it. Not
            // action_required: a run waiting for approval, as the review relay's do when Copilot's
            // review starts them.
            if (status == "COMPLETED" && conclusion is ("STARTUP_FAILURE" or "FAILURE" or "TIMED_OUT" or "CANCELLED") && !waivedFailure)
                checks.Add(new CheckFact(workflow, "failure", conclusion.ToLowerInvariant()));
        }
        checks.AddRange(otherApps.Values.Select(v => v.Check));
        return (codeqlRun, codeqlCheck, checks);
    }

    // A connection cut short (more nodes than the query asked for) could hide a failure.
    static bool Truncated(JsonElement connection, int read) =>
        connection.TryGetProperty("totalCount", out var total) && total.GetInt32() > read;

    // GitHub's own rule: success, skipped and neutral pass; anything still to finish is pending;
    // every other end (failure, cancelled, timed out, action required, stale...) fails.
    static CheckFact Classify(string name, JsonElement checkRun)
    {
        var status = checkRun.GetProperty("status").GetString();
        var conclusion = checkRun.GetProperty("conclusion").GetString();
        var state = status != "COMPLETED" ? "pending"
            : conclusion is "SUCCESS" or "SKIPPED" or "NEUTRAL" ? "success"
            : "failure";
        return new CheckFact(name, state, (status != "COMPLETED" ? status : conclusion)?.ToLowerInvariant());
    }

    static (string Owner, string Name) Split(string slug)
    {
        var parts = slug.Split('/');
        if (parts.Length != 2 || parts.Any(p => p.Length == 0))
            throw new ArgumentException($"--slug {slug} is not OWNER/REPO.");
        return (parts[0], parts[1]);
    }

    static readonly HashSet<string> Flags = new(StringComparer.Ordinal) { "post", "all", "allow-non-main", "coalesce", "force-sweep", "if-changed", "head-lock", "check-stack" };
    static readonly HashSet<string> Valued = new(StringComparer.Ordinal) { "pr", "sha", "slug", "config", "target-url", "summary", "plan", "carry" };

    static Dictionary<string, string> ParseOptions(IReadOnlyList<string> args)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i].StartsWith("--", StringComparison.Ordinal) ? args[i][2..] : null;
            if (name is not null && Flags.Contains(name))
                options[name] = "";
            else if (name is not null && Valued.Contains(name))
            {
                if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"--{name} needs a value.");
                options[name] = args[++i];
            }
            else
                throw new ArgumentException($"Unexpected argument '{args[i]}'.");
        }
        return options;
    }
}
