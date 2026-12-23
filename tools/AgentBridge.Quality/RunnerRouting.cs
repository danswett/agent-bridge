using System.Text.Json;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality;

/// <summary>
/// The routing guard for the self-hosted <c>ab-ci</c> runners (quality/README.md, "CI: speed, runners and what gates
/// main"). agent-bridge is a public repository and those runners persist between jobs, so a job may take one only
/// for a push or a pull request whose head is this repository: never a fork, and never in a workflow that
/// <c>pull_request_target</c> or <c>workflow_run</c> can run, except the pinned main-only merge-rule backstop.
/// Each <c>runs-on</c> is read as a GitHub expression: every
/// value it can resolve to that may name a self-hosted runner must be reached only through both whole conjuncts of
/// <see cref="Guard"/>, compared after normalizing spacing and parentheses. A runner group, a bare self-hosted label,
/// or a runner named by something the workflow doesn't hold (a variable, an input, the event) is a violation. It fails
/// closed (R8b, Quality B221/B222 on #3831): a value is hosted only when it resolves to a known hosted label, a matrix
/// only when every value (include: too) does, or it is the one named key, ci.yml product's product-os, whose values
/// CiRunnerResolutionTests pins to <see cref="ProductRunners"/>. The self-hosted value is literal, or a pinned
/// choice among literals: <see cref="ProductPools"/>, <see cref="ControlPools"/>, <see cref="CompletePools"/>, <see cref="LinuxPools"/>,
/// <see cref="LinuxLightPools"/>, <see cref="PrLightControlPools"/>, <see cref="PrLightCompletePools"/> or <see cref="PrLightGatePools"/>.
/// </summary>
static partial class RunnerRouting
{
    // The whole guard, as quality/README.md gives it. The repository variable lets one setting flip the pool off.
    internal const string Guard = "vars.AB_CI_SELF_HOSTED == 'true' && (github.event_name == 'push' || github.event.pull_request.head.repo.full_name == github.repository)";
    // Disjoint Windows labels apply without inventory admission; Linux always needs its own idle snapshot. A release dispatch
    // (Dispatch) takes the release pool, ab-ci-release, which has no ab-ci label (ab-ci-smoke.yml runs on bare ab-ci), for
    // Linux as for Windows (LinuxPools). With AB_CI_MAIN_SHARD_LABEL and the static main-push list, a main push's Windows shards
    // also need ab-ci-main-shard, which SRE leaves off at least one ab-ci-main runner, so plan never waits behind shards.
    internal const string ProductPools = "matrix.os == 'ubuntu-latest' && (" + LinuxPools + ") || github.event_name == 'push' && (needs.runner-pool.result == 'success' && contains(fromJSON(needs.runner-pool.outputs.borrow || '[]'), matrix.shard) && '[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\",\"ab-ci-pr\"]' || vars.AB_CI_MAIN_SHARD_LABEL == 'true' && vars.AB_CI_MAIN_PUSH_SHARDS != '' && '[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\",\"ab-ci-main\",\"ab-ci-main-shard\"]' || '[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\",\"ab-ci-main\"]') || github.event_name == 'workflow_dispatch' && '[\"self-hosted\",\"windows\",\"x64\",\"ab-ci-release\"]' || '[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\",\"ab-ci-pr\"]'";
    // ci.yml plan (Windows) and the light jobs (Linux): main's pool on a push, the release pool on a release dispatch.
    internal const string ControlPools = "github.event_name == 'workflow_dispatch' && '[\"self-hosted\",\"windows\",\"x64\",\"ab-ci-release\"]' || '[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\",\"ab-ci-main\"]'";
    // ci.yml product-complete: as ControlPools, and the release pool on a main push while plan read no release of main in flight.
    internal const string CompletePools = "(github.event_name == 'workflow_dispatch' || needs.plan.outputs.release == 'false') && '[\"self-hosted\",\"windows\",\"x64\",\"ab-ci-release\"]' || '[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\",\"ab-ci-main\"]'";
    // ci.yml plan, product-complete and quality-gate for a same-repo pull request with AB_CI_PR_LIGHT (Dec 17: their hosted pickups
    // starved every run behind a full hosted queue): the reserved light lane, ab-ci-pr-light, on the pull-request machines. It has
    // no ab-ci label, so no shard, smoke or inventory admission takes it, and no main, release or Linux pool is reachable from a
    // pull request: the pull_request arm comes first and is always truthy. Otherwise ControlPools / CompletePools, unchanged.
    internal const string PrLightPool = "'[\"self-hosted\",\"windows\",\"x64\",\"ab-ci-pr-light\"]'";
    internal const string PrLightControlPools = "github.event_name == 'pull_request' && " + PrLightPool + " || " + ControlPools;
    internal const string PrLightCompletePools = "github.event_name == 'pull_request' && " + PrLightPool + " || " + CompletePools;
    internal const string PrLightOn = "github.event_name == 'pull_request' && vars.AB_CI_PR_LIGHT == 'true'";
    internal const string LinuxPools = "github.event_name == 'workflow_dispatch' && '[\"self-hosted\",\"linux\",\"x64\",\"ab-ci-release\"]' || '[\"self-hosted\",\"linux\",\"x64\",\"ab-ci-linux\"]'";
    // ci.yml light-node, light-dotnet and light-pwa: as LinuxPools, but with AB_CI_LINUX_LIGHT_LABEL exactly 'true' (Dec 21, SRE plan 17)
    // ab-ci-linux-light, a label SRE gives Linux runners that take no product shard as well as ab-ci-linux ones.
    internal const string LinuxLightPools = "github.event_name == 'workflow_dispatch' && '[\"self-hosted\",\"linux\",\"x64\",\"ab-ci-release\"]' || vars.AB_CI_LINUX_LIGHT_LABEL == 'true' && '[\"self-hosted\",\"linux\",\"x64\",\"ab-ci-linux-light\"]' || '[\"self-hosted\",\"linux\",\"x64\",\"ab-ci-linux\"]'";
    // ci.yml quality-gate: main's pool on a push, the release pool's Linux runners on a release dispatch (AB_CI_RELEASE_RUNNER),
    // and the light pool for a pull request (AB_CI_PR_LIGHT), as PrLightControlPools.
    internal const string GatePools = "github.event_name == 'workflow_dispatch' && '[\"self-hosted\",\"linux\",\"x64\",\"ab-ci-release\"]' || '[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\",\"ab-ci-main\"]'";
    internal const string PrLightGatePools = "github.event_name == 'pull_request' && " + PrLightPool + " || " + GatePools;
    internal const string TrustedMainControl = "${{ vars.AB_CI_SELF_HOSTED == 'true' && github.ref == 'refs/heads/main' && fromJSON('[\"self-hosted\",\"windows\",\"x64\",\"ab-ci\",\"ab-ci-main\"]') || 'ubuntu-latest' }}";
    // A main push also takes the static lists in AB_CI_MAIN_PUSH_SHARDS and AB_CI_MAIN_PUSH_LINUX_SHARDS ("7,5,6"); unset admits none.
    // The Linux list needs AB_CI_LINUX_PRODUCT or AB_CI_MAIN_LINUX (a main push's own switch: #7594 turned the first off for pull
    // requests, and main's Ubuntu shards went back to the hosted queue with them); runner-pool's admission needs the first alone.
    // A main push that plan spilled (main-spill: ab-ci-main backed up) takes no self-hosted Windows slot: not the static list,
    // not runner-pool's admission and, without AB_CI_RUNNER_POOLS, not every shard; its Windows shards run hosted.
    // A release dispatch (use_ab_ci) needs no admission: every Windows shard queues for ab-ci-release (runner-pool skips it), while
    // ProductHybrid's Windows arm still requires AB_CI_SELF_HOSTED for it, so the master switch sends it hosted. Its Ubuntu
    // shards stay hosted unless AB_CI_RELEASE_LINUX_SHARDS ("2,3,4") lists them (shard 1, the relay container, never).
    // A same-repo pull request with AB_CI_PR_STATIC_SHARDS set ("5,6,7,8,9") sends exactly the listed Windows shards to ab-ci-pr,
    // unadmitted, and the rest hosted; runner-pool is skipped for every pull request then, so no pull-request run needs the
    // automation App's key or a hosted pickup to read the inventory. A fixes-main pull request ignores the list (all hosted).
    // With AB_CI_MAIN_BORROW_PR a main push's shards in runner-pool's borrow list (no ab-ci-main runner idle; never shard 7, the
    // NuGet cache writer) queue for ab-ci-pr instead, main-spill or not: an idle PR runner beats the hosted queue (SRE's C1-C4).
    internal const string PrStaticOn = "github.event_name == 'pull_request' && vars.AB_CI_PR_STATIC_SHARDS != '' && !contains(github.event.pull_request.labels.*.name, 'fixes-main')";
    internal const string PrStaticShards = "contains(format(',{0},', " + PrStaticOn + " && vars.AB_CI_PR_STATIC_SHARDS || ''), format(',{0},', matrix.shard))";
    internal const string ProductCapacity = "(needs.runner-pool.result == 'success' && contains(fromJSON(needs.runner-pool.outputs.borrow || '[]'), matrix.shard) || needs.plan.outputs.main-spill != 'true' && (" + PrStaticShards + " || !(" + PrStaticOn + ") && (vars.AB_CI_RUNNER_POOLS != 'true' || github.event_name == 'workflow_dispatch' || contains(fromJSON(needs.runner-pool.outputs.shards || '[]'), matrix.shard) || " + MainPushShards + ")))";
    internal const string MainPushShards = "contains(format(',{0},', github.event_name == 'push' && github.ref == 'refs/heads/main' && vars.AB_CI_MAIN_PUSH_SHARDS || ''), format(',{0},', matrix.shard))";
    internal const string MainPushLinuxShards = "contains(format(',{0},', github.event_name == 'push' && github.ref == 'refs/heads/main' && vars.AB_CI_MAIN_PUSH_SHARDS != '' && vars.AB_CI_MAIN_PUSH_LINUX_SHARDS || ''), format(',{0},', matrix.shard))";
    internal const string ReleaseLinuxShards = "contains(format(',{0},', github.event_name == 'workflow_dispatch' && vars.AB_CI_SELF_HOSTED == 'true' && vars.AB_CI_RELEASE_LINUX_SHARDS || ''), format(',{0},', matrix.shard))";
    internal const string ProductHybrid = "${{ ((matrix.os == 'ubuntu-latest' && github.event_name != 'workflow_dispatch' && matrix.shard != '1' && (vars.AB_CI_LINUX_PRODUCT == 'true' && contains(fromJSON(needs.runner-pool.outputs.ubuntu-product || '[]'), matrix.shard) || (vars.AB_CI_LINUX_PRODUCT == 'true' || vars.AB_CI_MAIN_LINUX == 'true') && " + MainPushLinuxShards + ")) || (matrix.os == 'ubuntu-latest' && matrix.shard != '1' && " + ReleaseLinuxShards + ") || (matrix.os == 'windows-latest' && (github.event_name == 'push' || github.event_name == 'workflow_dispatch' && vars.AB_CI_SELF_HOSTED == 'true' || github.event_name != 'workflow_dispatch' && (vars.AB_CI_PR_SHARDS == 'true' && (vars.AB_CI_RUNNER_POOLS == 'true' || vars.AB_CI_PR_STATIC_SHARDS != '' || matrix.shard == '8' || matrix.shard == '9'))) && "
        + ProductCapacity + ")) && ((" + Guard + ") || " + Dispatch + ") && fromJSON(" + ProductPools + ") || matrix.os }}";
    static readonly string[] Privileged = ["pull_request_target", "workflow_run"];
    // What the native plan producer may put in ci.yml product's matrix; the source pin holds the ordered map.
    internal static readonly string[] ProductRunners = ["ubuntu-latest", "windows-latest", "windows-11-arm"];
    const string ProductMatrix = "${{ fromJSON(needs.plan.outputs.product-os) }}";
    static readonly HashSet<string> Needed = [.. Conjuncts(Expr.Parse(Guard)).Select(c => c.ToString())];
    // The one alternative (R8b): a run by hand on main with use_ab_ci, to try the pool before the variable flips, or (ci.yml
    // plan, product's Windows shards, product-complete and the light jobs) to run a release dispatch on the release pool, ab-ci-release. Only
    // people with write access can dispatch, and only main's workflow runs. Exactly "(guard) || <this>", as one conjunct.
    internal const string Dispatch = "github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/main' && inputs.use_ab_ci";
    static readonly string GuardOrDispatch = Expr.Parse($"({Guard}) || {Dispatch}").ToString();

    // The labels only: not "--deny-self-hosted-runners", which names an option, not a runner.
    [GeneratedRegex(@"(?<![\w-])(ab-ci(?:-main-shard|-main|-pr-light|-pr|-linux-light|-linux|-release|-control)?|self-hosted)(?![\w-])", RegexOptions.IgnoreCase)]
    private static partial Regex Label();
    [GeneratedRegex(@"^\s*\$\{\{(.*)\}\}\s*$", RegexOptions.Singleline)]
    private static partial Regex WholeExpression();
    // An allowlist of GitHub-hosted forms (R8b): ubuntu-*, windows-latest, windows-20xx, windows-11-arm, macos-*.
    // Anything else, "windows-x64" included, may be a self-hosted pool's label.
    [GeneratedRegex(@"^(ubuntu-[a-z0-9.-]+|windows-(latest|20\d\d|11-arm)|macos-[a-z0-9.-]+)$")]
    private static partial Regex Hosted();

    public static IReadOnlyList<string> Violations(string yaml, string file)
    {
        var stream = new YamlStream();
        // A file this check can't read (a key given twice, say) fails it: unread is never safe.
        try { stream.Load(new StringReader(yaml)); }
        catch (Exception e) when (e is YamlDotNet.Core.YamlException or ArgumentException) { return [$"{file} isn't YAML this check can read: {e.Message}"]; }
        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root) { return []; }
        if (!root.Children.TryGetValue(new YamlScalarNode("jobs"), out var jobsNode) || jobsNode is not YamlMappingNode map) { return []; }
        var jobs = map.Children.Where(p => p.Key is YamlScalarNode && p.Value is YamlMappingNode)
            .ToDictionary(p => ((YamlScalarNode)p.Key).Value!, p => (YamlMappingNode)p.Value, StringComparer.Ordinal);
        var privileged = Triggers(root).Intersect(Privileged).ToList();
        // The dispatch alternative reads inputs.use_ab_ci: only a boolean input is safe ('false' as a string is truthy).
        var booleanDispatch = DispatchInputType(root, "use_ab_ci") == "boolean";
        var problems = new List<string>();
        // R8c (#4306 P3-1): a merge key at the root or under jobs: brings in jobs this check never reads: fail closed.
        if (root.Children.Keys.Concat(map.Children.Keys).Any(k => k is YamlScalarNode { Value: "<<" }))
        {
            problems.Add($"{file} uses a YAML merge key (<<) at the root or under jobs:, which can bring in jobs this check doesn't read");
            jobs.Remove("<<");
        }
        foreach (var (name, job) in jobs)
        {
            // Where a runner is chosen: the job's runs-on, and, for a reusable workflow's caller, each input that names the
            // pool (the callee's runs-on reads it as inputs.*, which it must guard in its own file).
            var routes = new List<YamlNode>();
            if (job.Children.TryGetValue(new YamlScalarNode("runs-on"), out var runsOn)) { routes.Add(runsOn); }
            if (job.Children.ContainsKey(new YamlScalarNode("uses")) && job.Children.TryGetValue(new YamlScalarNode("with"), out var with) && with is YamlMappingNode inputs)
            {
                routes.AddRange(inputs.Children.Values.Where(v => Label().IsMatch(Text(v))));
            }
            if (routes.Count == 1 && (TrustedMainJob(file, name, job, routes[0]) || TrustedControlJob(file, name, job, routes[0]))) { continue; }
            // The control runner carries the merge-rule App's key: no other job may name it, guarded or not.
            if (routes.Any(r => Text(r).Contains("ab-ci-control", StringComparison.OrdinalIgnoreCase))) { problems.Add($"{file} job {name} names ab-ci-control, which only merge-rule.yml's evaluate job may, as {TrustedControl}"); }
            var whys = routes.Select(r => Unguarded(r, value => MaySelfHost(value, job, name, file))).OfType<string>().ToList();
            if (file == "ci.yml" && name == "product" && jobs.ContainsKey("product-complete")
                && (runsOn is not YamlScalarNode { Value: { } route }
                    || Regex.Replace(route, @"\s+", " ").Trim() != ProductHybrid))
                problems.Add("ci.yml product must preserve hybrid routing: main on ab-ci, PR Windows shards on guarded ab-ci only with AB_CI_PR_SHARDS (8-9 without AB_CI_RUNNER_POOLS), forks and master-off hosted; with AB_CI_RUNNER_POOLS, disjoint pools, idle shards only, the rest hosted; a release dispatch's Windows shards on ab-ci-release");
            // A merge key (<<) can bring in runs-on, a matrix or a row this check never sees: fail closed (R8b P2).
            if (HasMergeKey(job)) { whys.Add("it uses a YAML merge key (<<), which this check doesn't follow"); }
            if (!booleanDispatch && routes.Any(r => Text(r).Contains("inputs.use_ab_ci", StringComparison.Ordinal)))
            {
                problems.Add($"{file} job {name} reads inputs.use_ab_ci, which must be a workflow_dispatch input of type: boolean (as a string, 'false' is truthy)");
            }
            if (whys.Count == 0) { continue; }
            if (whys.FirstOrDefault(w => w.Length > 0) is { } why) { problems.Add($"{file} job {name} can run on a self-hosted runner without the guard ({Guard}) around it: {why}"); }
            foreach (var trigger in privileged) { problems.Add($"{file} job {name} can take a self-hosted runner in a workflow that a {trigger} can run"); }
        }
        return problems;
    }

    // The scheduled jobs that may take main's pool (ab-ci-main): merge-rule.yml's backstop, and main-lane-yield.yml's yield
    // (MainLaneYield, behind AB_CI_LANE_YIELD). A schedule runs main's copy only. Each pinned by file, job and its exact if.
    static readonly (string File, string Job, string If)[] TrustedMainJobs =
    [
        ("merge-rule.yml", "backstop", "github.event_name == 'schedule'"),
        ("main-lane-yield.yml", "yield", "github.event_name == 'schedule' && vars." + MainLaneYield.Variable + " == 'true'"),
    ];

    static bool TrustedMainJob(string file, string name, YamlMappingNode job, YamlNode route)
    {
        if (!TrustedMainJobs.Any(t => t.File == file && t.Job == name) || HasMergeKey(job)
            || !job.Children.TryGetValue("if", out var condition) || !TrustedMainJobs.Contains((file, name, Text(condition)))
            || Regex.Replace(Text(route), @"\s+", " ").Trim() != TrustedMainControl
            || !job.Children.TryGetValue("steps", out var node) || node is not YamlSequenceNode steps) return false;
        var commands = steps.Children.OfType<YamlMappingNode>().ToList();
        var checkouts = commands.Where(s => s.Children.TryGetValue("uses", out var uses)
            && Text(uses).StartsWith("actions/checkout@", StringComparison.OrdinalIgnoreCase)).ToList();
        return checkouts.Count == 1 && !checkouts[0].Children.ContainsKey("if")
            && !checkouts[0].Children.ContainsKey("continue-on-error")
            && checkouts[0].Children.TryGetValue("with", out var options) && options is YamlMappingNode with
            && with.Children.Count == 2 && with.Children.TryGetValue("ref", out var source) && Text(source) == "main"
            && with.Children.TryGetValue("persist-credentials", out var persist) && Text(persist) == "false"
            && commands.All(s => !s.Children.TryGetValue("run", out var run) || !Text(run).Contains("${{", StringComparison.Ordinal));
    }

    // The merge rule's judge on its control runner (Engineering, Dec 17 2026; quality/README.md, "The merge rule's control
    // runner"). That runner's own start hook refuses every job but main's copy of merge-rule.yml, so this one job may take
    // it although pull_request_target and workflow_run start the workflow. Pinned whole: the route, the environment that
    // holds the key, one checkout of main with no credentials kept, and no expression written into a script. Review, Dec 18:
    // also no container or service (they would start beside the steps), only the actions the job has today, and no script that
    // fetches a pull request.
    internal const string TrustedControl = "${{ vars.AB_CI_CONTROL_RUNNER == 'true' && fromJSON('[\"self-hosted\",\"linux\",\"x64\",\"ab-ci-control\"]') || 'ubuntu-latest' }}";

    static bool TrustedControlJob(string file, string name, YamlMappingNode job, YamlNode route)
    {
        if (file != "merge-rule.yml" || name != "evaluate" || HasMergeKey(job)
            || Regex.Replace(Text(route), @"\s+", " ").Trim() != TrustedControl
            || !job.Children.TryGetValue("environment", out var environment) || Text(environment) != "merge-rule"
            || job.Children.ContainsKey("container") || job.Children.ContainsKey("services") || job.Children.ContainsKey("uses")
            || !job.Children.TryGetValue("steps", out var node) || node is not YamlSequenceNode steps) return false;
        var commands = steps.Children.OfType<YamlMappingNode>().ToList();
        var checkouts = commands.Where(s => s.Children.TryGetValue("uses", out var uses)
            && Text(uses).StartsWith("actions/checkout@", StringComparison.OrdinalIgnoreCase)).ToList();
        return checkouts.Count == 1 && checkouts[0].Children.TryGetValue("with", out var options) && options is YamlMappingNode with
            && with.Children.TryGetValue("ref", out var source) && Text(source) == "main" && !with.Children.ContainsKey("repository")
            && with.Children.TryGetValue("persist-credentials", out var persist) && Text(persist) == "false"
            && commands.All(s => !s.Children.TryGetValue("uses", out var uses) || ControlActions.Contains(Text(uses).Split('@')[0], StringComparer.OrdinalIgnoreCase))
            && commands.All(s => !s.Children.TryGetValue("run", out var run) || !Text(run).Contains("${{", StringComparison.Ordinal)
                && !Text(run).Contains("gh pr checkout", StringComparison.OrdinalIgnoreCase) && !Text(run).Contains("refs/pull/", StringComparison.OrdinalIgnoreCase));
    }
    static readonly string[] ControlActions = ["actions/checkout", "actions/cache", "actions/setup-dotnet", "actions/create-github-app-token"];

    // Whether a job's runner may be anything but known hosted labels, guarded or not: CachePolicy's ab-ci test (B221 P1-2).
    internal static bool MayRunSelfHosted(YamlMappingNode job, string name, string file)
        => HasMergeKey(job) || job.Children.TryGetValue(new YamlScalarNode("runs-on"), out var runsOn) && Unguarded(runsOn, v => MaySelfHost(v, job, name, file)) is not null;

    static bool HasMergeKey(YamlNode node) => node switch
    {
        YamlMappingNode m => m.Children.Any(p => p.Key is YamlScalarNode { Value: "<<" } || HasMergeKey(p.Value)),
        YamlSequenceNode s => s.Children.Any(HasMergeKey),
        _ => false,
    };

    // null: never self-hosted. "": self-hosted only behind the whole guard. Otherwise why not.
    static string? Unguarded(YamlNode runsOn, Func<Expr, bool> maySelfHost)
    {
        if (runsOn is YamlMappingNode mapping)
        {
            if (mapping.Children.ContainsKey(new YamlScalarNode("group"))) { return "a runner group"; }
            return mapping.Children.TryGetValue(new YamlScalarNode("labels"), out var labels) ? Unguarded(labels, maySelfHost) : null;
        }
        if (runsOn is YamlSequenceNode sequence)
        {
            var each = sequence.Children.Select(item => Unguarded(item, maySelfHost)).Where(w => w is not null).ToList();
            return each.Count == 0 ? null : each.FirstOrDefault(w => w!.Length > 0) ?? "";
        }
        var text = (runsOn as YamlScalarNode)?.Value ?? "";
        if (!text.Contains("${{", StringComparison.Ordinal)) { return Hosted().IsMatch(text.Trim()) ? null : $"the label {text.Trim()}, not a known hosted one"; }
        var whole = WholeExpression().Match(text);
        Expr expr;
        try { expr = whole.Success && !whole.Groups[1].Value.Contains("${{", StringComparison.Ordinal) ? Expr.Parse(whole.Groups[1].Value) : throw new FormatException(); }
        catch (FormatException) { return $"{text.Trim()} isn't one expression this check can read"; }
        var reachable = Values(expr, []).Where(v => maySelfHost(v.Value)).ToList();
        // A label anywhere but the guarded value (tested, say) is no guard: fail.
        if (reachable.Count == 0) { return Label().IsMatch(text) ? $"{text.Trim()} names the pool, but not as the guarded value" : null; }
        var open = reachable.FirstOrDefault(v => !Needed.IsSubsetOf(v.Conditions) && !v.Conditions.Contains(GuardOrDispatch));
        if (open.Value is not null) { return $"{open.Value} is reached without it"; }
        // The whole shape: GUARD (with any narrowing && conditions) && <the one self-hosted value> || <one hosted fallback>.
        // A second ||, a second self-hosted arm or no hosted fallback is a violation even when each piece is guarded.
        var shaped = expr is Expr.Or { Arms: [Expr.And pool, var fallback] } && reachable.Count == 1
            && ReferenceEquals(reachable[0].Value, pool.Arms[^1]) && PoolLiteral(pool.Arms[^1]) && fallback is not (Expr.Or or Expr.And) && !maySelfHost(fallback);
        return shaped ? "" : $"{text.Trim()} isn't {Guard} && <self-hosted label> || <hosted label>";
    }

    // Every value an expression can resolve to, with the conjuncts that must all hold for it.
    static IEnumerable<(Expr Value, HashSet<string> Conditions)> Values(Expr expr, HashSet<string> conditions) => expr switch
    {
        Expr.Or or => or.Arms.SelectMany(arm => Values(arm, conditions)),
        Expr.And and => Values(and.Arms[^1], [.. conditions, .. and.Arms[..^1].SelectMany(Conjuncts).Select(c => c.ToString())]),
        _ => [(expr, conditions)],
    };

    static IEnumerable<Expr> Conjuncts(Expr expr) => expr is Expr.And and ? and.Arms.SelectMany(Conjuncts) : [expr];

    // The self-hosted value: a literal label, fromJSON of a literal list naming one, or a pinned choice among literals.
    static readonly HashSet<string> Choices = [.. new[] { ProductPools, ControlPools, CompletePools, LinuxPools, LinuxLightPools, PrLightControlPools, PrLightCompletePools, PrLightGatePools }.Select(c => Expr.Parse(c).ToString())];
    static bool PoolLiteral(Expr value) => value is Expr.Literal { Value: string s } && Label().IsMatch(s)
        || value is Expr.Call { Name: var n, Args: [var arg] } && n.Equals("fromJSON", StringComparison.OrdinalIgnoreCase)
            && (arg is Expr.Literal { Value: string json } && Label().IsMatch(json) || Choices.Contains(arg.ToString()));

    // Whether a value may be anything but a known hosted label. Unknown, unresolved or computed: yes (fail closed).
    static bool MaySelfHost(Expr value, YamlMappingNode job, string name, string file) => value switch
    {
        Expr.Literal { Value: string s } => !Hosted().IsMatch(s),
        Expr.Literal or Expr.Compare or Expr.Not => false,
        Expr.Call { Name: var n, Args: [Expr.Literal { Value: string json }] } when n.Equals("fromJSON", StringComparison.OrdinalIgnoreCase) => !HostedJson(json),
        Expr.Path { Text: var p } when p.StartsWith("matrix.", StringComparison.Ordinal) => !HostedMatrix(job, p["matrix.".Length..], name, file),
        _ => true,
    };

    static bool HostedJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var values = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToList() : [doc.RootElement];
            return values.Count > 0 && values.All(v => v.ValueKind == JsonValueKind.String && Hosted().IsMatch(v.GetString()!));
        }
        catch (JsonException) { return false; }
    }

    // A matrix key is hosted when every value it can take is a literal hosted label: its list, each include: row, and
    // rows an expression builds from literals alone. Or it is ci.yml product's named key, pinned by the tests.
    static bool HostedMatrix(YamlMappingNode job, string key, string name, string file)
    {
        if (!job.Children.TryGetValue(new YamlScalarNode("strategy"), out var st) || st is not YamlMappingNode strategy
            || !strategy.Children.TryGetValue(new YamlScalarNode("matrix"), out var m) || m is not YamlMappingNode matrix) { return false; }
        // R8b P2: include under another spelling, or a merge key (<<) in the matrix or a row, can carry a row this check
        // wouldn't read: fail closed.
        if (matrix.Children.Keys.Any(k => k is YamlScalarNode { Value: { } s } && (s == "<<" || s != "include" && s.Equals("include", StringComparison.OrdinalIgnoreCase)))) { return false; }
        var values = new List<string>();
        var include = matrix.Children.TryGetValue(new YamlScalarNode("include"), out var inc) ? inc : null;
        // GitHub reads context keys case-insensitively: OS and os are one key, so both spellings count, and two fail.
        var owns = matrix.Children.Where(p => p.Key is YamlScalarNode { Value: { } k } && k.Equals(key, StringComparison.OrdinalIgnoreCase)).ToList();
        if (owns.Count > 1) { return false; }
        switch (owns.Count == 1 ? owns[0].Value : null)
        {
            case YamlScalarNode { Value: var v } when Regex.Replace(v ?? "", @"\s+", " ").Trim() == ProductMatrix:
                return file == "ci.yml" && name == "product" && key == "os" && include is null;
            case YamlScalarNode { Value: var v } when v is null || v.Contains("${{", StringComparison.Ordinal): return false;
            case YamlScalarNode { Value: { } v }: values.Add(v); break;
            case YamlSequenceNode list when list.Children.All(i => i is YamlScalarNode { Value: { } x } && !x.Contains("${{", StringComparison.Ordinal)):
                values.AddRange(list.Children.Select(i => ((YamlScalarNode)i).Value!)); break;
            case null: break;
            default: return false;
        }
        switch (include)
        {
            case YamlSequenceNode rows:
                foreach (var row in rows.Children)
                {
                    if (row is not YamlMappingNode r) { return false; }
                    if (HasMergeKey(r)) { return false; }
                    var cells = r.Children.Where(p => p.Key is YamlScalarNode { Value: { } k } && k.Equals(key, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (cells.Count == 0) { continue; }
                    if (cells.Count > 1 || cells[0].Value is not YamlScalarNode { Value: { } c } || c.Contains("${{", StringComparison.Ordinal)) { return false; }
                    values.Add(c);
                }
                break;
            // Rows an expression builds from literals: every string it can yield is parsed as JSON, never scraped (B421 P2-1).
            // B226 holds there: Strings refuses any read in a value position, so nothing the workflow doesn't hold reaches a row.
            // A condition (an && arm before the last) only chooses among the literal rows, so it may read vars or needs
            // (the release train's Arm64 app leg, docs/design/validation-rings-and-release-train.md §3.10).
            case YamlScalarNode { Value: { } built }:
                if (BuiltRows(built, key) is not { } rowValues) { return false; }
                values.AddRange(rowValues);
                break;
            case null: break;
            default: return false;
        }
        return values.Count > 0 && values.All(v => Hosted().IsMatch(v));
    }

    // The key's values in rows built by ${{ fromJSON(<literals>) }}, or null if anything can't be read: a string other than
    // a JSON array of objects, a non-string value, or the key twice in one row (OS and os are one key).
    static List<string>? BuiltRows(string built, string key)
    {
        var whole = WholeExpression().Match(built);
        Expr expr;
        try { expr = whole.Success ? Expr.Parse(whole.Groups[1].Value) : throw new FormatException(); }
        catch (FormatException) { return null; }
        if (expr is not Expr.Call { Name: var fn, Args: [var arg] } || !fn.Equals("fromJSON", StringComparison.OrdinalIgnoreCase)) { return null; }
        var found = new List<string>();
        foreach (var json in Strings(arg) ?? [])
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) { return null; }
                foreach (var row in doc.RootElement.EnumerateArray())
                {
                    if (row.ValueKind != JsonValueKind.Object) { return null; }
                    var cells = row.EnumerateObject().Where(p => p.Name.Equals(key, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (cells.Count > 1 || cells.Count == 1 && cells[0].Value.ValueKind != JsonValueKind.String) { return null; }
                    if (cells.Count == 1) { found.Add(cells[0].Value.GetString()!); }
                }
            }
            catch (JsonException) { return null; }
        }
        return Strings(arg) is null ? null : found;
    }

    // Every string a literal-only expression can yield (a literal, format of literals, or the arms of && and ||), or null
    // if any arm is something else. A && returns its first falsy operand, so where that operand would be the value (the
    // last || arm, or no || at all) a condition could reach a row: fail closed. Before another || arm it only falls through.
    static List<string>? Strings(Expr expr, bool escapes = true)
    {
        switch (expr)
        {
            case Expr.Or or:
                var arms = new List<string>();
                for (var i = 0; i < or.Arms.Length; i++)
                {
                    if (Strings(or.Arms[i], escapes && i == or.Arms.Length - 1) is not { } armStrings) { return null; }
                    arms.AddRange(armStrings);
                }
                return arms;
            case Expr.And and: return escapes ? null : Strings(and.Arms[^1], escapes: false);
            case Expr.Literal { Value: string s }: return [s];
            // format of literal-only arguments (ci.yml's app include): every combination of the strings each can yield.
            case Expr.Call { Name: var n, Args: [Expr.Literal { Value: string f }, .. var rest] } when n.Equals("format", StringComparison.OrdinalIgnoreCase):
                var combos = new List<object[]> { Array.Empty<object>() };
                foreach (var a in rest)
                {
                    if (Strings(a) is not { } options) { return null; }
                    combos = [.. combos.SelectMany(c => options.Select(o => (object[])[.. c, o]))];
                    if (combos.Count > 64) { return null; }
                }
                try { return [.. combos.Select(c => string.Format(System.Globalization.CultureInfo.InvariantCulture, f, c))]; }
                catch (FormatException) { return null; }
            default: return null;
        }
    }

    // The source pin parses the native producer without executing it.
    internal static List<string> ProductOsProblems(string repoRoot, string? plan = null)
    {
        plan ??= Path.Combine(repoRoot, "tools", "AgentBridge.Quality", "PlanCommand.cs");
        try { return ProductOsPin.Problems(File.ReadAllText(plan)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return [$"{Path.GetFileName(plan)} could not be read: {e.Message}"]; }
    }

    // The declared type of a workflow_dispatch input, or null when there is no such input or type.
    static string? DispatchInputType(YamlMappingNode root, string input)
    {
        var on = root.Children.FirstOrDefault(p => p.Key is YamlScalarNode { Value: "on" or "true" or "True" }).Value;
        return on is YamlMappingNode triggers && triggers.Children.TryGetValue(new YamlScalarNode("workflow_dispatch"), out var d) && d is YamlMappingNode dispatch
            && dispatch.Children.TryGetValue(new YamlScalarNode("inputs"), out var i) && i is YamlMappingNode inputs
            && inputs.Children.TryGetValue(new YamlScalarNode(input), out var x) && x is YamlMappingNode spec
            && spec.Children.TryGetValue(new YamlScalarNode("type"), out var type) && type is YamlScalarNode { Value: { } kind } ? kind : null;
    }

    static HashSet<string> Triggers(YamlMappingNode root)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        // YAML 1.1 can read the key "on" as a boolean; YamlDotNet keeps it a scalar, but accept both spellings.
        foreach (var (key, value) in root.Children)
        {
            if (key is not YamlScalarNode { Value: "on" or "true" or "True" }) { continue; }
            switch (value)
            {
                case YamlScalarNode scalar when scalar.Value is { } one: found.Add(one); break;
                case YamlSequenceNode sequence: foreach (var item in sequence.Children.OfType<YamlScalarNode>()) { found.Add(item.Value ?? ""); } break;
                case YamlMappingNode mapping: foreach (var trigger in mapping.Children.Keys.OfType<YamlScalarNode>()) { found.Add(trigger.Value ?? ""); } break;
            }
        }
        return found;
    }

    static string Text(YamlNode node) => node switch
    {
        YamlScalarNode scalar => scalar.Value ?? "",
        YamlSequenceNode sequence => string.Join(' ', sequence.Children.Select(Text)),
        YamlMappingNode mapping => string.Join(' ', mapping.Children.Select(p => $"{Text(p.Key)} {Text(p.Value)}")),
        _ => "",
    };
}
