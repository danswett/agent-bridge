using System.Diagnostics;
using System.Text.Json;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

[Trait("Category", "Process")]
public class CiRunnerPoolTests
{
    static YamlMappingNode Jobs()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(
            ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"))));
        return (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
    }

    static YamlMappingNode Pool() => (YamlMappingNode)Jobs()["runner-pool"];
    static List<YamlMappingNode> Steps() => ((YamlSequenceNode)Pool()["steps"]).Children.Cast<YamlMappingNode>().ToList();
    static string Text(YamlMappingNode node, string key) => node.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value.ToString() : "";
    static YamlMappingNode Step(string id) => Steps().Single(s => Text(s, "id") == id);
    static string DispatchRuns(string runs)
    {
        if (runs.Length == 0 || runs.StartsWith('{')) return runs;
        static string Ago(string minutes) => DateTime.UtcNow.AddMinutes(-int.Parse(minutes)).ToString("yyyy-MM-ddTHH:mm:ssZ");
        var padded = runs.StartsWith("21*", StringComparison.Ordinal);
        var rows = (padded ? runs[3..] : runs).Split('|').Select(row => row.Split(';')).Select((f, i) => (object)new Dictionary<string, object?>
        {
            ["id"] = 4242 + i, ["display_title"] = f[0], ["status"] = f[1], ["created_at"] = Ago(f[2]), ["run_started_at"] = f.Length > 3 ? Ago(f[3]) : null,
        });
        if (padded)
            rows = Enumerable.Range(0, 20).Select(i => (object)new Dictionary<string, object?>
            {
                ["id"] = 4000 + i, ["display_title"] = "Release train b", ["status"] = "completed", ["created_at"] = Ago("1"), ["run_started_at"] = Ago("1"),
            }).Concat(rows);
        return JsonSerializer.Serialize(new { total_count = rows.Count(), workflow_runs = rows });
    }
    static object Runner(string pool, string status = "online", bool busy = false, bool rotated = false, string? name = null)
        => new { name, status, busy, labels = (pool == "ab-ci-linux"
            ? new[] { "self-hosted", "Linux", "X64", rotated ? "removed" : pool }
            : new[] { "self-hosted", "Windows", "X64", rotated ? "removed" : "ab-ci", pool }).Select(label => new { name = label }) };

    // Over about 3 CI jobs on one VM a shard takes about twice as long (Dec 14): a push admits at most the cap minus the VM's busy
    // runners, Windows (any pool) and Linux alike (#7594), of each VM's idle ab-ci-main runners, and still keeps one back for the
    // next plan.
    [Theory]
    [InlineData(null, "[7,5,6,8]", "per-VM cap (3)")]
    [InlineData("5", "[7,5,6,8,9,3,4,1]", "per-VM cap (5)")]
    [InlineData("0", "[7,5,6,8]", "per-VM cap (3)")]
    [InlineData("x", "[7,5,6,8]", "per-VM cap (3)")]
    [InlineData("16", "[7,5,6,8,9,3,4,1,2]", "none")]
    public void A_push_admits_at_most_the_per_vm_cap_minus_each_vms_busy_windows_runners(string? cap, string expected, string reason)
    {
        // vm01: 6 idle, 2 busy (one ab-ci-pr). vm02: 4 idle, 1 busy Linux runner. One idle runner whose name names no VM.
        var runners = Enumerable.Range(1, 6).Select(i => Runner("ab-ci-main", name: $"ab-ci-vm01-{i}"))
            .Concat([Runner("ab-ci-main", busy: true, name: "ab-ci-vm01-7"), Runner("ab-ci-pr", busy: true, name: "ab-ci-vm01-8")])
            .Concat(Enumerable.Range(1, 4).Select(i => Runner("ab-ci-main", name: $"ab-ci-vm02-{i}")))
            .Concat([Runner("ab-ci-linux", busy: true, name: "ab-ci-linux-vm02-1"), Runner("ab-ci-main", name: "spare")]).ToArray();
        var pages = JsonSerializer.Serialize(new[] { new { total_count = runners.Length, runners } });
        var result = RunPool("push", pages, scenario: cap is null ? null : new Dictionary<string, string> { ["PER_VM_CAP"] = cap });
        // Default cap 3: vm01 admits 1 (3 - 2 busy), vm02 2 (3 - its busy Linux runner), the unnamed spare 1 = 4,
        // under 11 idle - 1 kept.
        Assert.Equal(expected, result.Shards);
        Assert.Equal($"Runner pool: ab-ci-main=11; ab-ci-pr=0; hosted fallback reason: {reason}", result.Summary);
    }

    // #7594: Linux shards take only what a VM has left after its busy runners (both pools) and the Windows shards just admitted
    // there, so one VM's Linux and Windows runners can't oversubscribe it together. A Linux runner on no named VM is not capped.
    [Theory]
    [InlineData(0, 0, 2, "[2,3]")]
    [InlineData(2, 0, 2, "[2]")]
    [InlineData(0, 3, 2, "[]")]
    [InlineData(0, 2, 2, "[2]")]
    [InlineData(3, 0, 2, "[]")]
    public void Linux_shards_take_only_what_the_per_vm_cap_leaves(int idleWindows, int busyWindows, int idleLinux, string expected)
    {
        var runners = Enumerable.Range(1, idleWindows).Select(i => Runner("ab-ci-pr", name: $"ab-ci-vm09-{i}"))
            .Concat(Enumerable.Range(1, busyWindows).Select(i => Runner("ab-ci-pr", busy: true, name: $"ab-ci-vm09-b{i}")))
            .Concat(Enumerable.Range(1, idleLinux).Select(i => Runner("ab-ci-linux", name: $"ab-ci-linux-vm09-{i}"))).ToArray();
        var pages = JsonSerializer.Serialize(new[] { new { total_count = runners.Length, runners } });
        Assert.Equal(expected, RunPool("pull_request", pages).UbuntuProduct);
    }

    // This run's plan frees its ab-ci-main runner before any shard starts. Read with the run token after the inventory, a
    // plan still in progress held its runner then too, so the cap does not count it; a hosted plan, a name that is not an
    // ab-ci-vmN runner's, or a failed read counts as before.
    [Theory]
    [InlineData("ab-ci-vm01-7", 0, "[7,5,6,8,9,3]")]
    [InlineData("GitHub Actions 12|ab-ci-vm01-7", 0, "[7,5,6,8,9,3]")]
    [InlineData("ab-ci-vm02-1", 0, "[7,5,6,8,9]")]
    [InlineData("ab-ci-vm01-7 x", 0, "[7,5,6,8,9]")]
    [InlineData("GitHub Actions 12", 0, "[7,5,6,8,9]")]
    [InlineData("ab-ci-vm01-7", 1, "[7,5,6,8,9]")]
    public void A_push_does_not_count_its_own_plan_runner_against_the_per_vm_cap(string plan, int fail, string expected)
    {
        var runners = Enumerable.Range(1, 6).Select(i => Runner("ab-ci-main", name: $"ab-ci-vm01-{i}"))
            .Concat([Runner("ab-ci-main", busy: true, name: "ab-ci-vm01-7"), Runner("ab-ci-pr", busy: true, name: "ab-ci-vm01-8")])
            .Concat(Enumerable.Range(1, 4).Select(i => Runner("ab-ci-main", name: $"ab-ci-vm02-{i}")))
            .Concat([Runner("ab-ci-main", name: "spare")]).ToArray();
        var pages = JsonSerializer.Serialize(new[] { new { total_count = runners.Length, runners } });
        var result = RunPool("push", pages, scenario: new Dictionary<string, string> { ["POOL_JOBS"] = plan, ["JOBS_FAIL"] = $"{fail}" });
        Assert.Equal(expected, result.Shards);
    }

    // While a release of main (a dispatch run-named Release dev, train or critical, started or re-run in the last 3 hours) is
    // queued or running, a pull request's Windows shards all wait for ab-ci-pr instead of taking the hosted runners the release's
    // hosted jobs need: only with at least 3 ab-ci-pr runners online, and a failed or unparsable read holds nothing. A refused
    // dispatch (Release none) never holds, nor does a push or a pull request whose idle ab-ci-pr runners the per-VM cap held back.
    // Runs are "title;status;created minutes ago[;started minutes ago]", newest first; "21*" pads with 20 completed releases.
    const string Held = "none (a release is in flight: every Windows shard waits for ab-ci-pr)";
    [Theory]
    [InlineData("pull_request", "Release dev a;in_progress;10;10", 0, 3, "[7,5,6,8,9,3,4,1,2]", Held)]
    [InlineData("pull_request", "Release train a;queued;5", 0, 3, "[7,5,6,8,9,3,4,1,2]", Held)]
    [InlineData("pull_request", "Release critical a;in_progress;300;20", 0, 3, "[7,5,6,8,9,3,4,1,2]", Held)]
    [InlineData("pull_request", "21*Release dev a;waiting;30;30", 0, 3, "[7,5,6,8,9,3,4,1,2]", Held)]
    [InlineData("pull_request", "Release dev a;in_progress;10;10", 0, 4, "[]", "per-VM cap (3)", "vm03")]
    [InlineData("pull_request", "Release none a;in_progress;2;2", 0, 3, "[7]", "insufficient eligible runners")]
    [InlineData("pull_request", "Release dev a;completed;10;10", 0, 3, "[7]", "insufficient eligible runners")]
    [InlineData("pull_request", "Release dev a;in_progress;240;240", 0, 3, "[7]", "insufficient eligible runners")]
    [InlineData("pull_request", "", 0, 3, "[7]", "insufficient eligible runners")]
    [InlineData("pull_request", "Release dev a;in_progress;10;10", 1, 3, "[7]", "insufficient eligible runners")]
    [InlineData("pull_request", "{not json", 0, 3, "[7]", "insufficient eligible runners")]
    [InlineData("pull_request", "Release dev a;in_progress;10;10", 0, 2, "[7]", "insufficient eligible runners")]
    [InlineData("push", "Release dev a;in_progress;10;10", 0, 3, "[]", "no eligible runners")]
    public void A_release_in_flight_holds_a_pull_requests_windows_shards_for_ab_ci_pr(string eventName, string runs, int fail, int online, string expected, string reason, string busyVm = "vm04")
    {
        // One idle ab-ci-pr runner and the rest busy (on vm03, its VM, they leave the cap no room), plus an offline one.
        var runners = new[] { Runner("ab-ci-pr", name: "ab-ci-vm03-1"), Runner("ab-ci-pr", status: "offline", name: "ab-ci-vm03-9") }
            .Concat(Enumerable.Range(2, online - 1).Select(i => Runner("ab-ci-pr", busy: true, name: $"ab-ci-{busyVm}-{i}"))).ToArray();
        var pages = JsonSerializer.Serialize(new[] { new { total_count = runners.Length, runners } });
        var result = RunPool(eventName, pages, scenario: new Dictionary<string, string> { ["RELEASES"] = DispatchRuns(runs), ["RELEASES_FAIL"] = $"{fail}" });
        Assert.Equal(expected, result.Shards);
        Assert.EndsWith($"hosted fallback reason: {reason}", result.Summary);
    }

    // AB_CI_PR_POOL_WAIT=true holds a pull request's Windows shards for ab-ci-pr with no release in flight, under the same guards
    // (3 ab-ci-pr runners online, the cap admitting every idle one); unset or any other value (case-sensitive: TRUE is off) leaves the spill to hosted.
    [Theory]
    [InlineData("pull_request", "true", 3, "[7,5,6,8,9,3,4,1,2]", "none (AB_CI_PR_POOL_WAIT: every Windows shard waits for ab-ci-pr)")]
    [InlineData("pull_request", "", 3, "[7]", "insufficient eligible runners")]
    [InlineData("pull_request", "1", 3, "[7]", "insufficient eligible runners")]
    [InlineData("pull_request", "TRUE", 3, "[7]", "insufficient eligible runners")]
    [InlineData("pull_request", "True", 3, "[7]", "insufficient eligible runners")]
    [InlineData("pull_request", "true", 2, "[7]", "insufficient eligible runners")]
    [InlineData("push", "true", 3, "[]", "no eligible runners")]
    public void The_pr_pool_wait_variable_holds_a_pull_requests_windows_shards_for_ab_ci_pr(string eventName, string wait, int online, string expected, string reason)
    {
        var runners = new[] { Runner("ab-ci-pr", name: "ab-ci-vm03-1") }
            .Concat(Enumerable.Range(2, online - 1).Select(i => Runner("ab-ci-pr", busy: true, name: $"ab-ci-vm04-{i}"))).ToArray();
        var pages = JsonSerializer.Serialize(new[] { new { total_count = runners.Length, runners } });
        var result = RunPool(eventName, pages, scenario: new Dictionary<string, string> { ["PR_POOL_WAIT"] = wait, ["RELEASES"] = DispatchRuns("") });
        Assert.Equal(expected, result.Shards);
        Assert.EndsWith($"hosted fallback reason: {reason}", result.Summary);
    }

    // Plan's release-in-flight step (product's PR max-parallel, product-complete's pool on a main push) applies the same test as the hold, with the run token: a failed or
    // unparsable read writes nothing, so product's parallelism is unchanged.
    [Theory]
    [InlineData("Release dev a;in_progress;10;10", 0, "true")]
    [InlineData("Release train a;queued;5", 0, "true")]
    [InlineData("Release critical a;in_progress;300;20", 0, "true")]
    [InlineData("21*Release dev a;waiting;30;30", 0, "true")]
    [InlineData("Release none a;in_progress;2;2", 0, "false")]
    [InlineData("Release dev a;completed;10;10", 0, "false")]
    [InlineData("Release dev a;in_progress;240;240", 0, "false")]
    [InlineData("", 0, "false")]
    [InlineData("Release dev a;in_progress;10;10", 1, null)]
    [InlineData("{not json", 0, null)]
    public async Task Plan_reports_a_release_in_flight_for_a_pull_requests_parallelism(string runs, int fail, string? expected)
    {
        var plan = ((YamlSequenceNode)((YamlMappingNode)Jobs()["plan"])["steps"]).Children.Cast<YamlMappingNode>().Single(s => Text(s, "id") == "release-in-flight");
        Assert.Equal("github.event_name == 'pull_request' || github.event_name == 'push' && github.ref == 'refs/heads/main' && vars.AB_CI_COMPLETE_ON_RELEASE == 'true'", Text(plan, "if"));
        Assert.Equal("true", Text(plan, "continue-on-error"));
        Assert.Equal("${{ github.token }}", Text((YamlMappingNode)plan["env"], "GH_TOKEN"));
        Assert.Equal("${{ steps.release-in-flight.outputs.release }}", Text((YamlMappingNode)((YamlMappingNode)Jobs()["plan"])["outputs"], "release"));
        var folder = Fixture.ScratchFolder();
        try
        {
            var start = new ProcessStartInfo("pwsh") { RedirectStandardOutput = true, RedirectStandardError = true };
            start.Environment["GH_TOKEN"] = "run-token";
            start.Environment["REPO"] = "owner/repo";
            start.Environment["RELEASES"] = DispatchRuns(runs);
            start.Environment["RELEASES_FAIL"] = $"{fail}";
            start.Environment["STEP_SCRIPT"] = Text(plan, "run");
            start.Environment["GITHUB_OUTPUT"] = Path.Combine(folder, "output");
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
                """
                $ErrorActionPreference = 'Stop'
                function gh {
                  if ("$args" -notmatch '^api repos/owner/repo/actions/workflows/ci\.yml/runs\?event=workflow_dispatch&branch=main&per_page=(\d+)$') { throw "unexpected gh $args" }
                  $perPage = [int]$Matches[1]
                  $global:LASTEXITCODE = [int]$env:RELEASES_FAIL
                  if ($env:RELEASES -and -not $env:RELEASES.StartsWith('{"total_count"')) { $env:RELEASES }
                  elseif ($env:RELEASES) { $page = $env:RELEASES | ConvertFrom-Json; $page.workflow_runs = @($page.workflow_runs | Select-Object -First $perPage); $page | ConvertTo-Json -Depth 5 }
                }
                try { & ([scriptblock]::Create($env:STEP_SCRIPT)) } catch { exit 1 }
                """ })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("pwsh did not start.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(30000)) { process.Kill(entireProcessTree: true); throw new TimeoutException("Release step test timed out."); }
            Assert.True((process.ExitCode == 0) == (expected is not null), await output + await error);
            var written = Path.Combine(folder, "output");
            Assert.Equal(expected is null ? [] : [$"release={expected}"], File.Exists(written) ? File.ReadAllLines(written) : []);
        }
        finally { Fixture.Delete(folder); }
    }

    // The release pool (ab-ci-rel-vmN-*, ab-ci-rel-linux-vmN-*) shares the VMs: its busy runners count against their VM's cap,
    // and its idle ones, with none of the pools' labels, are never admitted. A plan on a release runner is excluded like any.
    [Theory]
    [InlineData("pull_request", "", "[7]")]
    [InlineData("push", "", "[7]")]
    [InlineData("push", "ab-ci-rel-vm03-1", "[7,5]")]
    public void Release_runners_count_against_their_vms_cap_and_are_never_admitted(string eventName, string plan, string expected)
    {
        static object Release(string name, bool busy, string os) => new { name, status = "online", busy,
            labels = new[] { "self-hosted", os, "X64", "ab-ci-release" }.Select(label => new { name = label }) };
        var pool = eventName == "push" ? "ab-ci-main" : "ab-ci-pr";
        var runners = Enumerable.Range(1, 4).Select(i => Runner(pool, name: $"ab-ci-vm03-{i}"))
            .Concat([Release("ab-ci-rel-vm03-1", true, "Windows"), Release("ab-ci-rel-linux-vm03-1", true, "Linux"),
                Release("ab-ci-rel-vm03-2", false, "Windows"), Release("ab-ci-rel-vm04-1", false, "Windows"), Release("ab-ci-rel-linux-vm04-1", false, "Linux")]).ToArray();
        var pages = JsonSerializer.Serialize(new[] { new { total_count = runners.Length, runners } });
        var result = RunPool(eventName, pages, scenario: new Dictionary<string, string> { ["POOL_JOBS"] = plan });
        // vm03: the cap of 3 minus its 2 busy release runners admits 1 of its 4 idle runners; no release runner is idle capacity.
        Assert.Equal(expected, result.Shards);
        Assert.Equal("[]", result.UbuntuProduct);
        Assert.Contains($"{pool}=4;", result.Summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "[]")]
    [InlineData(1, "[2]")]
    [InlineData(2, "[2,3]")]
    [InlineData(3, "[2,3,4]")]
    [InlineData(6, "[2,3,4]")]
    public void Linux_inventory_keeps_the_container_shard_hosted_and_admits_at_most_three_idle_shards(int count, string expected)
    {
        var runners = new[] { Runner("ab-ci-linux", busy: true), Runner("ab-ci-linux", status: "offline"),
            Runner("ab-ci-linux", rotated: true), Runner("ab-ci-main") }
            .Concat(Enumerable.Range(0, count).Select(_ => Runner("ab-ci-linux"))).ToArray();
        var pages = runners.Chunk(3).Select(page => new { total_count = runners.Length, runners = page });
        var result = RunPool("push", JsonSerializer.Serialize(pages));
        Assert.Equal(expected, result.UbuntuProduct);
        var reason = count == 0 ? "no eligible runners" : count < 3 ? "insufficient eligible runners" : "none";
        Assert.Equal($"Linux pool: ab-ci-linux={count}; hosted fallback reason: {reason}", result.LinuxSummary);
    }

    [Theory]
    [InlineData("not json", false)]
    [InlineData("[{}]", false)]
    [InlineData("[]", true)]
    [InlineData("[{\"total_count\":2,\"runners\":[]}]", false)]
    public void Linux_inventory_is_hosted_on_failed_incomplete_or_unreadable_pages(string pages, bool fail)
        => Assert.Equal("[]", RunPool("push", pages, fail).UbuntuProduct);

    [Theory]
    [InlineData("")]
    [InlineData("false")]
    [InlineData("1")]
    public void Disabled_linux_routing_is_reported_even_when_idle_capacity_is_available(string enabled)
    {
        var pages = JsonSerializer.Serialize(new[] { new { total_count = 1, runners = new[] { Runner("ab-ci-linux") } } });
        var result = RunPool("push", pages, scenario: new Dictionary<string, string> { ["LINUX_PRODUCT"] = enabled });
        Assert.Equal("Linux pool: ab-ci-linux=unknown; hosted fallback reason: Linux product routing disabled", result.LinuxSummary);
    }

    [Theory]
    [InlineData("push", "true", false, false, true)]
    [InlineData("pull_request", "true", false, false, true)]
    [InlineData("pull_request", "true", true, false, false)]
    [InlineData("pull_request", "true", false, true, false)]
    [InlineData("push", "false", false, false, false)]
    [InlineData("workflow_dispatch", "true", false, false, false)]
    public void Linux_inventory_admission_preserves_master_fork_and_draft_guards_without_windows_switches(
        string eventName, string master, bool fork, bool draft, bool expected)
        => Assert.Equal(expected, MergeRuleTests.IfExpression.Evaluate(Text(Step("pool-credentials"), "if")
            .Replace("github.event.pull_request.draft", draft ? "true" : "false", StringComparison.Ordinal),
            new Dictionary<string, string?> {
                ["github.event_name"] = eventName, ["vars.AB_CI_SELF_HOSTED"] = master,
                ["github.repository"] = "owner/repo",
                ["github.event.pull_request.head.repo.full_name"] = eventName == "pull_request" ? (fork ? "fork/repo" : "owner/repo") : null,
                ["vars.AB_CI_RUNNER_POOLS"] = "false", ["vars.AB_CI_PR_SHARDS"] = "false",
            }));

    [Fact]
    public void Missing_credentials_and_failed_or_skipped_pool_steps_keep_every_shard_hosted()
    {
        var outputs = (YamlMappingNode)Pool()["outputs"];
        Assert.Equal("${{ steps.runner-pool.outcome == 'success' && !contains(github.event.pull_request.labels.*.name, 'fixes-main') && steps.runner-pool.outputs.shards || '[]' }}", Text(outputs, "shards"));
        var credentials = Step("pool-credentials");
        Assert.StartsWith("vars.AB_CI_SELF_HOSTED == 'true' && ", Text(credentials, "if"), StringComparison.Ordinal);
        Assert.Equal("${{ steps.runner-pool.outcome == 'success' && steps.runner-pool.outputs.ubuntu-product || '[]' }}", Text(outputs, "ubuntu-product"));
        Assert.Equal("${{ steps.runner-pool.outcome == 'success' && github.event_name == 'push' && github.ref == 'refs/heads/main' && vars.AB_CI_MAIN_BORROW_PR == 'true' && steps.runner-pool.outputs.borrow || '[]' }}", Text(outputs, "borrow"));
        Assert.Equal("${{ (secrets.AB_CI_RUNNER_POOL_APP_KEY || secrets.AB_CI_AUTOMATION_APP_PRIVATE_KEY) != '' }}", Text((YamlMappingNode)credentials["env"], "HAS_POOL_KEY"));
        // The pool's own read-only App once the owner sets its key; until then the automation App, as before.
        Assert.Equal("${{ secrets.AB_CI_RUNNER_POOL_APP_KEY != '' && vars.AB_CI_RUNNER_POOL_APP_ID || '6005029' }}", Text((YamlMappingNode)Step("pool-token")["with"], "app-id"));
        Assert.Equal("${{ secrets.AB_CI_RUNNER_POOL_APP_KEY || secrets.AB_CI_AUTOMATION_APP_PRIVATE_KEY }}", Text((YamlMappingNode)Step("pool-token")["with"], "private-key"));
        Assert.Equal("steps.pool-credentials.outputs.available == 'true'", Text(Step("pool-token"), "if"));
        Assert.Equal("read", Text((YamlMappingNode)Step("pool-token")["with"], "permission-administration"));
        Assert.Equal("steps.pool-token.outcome == 'success'", Text(Step("runner-pool"), "if"));
        foreach (var id in new[] { "pool-token", "runner-pool" })
        {
            Assert.Equal("true", Text(Step(id), "continue-on-error"));
            Assert.Equal("1", Text(Step(id), "timeout-minutes"));
        }
        Assert.Contains("runner-pool", ((YamlSequenceNode)((YamlMappingNode)Jobs()["product"])["needs"]).Children.Select(n => n.ToString()));
    }

    // Eng ruling Dec 14: only a main push with AB_CI_MAIN_PUSH_SHARDS set skips the hosted check, and product still runs
    // after it is skipped; a failed or cancelled check, or a failed plan, still stops product as before.
    [Theory]
    [InlineData("push", "refs/heads/main", "7,5", false)]
    [InlineData("push", "refs/heads/main", "", true)]
    [InlineData("push", "refs/heads/other", "7", true)]
    [InlineData("pull_request", "refs/pull/1/merge", "7", true)]
    [InlineData("schedule", "refs/heads/main", "7", true)]
    [InlineData("push", "refs/heads/main", "7,5", true, "true")]
    [InlineData("push", "refs/heads/main", "7,5", false, "false")]
    public void Only_a_main_push_with_static_shards_skips_the_hosted_pool_check(string eventName, string gitRef, string shards, bool runs, string? borrow = null)
        => Assert.Equal(runs, MergeRuleTests.IfExpression.Evaluate(Text(Pool(), "if"), new Dictionary<string, string?>
        {
            ["github.event_name"] = eventName, ["github.ref"] = gitRef, ["vars.AB_CI_MAIN_PUSH_SHARDS"] = shards, ["vars.AB_CI_MAIN_BORROW_PR"] = borrow,
        }));

    // AB_CI_MAIN_BORROW_PR (SRE's C1-C4): a main push borrows idle ab-ci-pr runners, within the per-VM cap, only while no
    // ab-ci-main runner is idle and only for its static list, never shard 7 (main's cache writer). It admits nothing else,
    // names what it borrowed in the summary, and a failed read, a pull request or the variable unset borrows nothing.
    [Theory]
    [InlineData("push", "true", "1,2,3,4,5,6,7,8,9", false, false, "[5,6,8]")]
    [InlineData("push", "true", "7,5,1", false, false, "[5,1]")]
    [InlineData("push", "true", "1,2,3,4,5,6,7,8,9", true, false, "[]")]
    [InlineData("push", "", "1,2,3,4,5,6,7,8,9", false, false, "[]")]
    [InlineData("push", "true", "1,2,3,4,5,6,7,8,9", false, true, "[]")]
    [InlineData("pull_request", "true", "1,2,3,4,5,6,7,8,9", false, false, "[]")]
    public void A_main_push_borrows_idle_pr_runners_only_while_main_has_none(string eventName, string borrow, string pushShards, bool idleMain, bool fail, string expected)
    {
        // vm01: 4 idle ab-ci-pr, 1 busy ab-ci-pr (cap 3 lends 2), plus an unnamed idle ab-ci-pr runner = 3. Main's one runner is busy
        // (this run's plan) unless idleMain. An idle Linux runner would otherwise admit Ubuntu shards.
        var runners = Enumerable.Range(1, 4).Select(i => Runner("ab-ci-pr", name: $"ab-ci-vm01-{i}"))
            .Concat([Runner("ab-ci-pr", busy: true, name: "ab-ci-vm01-5"), Runner("ab-ci-pr", name: "spare"),
                Runner("ab-ci-main", busy: !idleMain, name: "ab-ci-vm02-1"), Runner("ab-ci-linux", name: "ab-ci-linux-vm03-1")]).ToArray();
        var pages = JsonSerializer.Serialize(new[] { new { total_count = runners.Length, runners } });
        var result = RunPool(eventName, pages, fail, new Dictionary<string, string> { ["BORROW"] = borrow, ["PUSH_SHARDS"] = pushShards });
        Assert.Equal(expected, result.Borrow);
        if (eventName == "push") { Assert.Equal("[]", result.Shards); Assert.Equal("[]", result.UbuntuProduct); }
        if (expected == "[]") Assert.Null(result.BorrowSummary);
        else Assert.Equal($"Borrowed PR runners: main's Windows shards {expected} queue for ab-ci-pr (AB_CI_MAIN_BORROW_PR; no ab-ci-main runner idle)", result.BorrowSummary);
    }

    [Theory]
    [InlineData("success", "success", "true", true)]
    [InlineData("success", "skipped", "true", true)]
    [InlineData("success", "failure", "true", false)]
    [InlineData("success", "cancelled", "true", false)]
    [InlineData("failure", "skipped", "true", false)]
    [InlineData("success", "skipped", "false", false)]
    public void Product_runs_after_a_skipped_pool_check_but_not_a_failed_one(string plan, string pool, string product, bool runs)
        => Assert.Equal(runs, MergeRuleTests.IfExpression.Evaluate(Text((YamlMappingNode)Jobs()["product"], "if"), new Dictionary<string, string?>
        {
            ["needs.plan.result"] = plan, ["needs.runner-pool.result"] = pool, ["needs.plan.outputs.product"] = product,
            ["needs.plan.outputs.whole-ring"] = "false", ["cancelled"] = pool == "cancelled" ? "true" : "false",
        }));

    // SRE read of #8456: on a main push with static lists runner-pool only decides borrowing, so a failed or timed-out pool
    // job (borrow '[]') must not skip main's shards; anywhere it routes the shards, its failure still stops product.
    [Theory]
    [InlineData("push", "refs/heads/main", "7,5", "failure", true)]
    [InlineData("push", "refs/heads/main", "7,5", "cancelled", false)]
    [InlineData("push", "refs/heads/main", "", "failure", false)]
    [InlineData("push", "refs/heads/other", "7,5", "failure", false)]
    [InlineData("pull_request", "refs/pull/1/merge", "7,5", "failure", false)]
    [InlineData("workflow_dispatch", "refs/heads/main", "7,5", "failure", false)]
    public void A_failed_borrow_check_on_a_static_main_push_still_runs_every_shard(string eventName, string gitRef, string shards, string pool, bool runs)
    {
        var product = (YamlMappingNode)Jobs()["product"];
        Assert.Equal(runs, MergeRuleTests.IfExpression.Evaluate(Text(product, "if"), new Dictionary<string, string?>
        {
            ["github.event_name"] = eventName, ["github.ref"] = gitRef, ["vars.AB_CI_MAIN_PUSH_SHARDS"] = shards,
            ["needs.plan.result"] = "success", ["needs.runner-pool.result"] = pool, ["needs.plan.outputs.product"] = "true",
            ["needs.plan.outputs.whole-ring"] = "false", ["cancelled"] = pool == "cancelled" ? "true" : "false",
        }));
        // A failed pool job's borrow output is '[]', so product routes every shard as with the variable unset.
        Assert.EndsWith("|| '[]' }}", Text((YamlMappingNode)Pool()["outputs"], "borrow"), StringComparison.Ordinal);
    }

    // #5038 review: the token action keeps the App token in its job for the post-job revoke, so the key and token stay
    // in a job that runs no repository code, holds no GITHUB_TOKEN permission but actions: read (this run's own jobs,
    // already public) and hands on only the shard list.
    [Fact]
    public void The_pool_token_never_shares_a_job_with_repository_code()
    {
        var permissions = (YamlMappingNode)Pool()["permissions"];
        Assert.Equal(["actions=read"], permissions.Children.Select(p => $"{p.Key}={p.Value}"));
        Assert.Equal(["shards", "ubuntu-product", "borrow"], ((YamlMappingNode)Pool()["outputs"]).Children.Keys.Select(k => k.ToString()));
        Assert.All(Steps(), s => Assert.Matches(@"^(actions/create-github-app-token@[0-9a-f]{40})?$", Text(s, "uses")));
        Assert.All(Steps(), s => Assert.DoesNotMatch(@"\./|tools[/\\]|\.ps1|dotnet", Text(s, "run")));
        foreach (var job in Jobs().Children.Where(p => p.Key.ToString() != "runner-pool"))
        {
            var yaml = new StringWriter();
            new YamlStream(new YamlDocument(job.Value)).Save(yaml, assignAnchors: false);
            Assert.DoesNotContain("AB_CI_AUTOMATION_APP_PRIVATE_KEY", yaml.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("AB_CI_RUNNER_POOL_APP_KEY", yaml.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("create-github-app-token", yaml.ToString(), StringComparison.Ordinal);
        }
    }

    [Theory]
    // A push keeps one idle ab-ci-main runner back for the next main push's plan (#7081), so its product
    // shards can never hold every runner that plan needs; a pull request's pool keeps nothing back.
    [InlineData("push", 0, "[]")]
    [InlineData("push", 1, "[]")]
    [InlineData("push", 2, "[7]")]
    [InlineData("push", 4, "[7,5,6]")]
    [InlineData("push", 6, "[7,5,6,8,9]")]
    [InlineData("push", 8, "[7,5,6,8,9,3,4]")]
    [InlineData("push", 10, "[7,5,6,8,9,3,4,1,2]")]
    [InlineData("pull_request", 0, "[]")]
    [InlineData("pull_request", 1, "[7]")]
    [InlineData("pull_request", 3, "[7,5,6]")]
    public void Only_idle_capacity_in_the_correct_pool_is_assigned_and_the_rest_overflows(string eventName, int count, string expected)
    {
        var pool = eventName == "push" ? "ab-ci-main" : "ab-ci-pr";
        var pages = new[] {
            new { total_count = 4 + count, runners = new[] { Runner(pool, busy: true), Runner(pool, status: "offline"), Runner(pool, rotated: true), Runner(pool == "ab-ci-main" ? "ab-ci-pr" : "ab-ci-main") } },
            new { total_count = 4 + count, runners = Enumerable.Range(0, count).Select(_ => Runner(pool)).ToArray() },
        };
        Assert.Equal(expected, RunPool(eventName, JsonSerializer.Serialize(pages)).Shards);
    }

    // Self-hosted, the NuGet cache is saved by the shard a push admits first: any other shard could stay hosted on every run
    // and leave the self-hosted key unwritten.
    [Fact]
    public void The_self_hosted_nuget_cache_writer_is_the_first_shard_a_push_admits()
    {
        var pages = JsonSerializer.Serialize(new[] { new { total_count = 2, runners = new[] { Runner("ab-ci-main"), Runner("ab-ci-main") } } });
        var first = RunPool("push", pages).Shards.Trim('[', ']');
        var save = ((YamlSequenceNode)((YamlMappingNode)Jobs()["product"])["steps"]).Children.Cast<YamlMappingNode>()
            .Single(s => Text(s, "name") == "Save NuGet packages to main's cache");
        Assert.Contains($"\"self-hosted-{first}\"", Text(save, "if"), StringComparison.Ordinal);
    }

    // SRE's C1: a self-hosted shard on the borrow list never saves, even the writer; hosted, or off the list, it still does.
    [Theory]
    [InlineData("self-hosted", "[7]", false)]
    [InlineData("self-hosted", "[5,6,8]", true)]
    [InlineData("self-hosted", "", true)]
    [InlineData("github-hosted", "", true)]
    [InlineData("github-hosted", "[1]", true)]
    public void A_borrowed_shard_never_saves_main_cache(string environment, string borrow, bool saves)
    {
        var save = ((YamlSequenceNode)((YamlMappingNode)Jobs()["product"])["steps"]).Children.Cast<YamlMappingNode>()
            .Single(s => Text(s, "name") == "Save NuGet packages to main's cache");
        Assert.Equal(saves, MergeRuleTests.IfExpression.Evaluate(Text(save, "if").Replace("fromJSON(", "(", StringComparison.Ordinal), new Dictionary<string, string?>
        {
            ["github.event_name"] = "push", ["github.ref"] = "refs/heads/main", ["steps.nuget.outputs.cache-hit"] = "",
            ["runner.environment"] = environment, ["matrix.shard"] = environment == "self-hosted" ? "7" : "1",
            ["needs.runner-pool.outputs.borrow"] = borrow,
        }));
    }

    // #5532: GitHub lists at most 100 runners per page, so idle capacity past the 100th runner is only on a later
    // page, and a read that stopped early must not pass as the whole inventory.
    [Theory]
    [InlineData(2, false, "[7,5]")]
    [InlineData(1, false, "[]")]
    [InlineData(1, true, "[]")]
    public void Eligible_runners_are_counted_across_every_page_and_a_missing_or_failed_page_stays_hosted(int pagesRead, bool fail, string expected)
    {
        var runners = Enumerable.Range(0, 101).Select(i => i is 0 or 50 or 100
            ? Runner("ab-ci-main")
            : Runner("ab-ci-main", status: i % 2 == 0 ? "offline" : "online", busy: i % 2 == 1)).ToArray();
        var pages = runners.Chunk(100).Take(pagesRead).Select(page => new { total_count = 101, runners = page });
        Assert.Equal(expected, RunPool("push", JsonSerializer.Serialize(pages), fail).Shards);
    }

    [Theory]
    [InlineData("push")]
    [InlineData("pull_request")]
    public void A_complete_empty_inventory_reports_known_zero_counts_and_no_eligible_runners(string eventName)
    {
        var result = RunPool(eventName, """[{"total_count":0,"runners":[]}]""");
        Assert.Equal("[]", result.Shards);
        Assert.Equal("Runner pool: ab-ci-main=0; ab-ci-pr=0; hosted fallback reason: no eligible runners", result.Summary);
    }

    [Theory]
    [InlineData("not json", false)]
    [InlineData("[{}]", false)]
    [InlineData("[]", true)]
    public void Api_errors_and_unreadable_inventory_fail_open_to_hosted(string pages, bool fail)
        => Assert.Equal("[]", RunPool("push", pages, fail).Shards);

    [Fact]
    public void A_runner_labelled_for_both_pools_disables_self_hosting_even_with_other_idle_capacity()
    {
        var labels = new[] { "self-hosted", "windows", "x64", "ab-ci", "ab-ci-main", "ab-ci-pr" }.Select(name => new { name });
        var pages = JsonSerializer.Serialize(new[] { new { total_count = 2, runners = new object[] { new { status = "online", busy = false, labels }, Runner("ab-ci-pr") } } });
        var result = RunPool("pull_request", pages);
        Assert.Equal("[]", result.Shards);
        Assert.Equal("Runner pool: ab-ci-main=0; ab-ci-pr=1; hosted fallback reason: overlapping runner pools", result.Summary);
    }

    [Theory]
    [InlineData("push", 0, "no eligible runners")]
    [InlineData("push", 4, "insufficient eligible runners")]
    [InlineData("push", 6, "insufficient eligible runners")]
    [InlineData("push", 10, "none")]
    [InlineData("pull_request", 0, "no eligible runners")]
    [InlineData("pull_request", 1, "insufficient eligible runners")]
    [InlineData("pull_request", 2, "insufficient eligible runners")]
    [InlineData("pull_request", 9, "none")]
    public void The_summary_counts_both_disjoint_idle_pools_and_explains_overflow(string eventName, int count, string reason)
    {
        var pool = eventName == "push" ? "ab-ci-main" : "ab-ci-pr";
        var pages = JsonSerializer.Serialize(new[] { new { total_count = 4 + count, runners = new[] {
            Runner(pool, busy: true), Runner(pool, status: "offline"), Runner(pool, rotated: true),
            Runner(pool == "ab-ci-main" ? "ab-ci-pr" : "ab-ci-main"),
        }.Concat(Enumerable.Range(0, count).Select(_ => Runner(pool))).ToArray() } });
        var main = eventName == "push" ? count : 1;
        var pr = eventName == "push" ? 1 : count;
        Assert.Equal($"Runner pool: ab-ci-main={main}; ab-ci-pr={pr}; hosted fallback reason: {reason}",
            RunPool(eventName, pages).Summary);
    }

    [Theory]
    [InlineData("POOLS_ENABLED", "false", "runner pools disabled (legacy routing)")]
    [InlineData("SELF_HOSTED", "false", "self-hosted disabled")]
    [InlineData("CREDENTIALS", "skipped", "event not eligible for reserved pools")]
    [InlineData("KEY_AVAILABLE", "false", "pool key absent")]
    [InlineData("TOKEN", "failure", "token unavailable")]
    [InlineData("INVENTORY", "failure", "runner inventory unavailable")]
    public void Skipped_failed_and_timed_out_steps_report_unknown_counts_not_zero(string key, string value, string reason)
    {
        var result = RunPool("push", "[{\"runners\":[]}]", scenario: new Dictionary<string, string> { [key] = value });
        Assert.Equal($"Runner pool: ab-ci-main=unknown; ab-ci-pr=unknown; hosted fallback reason: {reason}", result.Summary);
    }

    [Theory]
    [InlineData("not json", false)]
    [InlineData("[{}]", false)]
    [InlineData("[]", true)]
    public void Unreadable_inventory_has_a_fixed_reason_without_claiming_known_counts(string pages, bool fail)
        => Assert.Equal("Runner pool: ab-ci-main=unknown; ab-ci-pr=unknown; hosted fallback reason: runner inventory unavailable",
            RunPool("push", pages, fail).Summary);

    static (string Shards, string Summary, string UbuntuProduct, string LinuxSummary, string Borrow, string? BorrowSummary) RunPool(string eventName, string pages, bool fail = false,
        IReadOnlyDictionary<string, string>? scenario = null)
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            var start = new ProcessStartInfo("pwsh") { RedirectStandardOutput = true, RedirectStandardError = true };
            start.Environment["GH_TOKEN"] = "pool-token";
            start.Environment["RUN_TOKEN"] = "run-token";
            start.Environment.Remove("GITHUB_TOKEN");
            start.Environment["POOL_JOBS"] = "";
            start.Environment["JOBS_FAIL"] = "0";
            start.Environment["RELEASES"] = "";
            start.Environment["RELEASES_FAIL"] = "0";
            start.Environment["EVENT"] = eventName;
            start.Environment["POOL_PAGES"] = pages;
            start.Environment["POOL_SCRIPT"] = Text(Step("runner-pool"), "run");
            start.Environment["POOL_FAIL"] = fail ? "1" : "0";
            start.Environment["GITHUB_OUTPUT"] = Path.Combine(folder, "output");
            start.Environment["GITHUB_STEP_SUMMARY"] = Path.Combine(folder, "summary");
            start.Environment["SUMMARY_SCRIPT"] = Text(Step("pool-summary"), "run");
            foreach (var key in new[] { "POOLS_ENABLED", "SELF_HOSTED", "KEY_AVAILABLE", "LINUX_PRODUCT" }) start.Environment[key] = "true";
            foreach (var key in new[] { "CREDENTIALS", "TOKEN", "INVENTORY" }) start.Environment[key] = "success";
            if (scenario is not null)
                foreach (var pair in scenario) start.Environment[pair.Key] = pair.Value;
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
                // Like gh, all pages come back as one JSON array only with --paginate --slurp. The inventory answers only the
                // pool token and this run's jobs only the run token.
                """
                $ErrorActionPreference = 'Stop'
                function gh {
                  if ('--paginate' -in $args -and '--slurp' -in $args) {
                    $global:LASTEXITCODE = if ($env:GH_TOKEN -eq 'pool-token') { [int]$env:POOL_FAIL } else { 1 }; $env:POOL_PAGES
                  } elseif ("$args" -match 'actions/workflows/ci\.yml/runs\?event=workflow_dispatch&branch=main&per_page=(\d+)') {
                    $perPage = [int]$Matches[1]
                    $global:LASTEXITCODE = if ($env:GH_TOKEN -eq 'run-token') { [int]$env:RELEASES_FAIL } else { 1 }
                    if ($env:RELEASES -and -not $env:RELEASES.StartsWith('{"total_count"')) { $env:RELEASES }
                    elseif ($env:RELEASES) { $page = $env:RELEASES | ConvertFrom-Json; $page.workflow_runs = @($page.workflow_runs | Select-Object -First $perPage); $page | ConvertTo-Json -Depth 5 }
                  } else {
                    $global:LASTEXITCODE = if ($env:GH_TOKEN -eq 'run-token') { [int]$env:JOBS_FAIL } else { 1 }
                    if ($env:POOL_JOBS) { $env:POOL_JOBS -split '\|' }
                  }
                }
                & ([scriptblock]::Create($env:POOL_SCRIPT))
                $values = ConvertFrom-StringData (Get-Content $env:GITHUB_OUTPUT -Raw)
                $env:MAIN_COUNT = $values.main; $env:PR_COUNT = $values.pr; $env:REASON = $values.reason
                $env:LINUX_COUNT = $values.linux; $env:UBUNTU_SHARDS = $values.'ubuntu-product'; $env:BORROWED = $values.borrow
                & ([scriptblock]::Create($env:SUMMARY_SCRIPT))
                """ })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("pwsh did not start.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(30000)) { process.Kill(entireProcessTree: true); throw new TimeoutException("Runner pool test timed out."); }
            Assert.True(process.ExitCode == 0, output.Result + error.Result);
            var values = File.ReadAllLines(Path.Combine(folder, "output"))
                .Select(line => line.Split('=', 2)).ToDictionary(pair => pair[0], pair => pair[1]);
            var lines = File.ReadAllLines(Path.Combine(folder, "summary"));
            var borrowed = lines.SingleOrDefault(line => line.StartsWith("Borrowed PR runners: ", StringComparison.Ordinal));
            var summary = lines.Where(line => line != borrowed).ToArray();
            Assert.Equal(2, summary.Length);
            return (values["shards"], summary[0], values["ubuntu-product"], summary[1], values["borrow"], borrowed);
        }
        finally { Fixture.Delete(folder); }
    }
}
