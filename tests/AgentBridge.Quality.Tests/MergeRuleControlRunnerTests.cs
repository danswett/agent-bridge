using System.Diagnostics;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

/// <summary>
/// The merge rule's judge on its control runner (AB_CI_CONTROL_RUNNER; Engineering, Dec 17 2026): the one job that may
/// carry the merge-rule App's key to a reused machine, because that machine's start hook takes only main's merge-rule.yml.
/// Dec 17: a full hosted queue held each verdict 9 to 31 minutes for about 4 minutes of work.
/// </summary>
public class MergeRuleControlRunnerTests
{
    static readonly string Root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
    static readonly string Workflows = Path.Combine(Root, ".github", "workflows");
    static string MergeRule => File.ReadAllText(Path.Combine(Workflows, "merge-rule.yml")).ReplaceLineEndings("\n");
    static string Hook => File.ReadAllText(Path.Combine(Root, "quality", "control-runner", "job-started.sh")).ReplaceLineEndings("\n");

    static YamlMappingNode Document(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    [Fact]
    public void Without_the_switch_the_judge_is_hosted_as_before_and_only_true_sends_it_to_the_control_runner()
    {
        var route = ((YamlMappingNode)((YamlMappingNode)Document(MergeRule)["jobs"])["evaluate"])["runs-on"].ToString();
        Assert.Equal(RunnerRouting.TrustedControl, Regex.Replace(route, @"\s+", " ").Trim());
        var expression = route[3..^2].Replace("fromJSON('[\"self-hosted\",\"linux\",\"x64\",\"ab-ci-control\"]')", "'ab-ci-control'", StringComparison.Ordinal);
        foreach (var eventName in new[] { "pull_request_target", "status", "workflow_run", "check_suite", "schedule", "workflow_dispatch", "push" })
            foreach (var selfHosted in new[] { "true", "" })
            {
                string? Runner(string? control) => MergeRuleTests.IfExpression.Value(expression, new Dictionary<string, string?>
                {
                    ["github.event_name"] = eventName, ["github.ref"] = "refs/heads/main", ["vars.AB_CI_SELF_HOSTED"] = selfHosted,
                    ["vars.AB_CI_CONTROL_RUNNER"] = control,
                })?.ToString();
                foreach (var off in new[] { null, "", "false", "off", "1", "on", "yes" }) Assert.Equal("ubuntu-latest", Runner(off));
                Assert.Equal("ab-ci-control", Runner("true"));
            }
    }

    [Fact]
    public void Only_the_judge_names_the_control_runner_in_any_workflow()
    {
        foreach (var path in Directory.EnumerateFiles(Workflows).Where(p => p.EndsWith(".yml", StringComparison.Ordinal) || p.EndsWith(".yaml", StringComparison.Ordinal)))
        {
            var file = Path.GetFileName(path);
            var yaml = File.ReadAllText(path).ReplaceLineEndings("\n");
            Assert.DoesNotContain(RunnerRouting.Violations(yaml, file), p => p.Contains("ab-ci-control", StringComparison.Ordinal));
            if (file != "merge-rule.yml") { Assert.DoesNotContain("ab-ci-control", yaml, StringComparison.OrdinalIgnoreCase); continue; }
            var jobs = (YamlMappingNode)Document(yaml)["jobs"];
            Assert.Equal(["evaluate"], jobs.Children.Where(j => ((YamlMappingNode)j.Value).Children.TryGetValue("runs-on", out var r)
                && r.ToString().Contains("ab-ci-control", StringComparison.Ordinal)).Select(j => j.Key.ToString()));
        }
        // Behind ci.yml's own guard, or bare, another job that names it is refused.
        foreach (var route in new[] { "[self-hosted, linux, x64, ab-ci-control]", "${{ " + RunnerRouting.Guard + " && 'ab-ci-control' || 'ubuntu-latest' }}", RunnerRouting.TrustedControl })
            Assert.Contains(RunnerRouting.Violations($"on: push\njobs:\n  other:\n    runs-on: {(route.StartsWith('$') ? $"\"{route.Replace("\"", "\\\"", StringComparison.Ordinal)}\"" : route)}\n    steps: []\n", "ci.yml"),
                p => p.Contains("job other names ab-ci-control", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("vars.AB_CI_CONTROL_RUNNER == 'true' && ", "")]
    [InlineData("vars.AB_CI_CONTROL_RUNNER == 'true'", "vars.AB_CI_CONTROL_RUNNER != 'false'")]
    [InlineData("    environment: merge-rule\n", "    environment: other\n")]
    [InlineData("          ref: main\n          persist-credentials: false\n          sparse-checkout: quality", "          ref: ${{ github.event.pull_request.head.sha }}\n          persist-credentials: false\n          sparse-checkout: quality")]
    [InlineData("          persist-credentials: false\n          sparse-checkout: quality", "          persist-credentials: true\n          sparse-checkout: quality")]
    [InlineData("          sparse-checkout: quality", "          sparse-checkout: quality\n          repository: other/repo")]
    [InlineData("        run: sleep 45", "        run: echo '${{ github.event.pull_request.title }}'")]
    // Review, Dec 18: nothing of a pull request's, and nothing that runs before or beside the steps, on the key's machine.
    [InlineData("        run: sleep 45", "        run: gh pr checkout 7")]
    [InlineData("        run: sleep 45", "        run: git fetch origin refs/pull/7/merge")]
    [InlineData("    environment: merge-rule\n", "    environment: merge-rule\n    container: ubuntu:24.04\n")]
    [InlineData("    environment: merge-rule\n", "    environment: merge-rule\n    services:\n      db:\n        image: postgres\n")]
    [InlineData("uses: actions/setup-dotnet@", "uses: other/setup-dotnet@")]
    [InlineData("uses: actions/setup-dotnet@", "uses: docker://alpine@")]
    [InlineData("uses: actions/setup-dotnet@", "uses: actions/checkout/../evil@")]
    [InlineData("uses: actions/setup-dotnet@", "uses: ./local@")]
    [InlineData("    environment: merge-rule\n", "    environment: merge-rule\n    uses: ./.github/workflows/other.yml\n")]
    public void The_control_runner_exception_admits_only_the_pinned_judge(string before, string after)
    {
        var yaml = MergeRule;
        Assert.Empty(RunnerRouting.Violations(yaml, "merge-rule.yml"));
        Assert.Contains(before, yaml, StringComparison.Ordinal);
        Assert.Contains(RunnerRouting.Violations(yaml.Replace(before, after, StringComparison.Ordinal), "merge-rule.yml"), p => p.Contains("job evaluate", StringComparison.Ordinal));
        Assert.Contains(RunnerRouting.Violations(yaml, "other.yml"), p => p.Contains("job evaluate", StringComparison.Ordinal));
    }

    [Fact]
    public void The_hook_allows_exactly_the_events_the_workflow_declares()
    {
        var declared = ((YamlMappingNode)Document(MergeRule)["on"]).Children.Keys.Select(k => k.ToString()).Order(StringComparer.Ordinal);
        var allowed = Regex.Match(Hook, "(?m)^allowed_events=\"([a-z_ ]+)\"$").Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(declared, allowed.Order(StringComparer.Ordinal));
        Assert.Equal(allowed.Length, allowed.Distinct().Count());
    }

    const string Main = "owner/repo/.github/workflows/merge-rule.yml@refs/heads/main";

    [Theory]
    [InlineData("status", Main, "owner/repo", true, "allowed status")]
    [InlineData("pull_request_target", Main, "owner/repo", true, "allowed pull_request_target")]
    [InlineData("workflow_dispatch", Main, "owner/repo", true, "allowed workflow_dispatch")]
    // A pull request that points its own copy of a workflow at the runner, whichever file and event it uses.
    [InlineData("pull_request", "owner/repo/.github/workflows/merge-rule.yml@refs/pull/7/merge", "owner/repo", false, "workflow is not main's merge-rule.yml")]
    [InlineData("pull_request", "owner/repo/.github/workflows/ci.yml@refs/pull/7/merge", "owner/repo", false, "workflow is not main's merge-rule.yml")]
    [InlineData("pull_request", Main, "owner/repo", false, "event pull_request is not one")]
    [InlineData("push", Main, "owner/repo", false, "event push is not one")]
    [InlineData("merge_group", Main, "owner/repo", false, "event merge_group is not one")]
    [InlineData("workflow_dispatch", "owner/repo/.github/workflows/merge-rule.yml@refs/heads/topic", "owner/repo", false, "workflow is not main's merge-rule.yml")]
    [InlineData("schedule", "owner/repo/.github/workflows/ci.yml@refs/heads/main", "owner/repo", false, "workflow is not main's merge-rule.yml")]
    [InlineData("status", "other/repo/.github/workflows/merge-rule.yml@refs/heads/main", "other/repo", false, "repository is not owner/repo")]
    [InlineData("status check_suite", Main, "owner/repo", false, "event name is malformed")]
    [InlineData("", Main, "owner/repo", false, "unreadable")]
    [InlineData("status", "", "owner/repo", false, "unreadable")]
    [InlineData("status", Main, "", false, "unreadable")]
    public void The_hook_takes_only_mains_merge_rule_on_its_declared_events(string eventName, string workflow, string repository, bool allowed, string says)
    {
        var (exit, output, kept) = RunHook(eventName, workflow, repository);
        Assert.Equal(allowed ? 0 : 1, exit);
        Assert.Contains(says, output, StringComparison.Ordinal);
        Assert.Equal(allowed, output.Contains("ab-ci-control gate: allowed", StringComparison.Ordinal));
        Assert.Equal(!allowed, output.Contains("::error title=ab-ci-control refused::", StringComparison.Ordinal));
        // An allowed job starts from an empty tree; a refused one touches nothing.
        Assert.Equal(!allowed, kept);
    }

    // Review, Dec 18: the reset is an rm -rf, so the tree must be the runner's own: no "..", resolved, under the folder
    // the root-owned work-root file names, and never absent (a real job always has one).
    [Theory]
    [InlineData(null, "under", "ok", "repository file unreadable")]
    [InlineData("\n", "under", "ok", "repository file names no repository")]
    [InlineData("owner/repo\n", "elsewhere", "ok", "work tree is outside the runner's work folder")]
    [InlineData("owner/repo\n", "dotdot", "ok", "work tree path has a .. segment")]
    [InlineData("owner/repo\n", "unset", "ok", "work tree unreadable")]
    [InlineData("owner/repo\n", "relative", "ok", "work tree is not an absolute path")]
    // The folder beside it whose name only begins the same is not inside it.
    [InlineData("owner/repo\n", "evil", "ok", "work tree is outside the runner's work folder")]
    [InlineData("owner/repo\n", "under", "none", "work-root file unreadable")]
    [InlineData("owner/repo\n", "under", "empty", "work-root file must hold one line")]
    [InlineData("owner/repo\n", "under", "two", "work-root file must hold one line")]
    public void The_hook_fails_closed_without_its_files_or_with_a_tree_that_is_not_the_runners_own(string? repositoryText, string tree, string workRoot, string says)
    {
        var (exit, output, kept) = RunHook("status", Main, "owner/repo", repositoryText, tree, workRoot);
        Assert.Equal(1, exit);
        Assert.Contains(says, output, StringComparison.Ordinal);
        Assert.DoesNotContain("allowed", output, StringComparison.Ordinal);
        Assert.True(kept);
    }

    // A file an operator typed: a carriage return, a trailing space or another case still names the repository.
    [Theory]
    [InlineData("owner/repo\r\n", "under")]
    [InlineData("owner/repo  \n", "under")]
    [InlineData("Owner/Repo\n", "under")]
    [InlineData("owner/repo\n", "dot")]
    [InlineData("owner/repo\n", "slash")]
    [InlineData("owner/repo\n", "under", "slash")]
    public void The_hook_reads_its_repository_file_forgivingly_and_resolves_the_tree_before_it_resets_it(string repositoryText, string tree, string workRoot = "ok")
    {
        var (exit, output, kept) = RunHook("status", Main, "owner/repo", repositoryText, tree, workRoot);
        Assert.Equal(0, exit);
        Assert.Contains("ab-ci-control gate: allowed status", output, StringComparison.Ordinal);
        Assert.False(kept);
    }

    // GitHub's owner and repository names ignore case; a file name and a branch do not.
    [Theory]
    [InlineData("Owner/Repo/.github/workflows/merge-rule.yml@refs/heads/main", "Owner/Repo", 0)]
    [InlineData("owner/repo/.github/workflows/merge-rule.yml@refs/heads/Main", "owner/repo", 1)]
    [InlineData("owner/repo/.github/workflows/Merge-Rule.yml@refs/heads/main", "owner/repo", 1)]
    public void The_hook_ignores_case_in_the_repository_name_only(string workflow, string repository, int exit)
        => Assert.Equal(exit, RunHook("status", workflow, repository).Exit);

    static (int Exit, string Output, bool Kept) RunHook(string eventName, string workflow, string repository, string? repositoryText = "owner/repo\n", string where = "under", string workRoot = "ok")
    {
        var scratch = Directory.CreateTempSubdirectory("control-hook-").FullName;
        try
        {
            var hook = Path.Combine(scratch, "hook", "job-started.sh");
            Directory.CreateDirectory(Path.GetDirectoryName(hook)!);
            File.WriteAllText(hook, Hook);
            if (repositoryText is not null) File.WriteAllText(Path.Combine(scratch, "hook", "repository"), repositoryText);
            var work = Directory.CreateDirectory(Path.Combine(scratch, "_work")).FullName;
            var root = work.Replace('\\', '/');
            if (workRoot != "none") File.WriteAllText(Path.Combine(scratch, "hook", "work-root"), workRoot switch { "empty" => "\n", "two" => root + "\n" + root + "\n", "slash" => root + "/\n", _ => root + "\n" });
            var tree = Directory.CreateDirectory(Path.Combine(scratch, where switch { "elsewhere" => "elsewhere/_work", "evil" => "_work-evil", _ => "_work" }, "repo", "repo")).FullName;
            var left = Path.Combine(tree, "left-by-the-last-job.txt");
            File.WriteAllText(left, "x");
            var named = where switch { "dotdot" => Path.Combine(work, "other", "..", "repo", "repo"), "dot" => Path.Combine(work, ".", "repo", "repo"),
                "slash" => tree + "/", "relative" => "_work/repo/repo", _ => tree };
            var start = new ProcessStartInfo(OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe") : "bash") { RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add(hook.Replace('\\', '/'));
            foreach (var (key, value) in new Dictionary<string, string> { ["GITHUB_EVENT_NAME"] = eventName, ["GITHUB_WORKFLOW_REF"] = workflow,
                ["GITHUB_REPOSITORY"] = repository, ["GITHUB_WORKSPACE"] = named, ["GITHUB_RUN_ID"] = "1" })
                start.Environment[key] = value;
            if (where == "unset") start.Environment.Remove("GITHUB_WORKSPACE");
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, output, File.Exists(left));
        }
        finally { Directory.Delete(scratch, true); }
    }
}
