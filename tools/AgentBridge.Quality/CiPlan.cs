using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality;

/// <summary>
/// ci.yml's wiring to the plan (quality/README.md §4.7), which only names tie together: the jobs
/// gated on the plan, the list the plan gives a true or false to, quality-gate's and publish-gate's
/// needs, and the suite ids steps look for in the plan's suites. A name that drifts in any of them
/// skips a job or a step silently, in the whole ring too, or leaves a job out of the gate (#487).
/// </summary>
static partial class CiPlan
{
    public const string Kind = "ci-plan";
    const string Plan = "plan";
    const string Gate = "quality-gate";
    const string AppGate = "app-gate";
    static readonly string[] ShadowJobs = ["app-shards", "app-shards-join"];
    // The merge-burst canceller (MainCoalesce): it reads the plan's list of earlier runs, not a selection, and checks nothing.
    const string Coalesce = "coalesce";
    const string CoalesceIf = "github.event_name == 'push' && github.ref == 'refs/heads/main' && needs.plan.outputs.coalesce != ''";
    // One solution build per run and system (quality/README.md): hosted shards of one pull-request run may share a build.
    const string BuildOnce = "product-build";
    const string BuildOnceArtifact = "product-build-${{ matrix.os }}";
    const string BuildOnceSwitch = "${{ vars.AB_CI_BUILD_ONCE == 'true' && github.event_name == 'pull_request' && matrix.os != 'windows-11-arm' && 'true' || '' }}";
    const string BuildOnceHosted = "env.BUILD_ONCE == 'true' && runner.environment == 'github-hosted'";
    // The local composite actions a job other than product may call: neither touches an artifact (CiBuildOnceTests).
    internal static readonly IReadOnlySet<string> BuildOnceSafeActions = new HashSet<string>(StringComparer.Ordinal) { "./.github/actions/install-trivy", "./.github/actions/arm64-foreground" };
    const string BuildOnceRestore = "dotnet restore AgentBridge.slnx --nologo";
    const string BuildOnceShares = BuildOnceHosted + " && steps.take-build.outputs.taken != 'true' && (matrix.os == 'windows-latest' && matrix.shard == '2' || matrix.os == 'ubuntu-latest' && matrix.shard == '1')";
    // The look, unpack and stage scripts, whole: the manifest check (commit, system, SHA-256) before the unpack is in them.
    const string BuildOnceScripts = "E0CC0F49C26BEE1DC07DCB5906296E869256E77ED64527D12D18281CDDC4C71F";
    const string PublishGate = "publish-gate";
    // The output the plan job sets, outside the selector, when the whole ring must run: it gates
    // nothing by its own name.
    const string WholeRing = "whole-ring";
    // Jobs that deliver or report rather than check, so quality-gate doesn't wait on them, each with
    // the jobs it follows.
    static readonly Dictionary<string, string[]> DeliveryNeeds = new(StringComparer.Ordinal)
    {
        [PublishGate] = [Gate],
        ["sign"] = [PublishGate],
        ["publish"] = [PublishGate, "sign"],
        ["attest"] = [PublishGate, "publish"],
        ["relay-image-sarif"] = ["product"],
        ["ring-drift"] = [Gate, AppGate],
    };
    static readonly HashSet<string> Delivery = new(DeliveryNeeds.Keys, StringComparer.Ordinal);
    static readonly string[] ProductRunners = ["ubuntu-latest", "windows-latest", "windows-11-arm"];
    // A pull request's, a main push's or the release train's whole ring leaves windows-11-arm to the schedule (#1249, #6331 R2).
    static string RunnerList(IEnumerable<string> runners) => $"'[{string.Join(",", runners.Select(r => $"\"{r}\""))}]'";
    // The x64 families a release dispatch leaves to R0's evidence (ReleaseEvidence, design 3.10 E2): none unless AB_CI_RELEASE_SKIP is true.
    const string ReleaseSkip = "vars.AB_CI_RELEASE_SKIP == 'true' && steps.release-evidence.outputs.release-skip || '[]'";
    // With product-x64 among them a train plans no product leg and a dev release the Arm64 leg alone.
    static readonly string ProductOsBinding =
        $"${{{{ steps.{WholeRing}.outputs.{WholeRing} == 'true' && (contains(fromJSON({ReleaseSkip}), 'product-x64') && (inputs.release == 'train' && '[]' || {RunnerList(["windows-11-arm"])}) || (github.event_name == 'pull_request' || github.event_name == 'push' || github.event_name == 'workflow_dispatch' && inputs.release == 'train') && {RunnerList(ProductRunners.Where(r => r != "windows-11-arm"))} || {RunnerList(ProductRunners)}) || steps.select.outputs.product-os }}}}";
    const string ProductMatrix = "${{ fromJSON(needs.plan.outputs.product-os) }}";
    // Windows x64 runs quality/test-shards-windows.json's nine shards; Linux runs quality/test-shards.json's four.
    internal static int ProductShards(string os) => os == "windows-latest" ? 9 : 4;
    internal const string ProductShardName = "product (${{ matrix.os == 'windows-11-arm' && 'windows-11-arm' || format('{0}, {1}/{2}', matrix.os, matrix.shard, matrix.os == 'windows-latest' && 9 || 4) }})";

    // Any read of the plan in a job's if:, in either property syntax and with or without a
    // comparison: a bare needs.plan.outputs.x once escaped a match that wanted "== 'true'" (#523).
    [GeneratedRegex(@"needs\s*(?:\.\s*plan\b|\[\s*['""]plan['""]\s*\])", RegexOptions.IgnoreCase)]
    private static partial Regex ReadsPlan();
    // Actions' function and context names are case-insensitive, so fromJson(ENV.suites) is the
    // same test: found in any case here, then held to the canonical spelling by the shape check.
    [GeneratedRegex(@"contains\(\s*fromJSON\(\s*env\.SUITES\s*\)\s*,\s*'([^']*)'\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex SuiteTest();
    // Any read of the plan's suites at all, however it's spelled, makes a step suite-gated.
    [GeneratedRegex(@"env\s*(?:\.\s*suites\b|\[\s*['""]suites['""]\s*\])", RegexOptions.IgnoreCase)]
    private static partial Regex ReadsSuites();
    [GeneratedRegex(@"^needs\.quality-gate\.result == 'success'$")]
    private static partial Regex GatePassed();
    const string AppResult = "${{ needs.app.result }}";
    // The waiver-adjusted form (#2454): the same result, read after the gate's waiver step, so a red Arm64 leg does not read as an unbuilt app.
    const string AppStepResult = "${{ steps.app.outputs.result }}";
    const string AppStepNeeds = "${{ steps.waiver.outputs.needs || toJSON(needs) }}";
    // The step's whole command, compared exactly: a shell comment or another command in the script that
    // merely mentions the expression is not it (YAML comments never reach the parsed scalar).
    const string AppStepRun = "\"result=$((ConvertFrom-Json $env:NEEDS -AsHashtable).app.result ?? 'null')\" | Add-Content $env:GITHUB_OUTPUT";
    const string ConcurrencyGroup =
        "${{ format('{0}-{1}', github.workflow, github.event_name == 'pull_request' && format('pr-{0}', github.event.pull_request.number) || github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/main' && (inputs.critical-release || inputs.release == 'dev' || inputs.release == 'train') && 'release' || github.ref == 'refs/heads/main' && github.event_name == 'push' && github.run_attempt == '1' && (vars.AB_CI_MAIN_LANES == '2' && ((endsWith(github.run_number, '1') || endsWith(github.run_number, '3') || endsWith(github.run_number, '5') || endsWith(github.run_number, '7') || endsWith(github.run_number, '9')) && 'main-b' || 'main-a') || vars.AB_CI_MAIN_LANES == '3' && ((endsWith(github.run_number, '0') || endsWith(github.run_number, '1') || endsWith(github.run_number, '2') || endsWith(github.run_number, '3')) && 'main-a' || (endsWith(github.run_number, '4') || endsWith(github.run_number, '5') || endsWith(github.run_number, '6')) && 'main-b' || 'main-c')) || github.run_id) }}";
    const string CancelInProgress = "${{ github.event_name == 'pull_request' && (vars.AB_CI_PR_RERUN_WAITS != 'true' || github.run_attempt == '1') }}";
    // publish's own group, keeping every waiting publish (queue: max) where the default lets the
    // next to arrive replace the one waiting: a re-run of an old run could otherwise replace a
    // newer run's waiting publish (#938's review). Only publish: elsewhere a newer run is meant to
    // replace the one waiting, as a pull request's does (quality/README.md §4.7).
    const string PublishGroup = "publish-prerelease";
    const string PublishIf = "!cancelled() && needs.publish-gate.result == 'success'";
    const string PublishAfterSignIf = PublishIf + " && needs.sign.result == 'success'";
    // The only shape a suite-gated step's if: may take: guards that hold in the whole ring too
    // (the runner's OS, not cancelled), then a disjunction of exactly the whole-ring bypass and the
    // suite tests. A substring check passed `... || contains(...)) && contains(...)`, which the
    // whole ring would skip whenever the second suite wasn't selected (#523's review).
    // At most one of each, and only an OS a runner has: runner.os == 'Windows' && runner.os ==
    // 'Linux', or a misspelt OS, would never run the step anywhere.
    [GeneratedRegex(@"^(?:(?<os>runner\.os == '(?<name>Windows|Linux|macOS)')|(?<shard>matrix\.shard == 1)|(?<live>!cancelled\(\))) && ")]
    private static partial Regex Guard();
    [GeneratedRegex(@"^\$\{\{ matrix\.([A-Za-z0-9_-]+) \}\}$")]
    private static partial Regex MatrixValue();
    [GeneratedRegex(@"^contains\(fromJSON\(env\.SUITES\), '[^']*'\)$")]
    private static partial Regex SuiteTerm();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    // Main is planned like a pull request (quality/README.md §4.7): only the whole ring, which the
    // plan decides apart from the selector, runs a gated job or step whatever the selector says.
    const string WholeRingBypass = "env.WHOLE_RING == 'true'";
    // App and installer use their own plan outputs, on main too (#1910); manual whole-ring
    // plans still select both. Other jobs keep the selector-independent whole-ring bypass.
    // A job whose every leg the catalog makes post-merge skips pull requests (#3209).
    static string GatedJobIf(string id, bool postMerge, bool usesPack, bool usesPool = false)
    {
        var selected = id is "app-pack" or "app" or "app-installer"
            ? $"needs.plan.outputs.{id} == 'true'"
            // product has no leg to run when a release left its x64 shards to R0's evidence (an empty matrix is an error, so it is skipped).
            : id == "product" ? "(needs.plan.outputs.whole-ring == 'true' || needs.plan.outputs.product == 'true') && needs.plan.outputs.product-os != '[]'"
            : $"needs.plan.outputs.whole-ring == 'true' || needs.plan.outputs.{id} == 'true'";
        // Consumers fail on unavailable input rather than inheriting the producer's implicit skip.
        var guards = (id == "app-installer" || id == "app" && usesPack ? "!cancelled() && " : "") + (postMerge ? NotPullRequest + " && " : "")
            // A main push with AB_CI_MAIN_PUSH_SHARDS skips runner-pool on purpose, and when it fails there it only loses borrowing,
            // so product runs on its static lists (docs/design/ci-runners.md); anywhere else a failed one still stops product.
            + (usesPool ? "!cancelled() && needs.plan.result == 'success' && (needs.runner-pool.result == 'success' || needs.runner-pool.result == 'skipped' || "
                + "needs.runner-pool.result == 'failure' && github.event_name == 'push' && github.ref == 'refs/heads/main' && vars.AB_CI_MAIN_PUSH_SHARDS != '') && " : "");
        return guards.Length == 0 ? selected : $"{guards}({selected})";
    }

    // Tiers (quality/README.md §4.9, #3209): a pull request runs only blocking legs, main both. A
    // job with some post-merge legs lists them in its matrix include only off pull requests.
    const string NotPullRequest = "github.event_name != 'pull_request'";
    // A push on the release train may also leave the post-merge legs to the release dispatch (docs/design/validation-rings-and-release-train.md §3.10).
    [GeneratedRegex(@"^\$\{\{ fromJSON\(format\('\[\{0\}\{1\}\]', '(?<blocking>[^']*)', github\.event_name != 'pull_request'(?: && !\(github\.event_name == 'push' && vars\.AB_CI_RELEASE_TRAIN == 'true' && needs\.plan\.outputs\.app-installer != 'true'\))? && ',(?<post>[^']*)' \|\| ''\)\) \}\}$")]
    private static partial Regex TierInclude();
    [GeneratedRegex(@"\$\{\{ matrix\.([A-Za-z0-9_-]+) \}\}")]
    private static partial Regex MatrixName();
    static string PullRequestOff(IEnumerable<string> jobs) =>
        $"${{{{ github.event_name == 'pull_request' && '{string.Join(" ", jobs)}' || '' }}}}";

    public static IReadOnlyList<Problem> Check(Catalog catalog, string yaml)
    {
        var problems = new List<Problem>();
        void Add(string message) => problems.Add(new(Kind, message));

        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root
            || Child(root, "jobs") is not YamlMappingNode jobMap)
        {
            Add("ci.yml has no jobs");
            return problems;
        }
        var jobs = jobMap.Children
            .Where(c => c.Key is YamlScalarNode { Value: not null } && c.Value is YamlMappingNode)
            .ToDictionary(c => ((YamlScalarNode)c.Key).Value!, c => (YamlMappingNode)c.Value, StringComparer.Ordinal);
        if (!jobs.TryGetValue(Plan, out var plan))
        {
            Add("ci.yml has no plan job");
            return problems;
        }
        // A split packaging gate keeps PR checks and releases intact without putting packaging
        // on main's required quality path. Consolidated workflows use the same checks below.
        var appGateId = jobs.ContainsKey(AppGate) ? AppGate : Gate;
        foreach (var id in ShadowJobs.Where(jobs.ContainsKey))
        {
            if (id == "app-shards" && (!Needs(jobs[id]).ToHashSet().SetEquals(["plan", "app-pack"]) ||
                Expression(Scalar(jobs[id], "if") ?? "") != "!cancelled() && needs.app-pack.result == 'success' && needs.plan.outputs.app == 'true' && vars.AB_CI_APP_SHARDS_SHADOW == 'true' && github.event_name != 'workflow_dispatch'"))
                Add("ci.yml app-shards must follow app-pack and run only when the plan selects app");
            if (Scalar(jobs[id], "continue-on-error") != "true")
                Add($"ci.yml {id} must remain a nonblocking shadow until three main comparisons prove parity");
            if (Steps(jobs[id]).Any(step => Scalar(step, "continue-on-error") != "true"))
                Add($"ci.yml {id} must handle failures at step level so its check run remains nonblocking");
            if (jobs.TryGetValue(appGateId, out var releaseGate) && Needs(releaseGate).Contains(id))
                Add($"ci.yml {appGateId} must not wait on shadow job {id}");
        }
        if (jobs.TryGetValue(Coalesce, out var coalesce) && (!Needs(coalesce).SetEquals([Plan]) || Expression(Scalar(coalesce, "if") ?? "") != CoalesceIf
            || Scalar(coalesce, "continue-on-error") != "true"))
            Add($"ci.yml {Coalesce} must need exactly [plan], run only if: {CoalesceIf}, and continue on error");
        foreach (var problem in BuildOnceProblems(jobs))
            Add(problem);

        // Main replaces only the pending run; the running run and reruns finish (quality/README.md §4.7).
        if (Child(root, "concurrency") is not YamlMappingNode concurrency
            || Normalize(Scalar(concurrency, "group") ?? "") != ConcurrencyGroup
            || Normalize(Scalar(concurrency, "cancel-in-progress") ?? "") != CancelInProgress)
            Add($"ci.yml's concurrency isn't group {ConcurrencyGroup} with cancel-in-progress {CancelInProgress}");
        if (Child(root, "concurrency") is YamlMappingNode rootConcurrency && Child(rootConcurrency, "queue") is not null)
            Add("ci.yml's concurrency sets queue, but only publish's may: a queue keeps every waiting run");
        foreach (var (id, job) in jobs)
            if (id != "publish" && Child(job, "concurrency") is YamlMappingNode jobConcurrency && Child(jobConcurrency, "queue") is not null)
                Add($"ci.yml job {id}'s concurrency sets queue, but only publish's may");

        // Scheduling-only names can stay main-only without granting a main-green exemption.
        // A job of only post-merge legs skips pull requests whole.
        var postMerge = catalog.ScheduledPostMergeJobs();
        var pullRequestOff = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var group in postMerge.GroupBy(leg => leg.Split(" (")[0], StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            if (!jobs.TryGetValue(group.Key, out var job))
                Add($"the catalog makes {string.Join(", ", group.Order(StringComparer.Ordinal))} post-merge, but ci.yml has no job {group.Key}");
            else if (Legs(group.Key, job) is not (var all, var onPullRequests))
                Add($"ci.yml job {group.Key} has post-merge legs in the catalog, but which legs pull requests run can't be told: give its matrix include the tier shape");
            else
            {
                foreach (var leg in group.Where(l => !all.Contains(l)).Order(StringComparer.Ordinal))
                    Add($"the catalog makes {leg} post-merge, but ci.yml job {group.Key} has no such leg");
                if (all.All(postMerge.Contains))
                    pullRequestOff.Add(group.Key);
                else
                    foreach (var leg in onPullRequests.Where(postMerge.Contains))
                        Add($"ci.yml job {group.Key} runs post-merge leg {leg} on pull requests");
            }
        }
        // product's Arm64 leg went to main before tiers did, pinned with its runners below (#1249).
        foreach (var (id, job) in jobs.Where(j => j.Key != "product" && !pullRequestOff.Contains(j.Key) && !ShadowJobs.Contains(j.Key)))
            if (Legs(id, job) is (var all, var onPullRequests))
                foreach (var leg in all.Except(onPullRequests).Where(l => !postMerge.Contains(l)))
                    Add($"ci.yml job {id} leaves {leg} to main, but the catalog doesn't make it post-merge");

        // Jobs gated on the plan: an if: that reads the plan's true or false for a job. Exactly one
        // shape, so the whole ring runs it whatever the plan says, and quality-gate can tell from
        // the job's own output whether it had to run.
        var gated = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (id, job) in jobs.Where(j => !ShadowJobs.Contains(j.Key) && j.Key != Coalesce))
        {
            var condition = Expression(Scalar(job, "if") ?? "");
            if (!ReadsPlan().IsMatch(condition))
                continue;
            gated.Add(id);
            var expected = GatedJobIf(id, pullRequestOff.Contains(id), Needs(job).Contains("app-pack"), Needs(job).Contains("runner-pool"));
            if (condition != expected)
                Add($"ci.yml job {id} is gated on the plan, but its if: isn't exactly: {expected}");
        }
        foreach (var id in pullRequestOff.Where(o => !gated.Contains(o)))
            Add($"ci.yml job {id} is post-merge in the catalog, but isn't gated on the plan, so pull requests would still run it");

        // The list the plan step gives a true or false to, and the plan job's outputs for each,
        // bound to the step that computes them: a typo in a binding exports an empty value, which
        // the job and quality-gate would both read as not selected.
        var select = Steps(plan).FirstOrDefault(s => Scalar(s, "id") == "select");
        var listed = (select is null ? null : Child(select, "env") is YamlMappingNode env ? Scalar(env, "JOBS") : null)
            ?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        if (listed is null)
            Add("ci.yml plan has no select step with env JOBS, the jobs the plan gives a true or false to");
        else
        {
            foreach (var id in gated.Where(g => !listed.Contains(g)))
                Add($"ci.yml job {id} is gated on the plan, but the plan's JOBS doesn't list it, so it would never run on a pull request");
            foreach (var id in listed.Where(l => !gated.Contains(l)).Order(StringComparer.Ordinal))
                Add($"ci.yml plan's JOBS lists {id}, but no job of that name is gated on it");
        }
        if (!Steps(plan).Any(s => Scalar(s, "id") == WholeRing))
            Add($"ci.yml plan has no step with id {WholeRing}, which decides the whole ring apart from the selector");
        var planOutputs = Child(plan, "outputs") as YamlMappingNode;
        var bindings = gated.Select(id => (Output: id, Binding: $"${{{{ steps.select.outputs.{id} }}}}"))
            .Append(("suites", "${{ steps.select.outputs.suites }}"))
            .Append((WholeRing, $"${{{{ steps.{WholeRing}.outputs.{WholeRing} }}}}"))
            .Append(("release-skip", $"${{{{ {ReleaseSkip} }}}}"));
        foreach (var (output, binding) in bindings)
        {
            var actual = planOutputs is null ? null : Scalar(planOutputs, output);
            if (actual is null)
                Add($"ci.yml plan has no output {output}");
            else if (Normalize(actual) != binding)
                Add($"ci.yml plan's output {output} is {actual.Trim()}, not {binding}");
        }

        // product's runners: in the whole ring all three, whatever the selector says,
        // or its Windows-only steps (the AOT checks, the build scripts) would have no runner.
        if (jobs.TryGetValue("product", out var product))
        {
            var productOs = planOutputs is null ? null : Scalar(planOutputs, "product-os");
            if (Normalize(productOs ?? "") != ProductOsBinding)
                Add($"ci.yml plan's output product-os isn't {ProductOsBinding}");
            var matrix = Child(product, "strategy") is YamlMappingNode strategy ? Child(strategy, "matrix") as YamlMappingNode : null;
            if (Normalize((matrix is null ? null : Scalar(matrix, "os")) ?? "") != ProductMatrix)
                Add($"ci.yml job product's strategy.matrix.os isn't {ProductMatrix}");
            if (jobs.ContainsKey("product-complete") || matrix is not null && Child(matrix, "shard") is not null)
            {
                var shards = matrix is null ? null : Child(matrix, "shard") as YamlSequenceNode;
                var excluded = matrix is null ? null : Child(matrix, "exclude") as YamlSequenceNode;
                if (matrix?.Children.Count != 3 || shards is null || !shards.Children.Select(n => n.ToString()).SequenceEqual(["5", "6", "7", "8", "9", "1", "2", "3", "4"])
                    || matrix.Children.Keys.First().ToString() != "shard"
                    || Normalize(Scalar(product, "name") ?? "") != ProductShardName || excluded?.Children.Count != 13
                    || !excluded.Children.OfType<YamlMappingNode>().All(e => e.Children.Count == 2)
                    || !excluded.Children.OfType<YamlMappingNode>().Select(e => $"{Scalar(e, "os")}/{Scalar(e, "shard")}").SequenceEqual(["windows-11-arm/2", "windows-11-arm/3", "windows-11-arm/4", "windows-11-arm/5", "windows-11-arm/6", "windows-11-arm/7", "windows-11-arm/8", "windows-11-arm/9", "ubuntu-latest/5", "ubuntu-latest/6", "ubuntu-latest/7", "ubuntu-latest/8", "ubuntu-latest/9"]))
                    Add("ci.yml product must have exactly four named Linux shards, nine named Windows shards and one legacy Arm64 leg");
                if (!jobs.TryGetValue("product-complete", out var complete) || !Needs(complete).SetEquals([Plan, "product"])
                    || Expression(Scalar(complete, "if") ?? "") != "always()")
                    Add("ci.yml product-complete must always check plan and product");
                else
                {
                    var proofSteps = Steps(complete).ToList();
                    var build = proofSteps.FindIndex(s => Child(s, "if") is null && Child(s, "continue-on-error") is null &&
                        Normalize(Scalar(s, "run") ?? "") == "dotnet build tools/AgentBridge.Quality -c Release");
                    var check = proofSteps.FindIndex(s => Scalar(s, "shell") == "bash" && Child(s, "if") is null && Child(s, "continue-on-error") is null &&
                        Normalize(Scalar(s, "run") ?? "") == "dotnet tools/AgentBridge.Quality/bin/Release/net10.0/agent-bridge-quality.dll product-shard-gate --results \"$RUNNER_TEMP/product-results\"");
                    if (build < 0 || check <= build)
                        Add("ci.yml product-complete must build and run the blocking planned shard evidence check");
                }
                if (complete is not null)
                    foreach (var (key, binding) in new[] {
                        ("PLAN_RESULT", "${{ needs.plan.result }}"), ("PRODUCT_RESULT", "${{ needs.product.result }}"),
                        ("PRODUCT_SELECTED", "${{ needs.plan.outputs.product }}"), ("PRODUCT_OS", "${{ needs.plan.outputs.product-os }}"),
                        ("WHOLE_RING", "${{ needs.plan.outputs.whole-ring }}"),
                        ("PRODUCT_EVIDENCED", "${{ contains(fromJSON(needs.plan.outputs.release-skip || '[]'), 'product-x64') }}") })
                        if (Normalize((Child(complete, "env") is YamlMappingNode proofEnv ? Scalar(proofEnv, key) : null) ?? "") != binding)
                            Add($"ci.yml product-complete env {key} must be {binding}");
            }
        }

        // A delivery job stays out of quality-gate's needs by name, so each is pinned to its place:
        // a check job renamed to one, needing the plan, would otherwise drop out of the gate.
        foreach (var (id, deliveryNeeds) in DeliveryNeeds)
            if (jobs.TryGetValue(id, out var delivery))
            {
                var expected = id == PublishGate && appGateId == AppGate ? [Gate, AppGate] : deliveryNeeds;
                if (!Needs(delivery).SetEquals(expected))
                    Add($"ci.yml delivery job {id} must need exactly [{string.Join(", ", expected)}]");
                if (gated.Contains(id))
                    Add($"ci.yml delivery job {id} reads the plan, as only a check job does");
            }

        // quality-gate: every job that needs the plan, so none can fail, or be skipped when it had
        // to run, without failing the gate.
        if (!jobs.TryGetValue(Gate, out var gate))
            Add($"ci.yml has no {Gate} job");
        else
        {
            // Without always(), the implicit success() skips the gate when a check fails, and a
            // skipped required check counts as passed.
            if (Expression(Scalar(gate, "if") ?? "") != "always()")
                Add($"ci.yml {Gate}'s if: isn't always(), so a failed check would skip the gate, and a skipped required check passes");
            var gateNeeds = Needs(gate);
            if (!gateNeeds.Contains(Plan))
                Add($"ci.yml {Gate} doesn't need plan, so a failed plan would skip every job and pass the gate");
            // Every check job, whether it reads the plan or not. Only the delivery jobs, which run
            // on main after the gate, stay out; a check placed
            // downstream of the gate (needs: quality-gate) could fail after it passed, so it's
            // reported too.
            foreach (var (id, job) in jobs.Where(j => j.Key is not (Gate or Plan or AppGate) && !Delivery.Contains(j.Key) && !ShadowJobs.Contains(j.Key) && j.Key != Coalesce
                && !(appGateId == AppGate && j.Key is "app-pack" or "app" or "app-installer")))
                if (!gateNeeds.Contains(id))
                    Add($"ci.yml job {id} isn't in {Gate}'s needs, so its result wouldn't count (only {string.Join(", ", Delivery.Order(StringComparer.Ordinal))} may stay out)");
            var appResultGate = gate;
            if (appGateId == AppGate)
            {
                appResultGate = jobs[AppGate];
                var expected = new[] { Plan, "app-pack", "app", "app-installer" }.Where(jobs.ContainsKey).ToHashSet(StringComparer.Ordinal);
                if (!Needs(appResultGate).SetEquals(expected))
                    Add($"ci.yml {AppGate} must need exactly [{string.Join(", ", expected)}]");
                if (Expression(Scalar(appResultGate, "if") ?? "") != "always()")
                    Add($"ci.yml {AppGate}'s if: must be always(), so failed or skipped packaging cannot pass");
                if (Child(appResultGate, "continue-on-error") is not null)
                    Add($"ci.yml {AppGate} must not continue on error");
                if (gateNeeds.Overlaps([AppGate, "app-pack", "app", "app-installer"]))
                    Add($"ci.yml {Gate} must not wait on packaging; {AppGate} checks it separately");
                if (Child(gate, "steps") is not YamlSequenceNode gateSteps ||
                    Child(appResultGate, "steps") is not YamlSequenceNode appSteps || !gateSteps.Equals(appSteps))
                    Add($"ci.yml {AppGate} must use the same fail-closed check steps as {Gate}");
            }
            // What publish-gate reads to tell the app was built and checked in this run.
            var gateOutputs = Child(appResultGate, "outputs") as YamlMappingNode;
            var appOutput = Normalize((gateOutputs is null ? null : Scalar(gateOutputs, "app")) ?? "");
            // The step form is accepted only when its step reads the app's own result from the waiver-adjusted needs.
            var appStep = Steps(appResultGate).FirstOrDefault(s => Scalar(s, "id") == "app");
            var stepReadsApp = appStep is not null && Child(appStep, "env") is YamlMappingNode appEnv && Normalize(Scalar(appEnv, "NEEDS") ?? "") == AppStepNeeds
                && Normalize(Scalar(appStep, "run") ?? "") == AppStepRun;
            if (appOutput != AppResult && !(appOutput == AppStepResult && stepReadsApp))
                Add($"ci.yml {appGateId}'s output app isn't exactly {AppResult} (or {AppStepResult} with a step id app), so {PublishGate} can't tell this run built the app");
            // The jobs a pull request skips aren't selected there, or the gate would wait on them.
            var offs = Steps(gate).Select(s => Child(s, "env") as YamlMappingNode).OfType<YamlMappingNode>()
                .Select(e => Scalar(e, "PR_OFF")).OfType<string>().ToList();
            var off = PullRequestOff(pullRequestOff);
            if ((pullRequestOff.Count > 0 || offs.Count > 0) && (offs.Count != 1 || Normalize(offs[0]) != off))
                Add($"ci.yml {Gate} needs exactly one step env PR_OFF: {off}, so it doesn't wait on the post-merge jobs pull requests skip");
        }

        // publish-gate stands on quality-gate rather than a second copy of its needs (#512), and
        // publish stands on publish-gate: without either link a release ships past a red check.
        if (!jobs.TryGetValue(PublishGate, out var publishGate))
            Add($"ci.yml has no {PublishGate} job, so nothing holds a release to {Gate}");
        else
        {
            // A top-level conjunct, with no || anywhere that could route around it: a split on &&
            // also matched one inside !(false && ... && false), which is always true. And a single
            // expression: ${{ }} mixed with text is a string template, and any such string is true.
            var publishIf = Expression(Scalar(publishGate, "if") ?? "");
            if (publishIf.Contains("||", StringComparison.Ordinal) || IsTemplate(publishIf)
                || !TopLevelConjuncts(publishIf).Any(t => GatePassed().IsMatch(t)))
                Add($"ci.yml {PublishGate}'s if: doesn't require needs.{Gate}.result == 'success' (as one of its top-level && conditions, with no || and no ${{{{ }}}} inside)");
            // On main the app job runs only when the plan selected it, and a run that skipped it
            // has no packages: the gate passing isn't enough to publish.
            else if (appGateId == AppGate && !TopLevelConjuncts(publishIf).Contains($"needs.{AppGate}.result == 'success'"))
                Add($"ci.yml {PublishGate}'s if: must require needs.{AppGate}.result == 'success' as a top-level && condition");
            else if (!TopLevelConjuncts(publishIf).Contains($"needs.{appGateId}.outputs.app == 'success'"))
                Add($"ci.yml {PublishGate}'s if: doesn't require needs.{appGateId}.outputs.app == 'success' (as one of its top-level && conditions), so a run that skipped the app would publish");
        }
        // sign, which holds the signing identity, and publish, which writes the release: exactly
        // these, not the implicit success(): that also needs every job further up to have
        // succeeded, and a skip there (a check the plan didn't select) carries down past
        // publish-gate's !cancelled(), so a checked app build would never publish (#938's review).
        // publish also needs sign's success, so a failed signing never publishes unsigned packages.
        foreach (var (id, expected) in new[] { ("sign", PublishIf), ("publish", PublishAfterSignIf) })
            if (jobs.TryGetValue(id, out var delivering) && Expression(Scalar(delivering, "if") ?? "") != expected)
                Add($"ci.yml {id}'s if: isn't exactly {expected}, so it could run without {PublishGate} succeeding{(id == "publish" ? " and sign succeeding" : "")} or never run after a skipped check");
        if (jobs.TryGetValue("publish", out var publish))
        {
            // Exactly these three keys: cancel-in-progress false is also the only value queue: max
            // may be combined with.
            if (Child(publish, "concurrency") is not YamlMappingNode publishConcurrency || publishConcurrency.Children.Count != 3
                || Scalar(publishConcurrency, "group") != PublishGroup
                || Scalar(publishConcurrency, "cancel-in-progress") != "false"
                || Scalar(publishConcurrency, "queue") != "max")
                Add($"ci.yml publish's concurrency isn't exactly group {PublishGroup}, cancel-in-progress false and queue max, so publishes could run at once or a re-run's could replace a newer run's waiting one");
        }

        // Steps that run when a suite is selected: the suite must exist, say it runs in this job,
        // and the step must run in the whole ring whatever the plan selected, so its
        // job must hand it the plan's whole-ring output.
        var suites = catalog.Suites.ToDictionary(s => s.Id, StringComparer.Ordinal);
        foreach (var (id, job) in jobs)
        {
            var stepsTestingSuites = false;
            foreach (var step in Steps(job))
            {
                var condition = Scalar(step, "if") ?? "";
                // Reading the plan's suites by any route (needs.plan.outputs.suites directly too)
                // holds a step to the one shape.
                if (!ReadsSuites().IsMatch(condition) && !ReadsPlan().IsMatch(condition))
                    continue;
                var ids = SuiteTest().Matches(condition).Select(m => m.Groups[1].Value).Distinct().ToList();
                stepsTestingSuites = true;
                var name = Scalar(step, "name") ?? Scalar(step, "id") ?? Scalar(step, "uses") ?? "(unnamed)";
                foreach (var suiteId in ids)
                {
                    if (!suites.TryGetValue(suiteId, out var suite))
                        Add($"ci.yml job {id} step \"{name}\" runs when suite {suiteId} is selected, but the catalog has no such suite");
                    else if (!RunsIn(suite, id))
                        Add($"ci.yml job {id} step \"{name}\" runs when suite {suiteId} is selected, but that suite's where: doesn't name ci.yml {id}");
                }
                if (!BypassesSelection(condition, JobOses(job), id == "product" && Child(job, "strategy") is YamlMappingNode ps
                    && Child(ps, "matrix") is YamlMappingNode pm && Child(pm, "shard") is not null))
                    Add($"ci.yml job {id} step \"{name}\" must run in the whole ring whatever the plan selected: " +
                        $"its if: must be [runner.os == 'Windows|Linux|macOS' && ][!cancelled() && ](env.WHOLE_RING == 'true' || contains(fromJSON(env.SUITES), '...') || ...)");
            }
            var jobEnvMap = Child(job, "env") as YamlMappingNode;
            if (stepsTestingSuites)
                foreach (var (key, output) in new[] { ("WHOLE_RING", WholeRing), ("SUITES", "suites") })
                {
                    var binding = $"${{{{ needs.plan.outputs.{output} }}}}";
                    if (Normalize((jobEnvMap is null ? null : Scalar(jobEnvMap, key)) ?? "") != binding)
                        Add($"ci.yml job {id} has steps that run when a suite is selected, but its env {key} isn't {binding}");
                }
        }

        // The plan's suites and whole-ring reach steps only as SUITES and WHOLE_RING: under another
        // name a step could test them without the checks above seeing it.
        var envs = new List<(string Where, YamlMappingNode Env, bool Step)>();
        if (Child(root, "env") is YamlMappingNode workflowEnv)
            envs.Add(("ci.yml env", workflowEnv, false));
        // Not the plan's own steps: its WHOLE_RING comes from its whole-ring step, not from needs.
        foreach (var (id, job) in jobs.Where(j => j.Key != Plan))
        {
            if (Child(job, "env") is YamlMappingNode jobEnv)
                envs.Add(($"ci.yml job {id} env", jobEnv, false));
            foreach (var step in Steps(job))
                if (Child(step, "env") is YamlMappingNode stepEnv)
                    envs.Add(($"ci.yml job {id} step \"{Scalar(step, "name") ?? Scalar(step, "id") ?? "(unnamed)"}\" env", stepEnv, true));
        }
        foreach (var (where, envMap, isStep) in envs)
            foreach (var (keyNode, valueNode) in envMap.Children)
            {
                var key = (keyNode as YamlScalarNode)?.Value ?? "";
                var value = (valueNode as YamlScalarNode)?.Value ?? "";
                foreach (var (output, allowed) in new[] { ("suites", "SUITES"), (WholeRing, "WHOLE_RING") })
                    if (ReadsOutput(output).IsMatch(value) && key != allowed)
                        Add($"{where} {key} reads the plan's {output}, which steps may read only as {allowed}");
                // A step's env wins over its job's, and env names are matched in any case in
                // expressions, so a step could hand itself SUITES: '[]' and skip on a ready PR; a
                // second spelling beside the job's would leave which one counts unclear.
                var upper = key.ToUpperInvariant();
                if (upper is "SUITES" or "WHOLE_RING" && (isStep || key != upper))
                    Add($"{where} sets {key}, which only a job's env may set, as {upper}, from the plan");
            }

        return problems;
    }

    static Regex ReadsOutput(string output) =>
        new($@"needs\s*(?:\.\s*plan|\[\s*['""]plan['""]\s*\])\s*(?:\.\s*outputs|\[\s*['""]outputs['""]\s*\])\s*(?:\.\s*{Regex.Escape(output)}\b|\[\s*['""]{Regex.Escape(output)}['""]\s*\])", RegexOptions.IgnoreCase);

    // ${{ }} left inside an if: after unwrapping makes it a string template, which is always true.
    static bool IsTemplate(string expression) =>
        expression.Contains("${{", StringComparison.Ordinal) || expression.Contains("}}", StringComparison.Ordinal);

    /// <summary>
    /// Whether a suite-gated step's if: is guards that hold in the whole ring too, then a
    /// disjunction of exactly the whole-ring bypass and suite tests. Nothing else may sit between
    /// them: a substring check passed `(whole || contains(a)) && contains(b)`, which the whole
    /// ring would skip whenever b wasn't selected (#523's review), and a leftover main bypass
    /// would run the step on every push to main again.
    /// </summary>
    static bool BypassesSelection(string condition, IReadOnlySet<string>? jobOses, bool sharded)
    {
        var expression = Expression(condition);
        var guarded = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var guard = Guard().Match(expression); guard.Success; guard = Guard().Match(expression))
        {
            if (!seen.Add(guard.Groups["os"].Success ? "os" : guard.Groups["shard"].Success ? "shard" : "live")
                || guard.Groups["shard"].Success && !sharded)
                return false;
            // An OS the job never runs on would skip the step everywhere.
            if (guard.Groups["os"].Success && jobOses is not null && !jobOses.Contains(guard.Groups["name"].Value))
                return false;
            expression = expression[guard.Length..];
            guarded = true;
        }
        if (expression.StartsWith('(') && expression.EndsWith(')'))
            expression = expression[1..^1];
        else if (guarded)
            return false;
        var terms = expression.Split("||").Select(t => t.Trim()).ToList();
        return terms.Contains(WholeRingBypass) && terms.Any(t => SuiteTerm().IsMatch(t))
            && terms.All(t => t is WholeRingBypass || SuiteTerm().IsMatch(t));
    }

    /// <summary>A value as written in YAML, with runs of whitespace collapsed.</summary>
    static string Normalize(string value) =>
        Spaces().Replace(value, " ").Trim().Replace("( ", "(", StringComparison.Ordinal).Replace(" )", ")", StringComparison.Ordinal);

    /// <summary>
    /// The OSes a job runs on (Windows, Linux, macOS), from its runs-on or the matrix values it
    /// names; product's matrix, pinned above, is all three runners. Null when it can't be told.
    /// </summary>
    static HashSet<string>? JobOses(YamlMappingNode job)
    {
        var runsOn = Scalar(job, "runs-on");
        if (runsOn is null)
            return null;
        var label = Normalize(runsOn);
        // The pinned hybrid adds only Windows pools; its fallback retains the matrix's OSes.
        if (label == Normalize(RunnerRouting.ProductHybrid))
            label = "${{ matrix.os }}";
        var labels = new List<string>();
        var fromMatrix = MatrixValue().Match(label);
        if (!fromMatrix.Success)
        {
            if (IsTemplate(label))
                return null;
            labels.Add(label);
        }
        else
        {
            var key = fromMatrix.Groups[1].Value;
            var matrix = Child(job, "strategy") is YamlMappingNode strategy ? Child(strategy, "matrix") as YamlMappingNode : null;
            if (matrix is null)
                return null;
            switch (Child(matrix, key))
            {
                case YamlSequenceNode values:
                    labels.AddRange(values.Children.OfType<YamlScalarNode>().Select(v => v.Value ?? ""));
                    break;
                case YamlScalarNode value when Normalize(value.Value ?? "") == ProductMatrix:
                    labels.AddRange(ProductRunners);
                    break;
                case YamlScalarNode:
                    return null;
            }
            if (IncludeLegs(matrix) is (var legs, _))
                labels.AddRange(legs.Select(l => l.GetValueOrDefault(key)).OfType<string>());
        }
        if (labels.Count == 0)
            return null;
        var oses = new HashSet<string>(StringComparer.Ordinal);
        foreach (var l in labels)
        {
            var os = l.Contains("windows", StringComparison.OrdinalIgnoreCase) ? "Windows"
                : l.Contains("ubuntu", StringComparison.OrdinalIgnoreCase) ? "Linux"
                : l.Contains("macos", StringComparison.OrdinalIgnoreCase) ? "macOS" : null;
            if (os is null)
                return null;
            oses.Add(os);
        }
        return oses;
    }

    /// <summary>
    /// A job's display names on main and on a pull request: its name, or one per matrix include
    /// leg with its matrix values filled in. Null when they can't be told.
    /// </summary>
    internal static (List<string> All, List<string> OnPullRequests)? Legs(string id, YamlMappingNode job)
    {
        if (id == "product")
        {
            var sharded = Child(job, "strategy") is YamlMappingNode productStrategy && Child(productStrategy, "matrix") is YamlMappingNode m && Child(m, "shard") is not null;
            var runners = ProductRunners.SelectMany(r => sharded && r != "windows-11-arm"
                ? Enumerable.Range(1, ProductShards(r)).Select(n => $"product ({r}, {n}/{ProductShards(r)})") : [$"product ({r})"]).ToList();
            return (runners, runners.Where(r => r != "product (windows-11-arm)").ToList());
        }
        var name = Scalar(job, "name") ?? id;
        var matrix = Child(job, "strategy") is YamlMappingNode strategy ? Child(strategy, "matrix") : null;
        if (matrix is null)
            return IsTemplate(name) ? null : ([name], [name]);
        if (matrix is not YamlMappingNode { Children.Count: 1 } includeOnly || IncludeLegs(includeOnly) is not (var all, var onPullRequests)
            || !MatrixName().IsMatch(name))
            return null;
        string Render(Dictionary<string, string> leg) =>
            MatrixName().Replace(name, m => leg.TryGetValue(m.Groups[1].Value, out var value) ? value : m.Value);
        return (all.Select(Render).ToList(), onPullRequests.Select(Render).ToList());
    }

    /// <summary>A matrix's include legs on main and on a pull request, as a list or in the tier shape.</summary>
    static (List<Dictionary<string, string>> All, List<Dictionary<string, string>> OnPullRequests)? IncludeLegs(YamlMappingNode matrix)
    {
        switch (Child(matrix, "include"))
        {
            case YamlSequenceNode include:
                var legs = include.Children.OfType<YamlMappingNode>().Select(i => i.Children
                    .Where(c => c.Key is YamlScalarNode { Value: not null } && c.Value is YamlScalarNode)
                    .ToDictionary(c => ((YamlScalarNode)c.Key).Value!, c => ((YamlScalarNode)c.Value).Value ?? "", StringComparer.Ordinal)).ToList();
                return (legs, legs);
            case YamlScalarNode { Value: { } text } when TierInclude().Match(Normalize(text)) is { Success: true } tier:
                var blocking = JsonLegs(tier.Groups["blocking"].Value);
                var post = JsonLegs(tier.Groups["post"].Value);
                return blocking is null || post is null ? null : ([.. blocking, .. post], blocking);
            default:
                return null;
        }
    }

    static List<Dictionary<string, string>>? JsonLegs(string objects)
    {
        try
        {
            using var legs = System.Text.Json.JsonDocument.Parse($"[{objects}]");
            return legs.RootElement.EnumerateArray().Select(leg => leg.EnumerateObject().ToDictionary(p => p.Name,
                p => p.Value.ValueKind == System.Text.Json.JsonValueKind.String ? p.Value.GetString()! : p.Value.GetRawText(), StringComparer.Ordinal)).ToList();
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// The terms joined by && outside any parentheses or quoted string, so a clause inside a
    /// negation or a call isn't taken for one the whole expression requires.
    /// </summary>
    static IEnumerable<string> TopLevelConjuncts(string expression)
    {
        var depth = 0;
        var quoted = false;
        var start = 0;
        for (var i = 0; i < expression.Length; i++)
        {
            var c = expression[i];
            if (c == '\'')
                quoted = !quoted;
            else if (quoted)
                continue;
            else if (c == '(')
                depth++;
            else if (c == ')')
                depth--;
            else if (depth == 0 && c == '&' && i + 1 < expression.Length && expression[i + 1] == '&')
            {
                yield return expression[start..i].Trim();
                start = i + 2;
                i++;
            }
        }
        yield return expression[start..].Trim();
    }

    /// <summary>An if: as an expression: normalized, and without the optional ${{ }} around it.</summary>
    // A shared build is pull-request code built with the read-only token: the same trust as the shards of that run that test it,
    // and no more. So only product's own steps may name the artifact, only behind the switch (a pull request, a hosted x64 leg),
    // and a shard that took none builds, blocking, as it always did; no step of the five may fail the shard.
    static IEnumerable<string> BuildOnceProblems(Dictionary<string, YamlMappingNode> jobs)
    {
        static bool Artifact(YamlMappingNode step, string kind) => (Scalar(step, "uses") ?? "").StartsWith($"actions/{kind}-artifact@", StringComparison.OrdinalIgnoreCase);
        static string Selector(YamlMappingNode step) => Child(step, "with") is YamlMappingNode with ? Scalar(with, "name") ?? Scalar(with, "pattern") ?? "" : "";
        // Either real name, by download-artifact's own matching (minimatch: * ? [..]; braces and extglobs count as a match). An
        // expression stands for its job's matrix values if it is matrix.<key>, else for one of the strings it quotes, and for
        // anything if there is none or one holds a brace; the values it stands for are globs too (a quoted 'product-*').
        // Whatever this matcher does not model counts as a match: a negated pattern (!x matches every other name) and a
        // backslash (minimatch's escape). A run: step is covered where it says `gh run download` or fetches an artifact's zip.
        static bool Globs(YamlMappingNode job, string selector)
        {
            const string expression = @"\$\{\{(.*?)\}\}";
            var literal = Regex.Replace(selector, expression, "", RegexOptions.Singleline);
            if (literal.IndexOfAny(['{', '}', '(', ')', '|', '\\']) >= 0 || selector.TrimStart().StartsWith('!')) return true;
            string Glob(string text) => Regex.Replace(text, @"\[!?[^\]]+\]|.", m => m.Value switch
            {
                "*" => ".*", "?" => ".", { Length: > 1 } set => set.Replace("[!", "[^", StringComparison.Ordinal), var one => Regex.Escape(one),
            }, RegexOptions.Singleline);
            string Values(string code)
            {
                var values = Regex.Match(code.Trim(), @"^matrix\.([\w-]+)$") is { Success: true } key && Child(job, "strategy") is YamlMappingNode strategy
                    ? strategy.AllNodes.OfType<YamlMappingNode>().SelectMany(m => Child(m, key.Groups[1].Value) switch
                        { YamlScalarNode one => [one.Value ?? ""], YamlSequenceNode list => list.OfType<YamlScalarNode>().Select(v => v.Value ?? ""), _ => Array.Empty<string>() }).ToList()
                    : Regex.Matches(code, "'([^']*)'").Select(m => m.Groups[1].Value).ToList();
                return values.Count > 0 && !values.Any(v => v.IndexOfAny(['{', '}', '(', ')', '|', '\\', '!']) >= 0) ? "(?:" + string.Join("|", values.Select(Glob)) + ")" : ".*";
            }
            var regex = "^" + Regex.Replace(selector, expression + @"|\[!?[^\]]+\]|.", m => m.Value.StartsWith("${{", StringComparison.Ordinal) ? Values(m.Groups[1].Value) : Glob(m.Value), RegexOptions.Singleline) + "$";
            return new[] { "-ubuntu-latest", "-windows-latest" }.Any(os => Regex.IsMatch(BuildOnce + os, regex, RegexOptions.IgnoreCase));
        }
        static bool MayMatch(YamlMappingNode job, YamlMappingNode step)
        {
            var selectors = Child(step, "with") is YamlMappingNode with ? new[] { Scalar(with, "name"), Scalar(with, "pattern") }.OfType<string>().ToList() : [];
            var run = Scalar(step, "run") ?? "";
            return selectors.Any(s => s.Contains(BuildOnce, StringComparison.OrdinalIgnoreCase)) || run.Contains("gh run download", StringComparison.OrdinalIgnoreCase)
                || run.Contains("archive_download_url", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(run, @"/artifacts/[^\s""']*/zip", RegexOptions.IgnoreCase)
                || Artifact(step, "download") && (selectors.Count == 0 || selectors.Any(s => Globs(job, s)));
        }
        // The rule reads ci.yml alone, so it cannot see inside a reusable workflow or a composite action. Another job may call
        // only the composite actions listed here, each reviewed to touch no artifact (CiBuildOnceTests reads them), and no
        // reusable workflow at all.
        static bool Opaque(YamlMappingNode step) => Scalar(step, "uses") is { } uses && uses.StartsWith("./", StringComparison.Ordinal) && !BuildOnceSafeActions.Contains(uses);
        foreach (var (id, job) in jobs.Where(j => j.Key != "product"))
            if (Needs(job).Contains(BuildOnce) || Child(job, "uses") is not null || Steps(job).Any(st => MayMatch(job, st) || Opaque(st)))
                yield return $"ci.yml job {id} names, or may download, the build product's shards share ({BuildOnce}-*), or calls a reusable workflow or an unlisted local action the rule cannot see into: only product's own steps may, and what packs, signs, publishes or attests builds from its own checkout";
        if (!jobs.TryGetValue("product", out var product))
            yield break;
        var steps = Steps(product).ToList();
        YamlMappingNode? Id(string id) => steps.SingleOrDefault(st => Scalar(st, "id") == id);
        var (look, fetch, take, clean, stage, share) = (Id("look-build"), Id("shared-build"), Id("take-build"), Id("clean-build"), Id("stage-build"), Id("share-build"));
        var env = Child(product, "env") as YamlMappingNode;
        if (look is null && fetch is null && take is null && clean is null && stage is null && share is null && !steps.Any(st => MayMatch(product, st)) && (env is null || Child(env, "BUILD_ONCE") is null))
            yield break;
        var builds = steps.Where(st => Normalize(Scalar(st, "run") ?? "") == "dotnet build AgentBridge.slnx -c Release --nologo").ToList();
        if (builds.Count != 1 || Expression(Scalar(builds[0], "if") ?? "") != "steps.take-build.outputs.taken != 'true'" || Scalar(builds[0], "continue-on-error") is not null)
            yield return "ci.yml product must build the solution itself, blocking, in exactly one step, whenever it took no shared build: if: steps.take-build.outputs.taken != 'true'";
        if (builds.Count != 1)
            yield break;
        bool Step(YamlMappingNode? step, string condition) => step is not null && Expression(Scalar(step, "if") ?? "") == condition && Scalar(step, "continue-on-error") == "true";
        var scripts = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n",
            new[] { look, take, clean, stage }.Select(st => (st is null ? "" : Scalar(st, "run") ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Trim())))));
        var shared = share is not null && Child(share, "with") is YamlMappingNode upload ? upload : new YamlMappingNode();
        if (env is null || Normalize(Scalar(env, "BUILD_ONCE") ?? "") != BuildOnceSwitch || !Step(look, BuildOnceHosted)
            || !Step(fetch, "steps.look-build.outcome == 'success' && steps.look-build.outputs.found != '0'") || !Artifact(fetch!, "download") || Selector(fetch!) != BuildOnceArtifact
            || !Step(take, "steps.shared-build.outcome == 'success'") || !Step(stage, BuildOnceShares)
            || !Step(clean, "steps.shared-build.outcome == 'success' && steps.take-build.outputs.taken != 'true'")
            || !Step(share, "steps.stage-build.outcome == 'success'") || !Artifact(share!, "upload") || Scalar(shared, "name") != BuildOnceArtifact
            || Scalar(shared, "retention-days") != "1" || Child(shared, "overwrite") is not null
            || steps.Count(st => MayMatch(product, st)) != 2 || steps.Count(st => (Scalar(st, "run") ?? "").Contains("taken=", StringComparison.Ordinal)) != 1
            || !(steps.IndexOf(look!) < steps.IndexOf(fetch!) && steps.IndexOf(fetch!) < steps.IndexOf(take!) && steps.IndexOf(take!) < steps.IndexOf(clean!) && steps.IndexOf(clean!) < steps.IndexOf(builds[0])
                && steps.IndexOf(builds[0]) < steps.IndexOf(stage!) && steps.IndexOf(stage!) < steps.IndexOf(share!)))
            yield return $"ci.yml product may share a build only as its steps look-build, shared-build, take-build, clean-build, stage-build and share-build, in that order around the one build step, each continuing on error, behind env BUILD_ONCE: {BuildOnceSwitch} and {BuildOnceHosted}; the artifact is {BuildOnceArtifact}, kept 1 day, never overwritten, and only {BuildOnceShares} shares";
        else if (scripts != BuildOnceScripts)
            yield return $"ci.yml product's look-build, take-build, clean-build and stage-build scripts changed (SHA-256 {scripts}, pinned {BuildOnceScripts}): re-review that a shard unpacks only its own commit's and system's build with the manifest's digest and removes one it did not take whole, then update CiPlan's pin";
        // look-build lists this run's artifacts, which needs actions: read; without it every look fails and every shard builds.
        if (Child(product, "permissions") is not YamlMappingNode granted || granted.Children.Count != 2 || Scalar(granted, "contents") != "read" || Scalar(granted, "actions") != "read")
            yield return "ci.yml product must have exactly permissions contents: read and actions: read: look-build lists the run's artifacts, and nothing in product writes";
        // A taker skips the build, and with it the restore that fills the package folder its tests and publishes read from; the
        // package cache may have missed. It restores instead, blocking, between the cleanup and the build.
        var restores = steps.Where(st => Normalize(Scalar(st, "run") ?? "") == BuildOnceRestore).ToList();
        if (restores.Count != 1 || Expression(Scalar(restores[0], "if") ?? "") != "steps.take-build.outputs.taken == 'true'" || Scalar(restores[0], "continue-on-error") is not null
            || clean is null || !(steps.IndexOf(clean) < steps.IndexOf(restores[0]) && steps.IndexOf(restores[0]) < steps.IndexOf(builds[0])))
            yield return $"ci.yml product must restore the solution, blocking, in exactly one step between clean-build and the build, whenever it took a shared build: {BuildOnceRestore}, if: steps.take-build.outputs.taken == 'true'";
    }

    static string Expression(string condition)
    {
        var text = Normalize(condition);
        return text.StartsWith("${{", StringComparison.Ordinal) && text.EndsWith("}}", StringComparison.Ordinal) ? text[3..^2].Trim() : text;
    }

    // Named explicitly: a bare "ci.yml" covers every job for the completeness check, but the plan
    // gates jobs by exact name (Program.JobsOf lists it as "*"), so it would select no job (#523).
    static bool RunsIn(Suite suite, string job) =>
        !string.IsNullOrWhiteSpace(suite.Where)
        && Completeness.ParseWhere(suite.Where).Any(w => w.File == "ci.yml" && w.Jobs.Contains(job, StringComparer.Ordinal));

    static YamlNode? Child(YamlMappingNode map, string key) =>
        map.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    static string? Scalar(YamlMappingNode map, string key) => (Child(map, key) as YamlScalarNode)?.Value;

    static IEnumerable<YamlMappingNode> Steps(YamlMappingNode job) =>
        Child(job, "steps") is YamlSequenceNode steps ? steps.Children.OfType<YamlMappingNode>() : [];

    static HashSet<string> Needs(YamlMappingNode job) => Child(job, "needs") switch
    {
        YamlScalarNode { Value: { } one } => new(StringComparer.Ordinal) { one },
        YamlSequenceNode many => many.Children.OfType<YamlScalarNode>().Select(n => n.Value!).ToHashSet(StringComparer.Ordinal),
        _ => new(StringComparer.Ordinal),
    };
}
