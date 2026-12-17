using System.Text.Json;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public class RevertCulpritCommandTests
{
    const string Green = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Red = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    const string Branch = "revert-culprit/bbbbbbbbbbbb";
    const string Missing = "GH_TOKEN is not set, so no revert branch can be pushed; nothing was opened.";

    [Fact]
    public void Workflow_builds_main_native_source_and_propagates_failures_with_the_existing_authority()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", "revert-culprit.yml"))));
        var workflow = (YamlMappingNode)yaml.Documents[0].RootNode;
        Assert.Equal(new[] { "schedule", "workflow_dispatch" }, ((YamlMappingNode)workflow["on"]).Children.Keys.Select(k => k.ToString()));
        var job = (YamlMappingNode)((YamlMappingNode)workflow["jobs"])["revert"];
        Assert.Equal("5", job["timeout-minutes"].ToString());
        Assert.Equal("false", ((YamlMappingNode)workflow["concurrency"])["cancel-in-progress"].ToString());
        Assert.Equal(new[] { "contents=write", "pull-requests=write", "issues=write", "actions=read" },
            ((YamlMappingNode)job["permissions"]).Children.Select(p => $"{p.Key}={p.Value}"));
        var steps = ((YamlSequenceNode)job["steps"]).Children.Cast<YamlMappingNode>().ToArray();
        var checkout = (YamlMappingNode)steps[0]["with"];
        Assert.Equal("main", checkout["ref"].ToString());
        Assert.Equal("100", checkout["fetch-depth"].ToString());
        Assert.Equal("false", checkout["persist-credentials"].ToString());
        Assert.StartsWith("actions/setup-dotnet@", steps[1]["uses"].ToString());
        Assert.Equal("10.0.x", ((YamlMappingNode)steps[1]["with"])["dotnet-version"].ToString());
        Assert.Equal("dotnet build tools/AgentBridge.Quality -c Release -m:1", steps[2]["run"].ToString());
        Assert.Equal("dotnet tools/AgentBridge.Quality/bin/Release/net10.0/agent-bridge-quality.dll revert-culprit --repository \"$REPOSITORY\"", steps[3]["run"].ToString());
        Assert.Equal("${{ github.token }}", ((YamlMappingNode)steps[3]["env"])["GH_TOKEN"].ToString());
        Assert.Equal("${{ github.repository }}", ((YamlMappingNode)steps[3]["env"])["REPOSITORY"].ToString());
        Assert.All(steps.Skip(2), step => Assert.Equal("bash", step["shell"].ToString()));
        Assert.All(steps, step => Assert.False(step.Children.ContainsKey("continue-on-error") || step.Children.ContainsKey("if")));
    }

    [Fact]
    public void Retired_scripts_have_no_CI_caller_and_native_tests_own_the_catalog_entry()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        foreach (var name in new[] { "revert-culprit.ps1", "test-revert-culprit.ps1" })
            Assert.False(File.Exists(Path.Combine(root, "quality", name)));
        Assert.DoesNotContain("quality/test-revert-culprit.ps1", File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml")));
        var suite = Assert.Single(Catalog.Load(Path.Combine(root, "quality", "catalog.yml")).Suites, s => s.Id == "revert-culprit");
        Assert.Equal("tests/AgentBridge.Quality.Tests", suite.Project);
        Assert.DoesNotContain("pwsh", suite.Command);
    }

    sealed class Scenario
    {
        internal bool NoGreen, GreenMain, HeadExists, Conflict, PushFails, Leftover, ParentMissing;
        internal int Minutes = 20, Commits = 1, Pulls = 1;
        internal string? Token = "offline-placeholder";
        internal string Test = "A.B.C.Method", RedSha = Red, Parent = Green;
        internal string[] Batch = [Red];
        internal Dictionary<int, string[]> Files = [];
        internal string FetchUrl = "https://github.com/o/r.git", PushUrl = "https://github.com/o/r.git";
        internal readonly List<string[]> Calls = [], GitCalls = [];
        internal readonly List<string> Effects = [];
        internal string? Body, Title, Artifact, FailEffect;
        internal string Tick() => RevertCulpritCommand.Execute("o/r", 15, DateTimeOffset.Parse("2026-11-09T08:00:00Z"),
            Gh, Git, branch =>
            {
                Assert.Equal(Branch, branch);
                Effects.Add("push");
                if (PushFails) throw new InvalidOperationException("masked ***");
            }, Token, ChangedFiles.RepoRoot(AppContext.BaseDirectory));
        object Item(string body) => new { number = 9, body, title = "", author = new { login = "app/github-actions" } };
        string Gh(string[] args)
        {
            Calls.Add(args);
            string Value(string key) => args[Array.IndexOf(args, key) + 1];
            object answer;
            if (args[0] == "api")
            {
                if (args[1].Contains("/runs?"))
                {
                    Assert.Equal("repos/o/r/actions/workflows/ci.yml/runs?branch=main&event=push&status=completed&per_page=100", args[1]);
                    object Run(long id, string conclusion, string at, string sha) => new { id, conclusion, updated_at = at, head_sha = sha, run_attempt = 1 };
                    var runs = new List<object> { Run(101, GreenMain ? "success" : "failure", $"2026-11-09T07:{60 - Minutes:00}:00Z", RedSha) };
                    if (!NoGreen) runs.Add(Run(100, "success", "2026-11-09T07:00:00Z", Green));
                    answer = new { workflow_runs = runs };
                }
                else if (args[1] == $"repos/o/r/compare/{Green}...{Red}")
                    answer = new { commits = Enumerable.Range(0, Commits).Select(i => new { sha = Batch[Math.Min(i, Batch.Length - 1)], parents = new[] { new { sha = Green } } }) };
                else if (Array.FindIndex(Batch, b => args[1] == $"repos/o/r/commits/{b}/pulls") is var i and >= 0)
                    answer = Enumerable.Range(0, Pulls).Select(n => new { number = 42 + n - Batch.Length + 1 + i, merged_at = "2026-11-09", @base = new { @ref = "main" }, merge_commit_sha = Batch[i], html_url = "https://github.com/o/r/pull/42" });
                else if (args is [_, "--paginate", "--slurp", var files] && Files.Keys.FirstOrDefault(k => files == $"repos/o/r/pulls/{k}/files?per_page=100") is var n and > 0)
                    answer = new[] { Files[n].Select(f => new { filename = f }) };
                else throw new InvalidOperationException("Unexpected API read.");
            }
            else if (args[1] == "list")
            {
                var label = args.Contains("--label") ? Value("--label") : "";
                answer = label switch
                {
                    "main-red" => new[] { Item($"main-red: run=101 attempt=1 sha=ignored\n```\nJob: product\n  {Test}\n```") },
                    "quarantined" => Array.Empty<object>(),
                    "revert-culprit" => Artifact == args[0] ? new[] { Item(Body!) } : [],
                    "" when args.Contains("--head") => HeadExists ? new[] { Item("") } : [],
                    _ => throw new InvalidOperationException("Unexpected list.")
                };
            }
            else if (args[0] == "issue" && args[1] == "view") answer = new { comments = Array.Empty<object>() };
            else if (args[1] == "create")
            {
                Effects.Add(args[0]);
                if (FailEffect == args[0]) throw new InvalidOperationException("ambiguous write");
                if (args[0] != "label") { Artifact = args[0]; Body = Value("--body"); Title = Value("--title"); }
                return "";
            }
            else throw new InvalidOperationException("Unexpected gh effect.");
            return JsonSerializer.Serialize(answer);
        }
        (int, string) Git(string[] args)
        {
            GitCalls.Add(args);
            return args[0] switch
            {
                "remote" => (0, args.Contains("--push") ? PushUrl : FetchUrl),
                "fetch" or "switch" => (0, ""),
                "rev-parse" => ParentMissing ? (1, "") : (0, Parent + "\n"),
                "ls-remote" => (Leftover ? 0 : 128, ""),
                "-c" => (Conflict ? 1 : 0, ""),
                "revert" when args[1] == "--abort" => (1, ""),
                _ => throw new InvalidOperationException("Unexpected git effect.")
            };
        }
    }

    [Fact]
    public void Green_and_under_threshold_keep_the_single_read_and_no_effects()
    {
        foreach (var s in new[] { new Scenario { GreenMain = true, Token = null }, new Scenario { Minutes = 14 } })
        {
            Assert.Equal(s.GreenMain ? "main is not red" : "red for 14 of 15 minutes", s.Tick());
            Assert.Single(s.Calls);
            Assert.Empty(s.Effects);
            Assert.Empty(s.GitCalls);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Token_is_required_after_dedup_before_proof_or_either_effect(bool noGreen)
    {
        var s = new Scenario { Token = null, NoGreen = noGreen };
        Assert.Equal(Missing, Assert.Throws<InvalidOperationException>(() => s.Tick()).Message);
        Assert.Equal(7, s.Calls.Count);
        Assert.Empty(s.Effects);
        Assert.Empty(s.GitCalls);
        s.HeadExists = true;
        Assert.Equal("revert PR already exists", s.Tick());
    }

    [Theory]
    [InlineData("label")]
    [InlineData("pr")]
    public void Ambiguous_writes_are_not_retried_or_replaced_with_another_artifact(string effect)
    {
        var s = new Scenario { FailEffect = effect };
        Assert.Equal("ambiguous write", Assert.Throws<InvalidOperationException>(() => s.Tick()).Message);
        Assert.Equal(effect == "label" ? new[] { "label" } : ["label", "push", "pr"], s.Effects);
    }

    [Fact]
    public void Invalid_command_options_and_repository_fail_before_any_remote_work()
    {
        foreach (var args in new[] { new[] { "--repository", "not-a-slug" }, new[] { "--bogus", "value" }, new[] { "--repository" } })
            Assert.Throws<ArgumentException>(() => Program.Run(["revert-culprit", .. args], TextWriter.Null));
    }

    [Fact]
    public void Fork_fetch_URL_is_refused_before_fetch_or_any_effect()
    {
        var s = new Scenario { FetchUrl = "https://github.com/fork/r.git" };
        Assert.Contains("origin fetch and push URLs", Assert.Throws<InvalidOperationException>(() => s.Tick()).Message);
        Assert.All(s.GitCalls, c => Assert.Equal("remote", c[0]));
        Assert.Empty(s.Effects);
    }

    [Theory]
    [InlineData("git@github.com:fork/r.git")]
    [InlineData("https://elsewhere.example/o/r.git")]
    [InlineData("https://github.com/o/r.git\nhttps://github.com/fork/r.git")]
    public void Fork_or_untrusted_push_URL_is_refused_with_matching_fetch_URL(string pushUrl)
    {
        var s = new Scenario { PushUrl = pushUrl };
        Assert.Contains("origin fetch and push URLs", Assert.Throws<InvalidOperationException>(() => s.Tick()).Message);
        Assert.All(s.GitCalls, c => Assert.Equal("remote", c[0]));
        Assert.Empty(s.Effects);
    }

    [Theory]
    [InlineData("https://GitHub.com/O/R.git", "git@github.com:o/r")]
    [InlineData("git@github.com:o/r.git", "ssh://git@github.com/O/R.git")]
    [InlineData("ssh://git@github.com/o/r", "https://github.com/o/r")]
    public void Matching_effective_fetch_and_push_URLs_allow_the_revert(string fetchUrl, string pushUrl)
    {
        var s = new Scenario { FetchUrl = fetchUrl, PushUrl = pushUrl };
        Assert.Equal("opened a revert PR for #42", s.Tick());
        Assert.Equal(new[] { "remote get-url --all origin", "remote get-url --push --all origin" },
            s.GitCalls.Take(2).Select(c => string.Join(' ', c)));
    }

    [Fact]
    public void Proven_revert_preserves_git_order_body_and_dedup_across_a_moved_first_red()
    {
        var s = new Scenario { Test = string.Join("\n  ", Enumerable.Range(1, 12).Select(n => $"Test{n}")) };
        Assert.Equal("opened a revert PR for #42", s.Tick());
        Assert.Equal(new[] { "label", "push", "pr" }, s.Effects);
        Assert.Equal(new[] { "remote get-url --all origin", "remote get-url --push --all origin",
            "fetch --quiet origin +refs/heads/main:refs/remotes/origin/main", $"rev-parse --verify --quiet {Red}^1",
            $"ls-remote --exit-code --heads origin {Branch}", $"switch --quiet -C {Branch} origin/main",
            $"-c user.name=github-actions[bot] -c user.email=41898282+github-actions[bot]@users.noreply.github.com revert --no-edit {Red}" },
            s.GitCalls.Select(a => string.Join(' ', a)));
        Assert.Equal("Revert #42: culprit of main red", s.Title);
        Assert.Equal("Reverts https://github.com/o/r/pull/42 (commit bbbbbbbbbbbb), the single culprit of main red: https://github.com/o/r/issues/9\n\n" +
            "Main has been red for 20 minutes with these failed tests:\n" + string.Join('\n', Enumerable.Range(1, 10).Select(n => $"- `Test{n}`")) +
            "\n\nOpened by quality/revert-culprit.ps1, which never arms or merges it; Quality gates and lands it.\n\n" +
            "Builder: quality/revert-culprit.ps1 (F5 guardian C4, #3211)\nAuthor-model: none (deterministic script)", s.Body);
        s.RedSha = Green;
        s.NoGreen = true;
        s.Token = null;
        Assert.Equal("revert PR already exists", s.Tick());
        Assert.Equal(3, s.Effects.Count);
    }

    [Theory]
    [InlineData("parent", "the culprit's parent is not in the local history, so the checkout holds too little of main to revert it")]
    [InlineData("leftover", "branch revert-culprit/bbbbbbbbbbbb exists without a pull request")]
    [InlineData("conflict", "the revert does not apply cleanly to main")]
    [InlineData("push", "the revert branch could not be pushed (masked ***)")]
    [InlineData("green", "no green main run precedes the red spell")]
    [InlineData("commits", "6 commits (or a merge commit) landed between the last green run and the first red run")]
    [InlineData("pulls", "the culprit commit has 0 merged pull requests")]
    public void Refusals_open_one_exact_issue_and_block_a_later_revert(string failure, string why)
    {
        var s = new Scenario { ParentMissing = failure == "parent", Leftover = failure == "leftover",
            Conflict = failure == "conflict", PushFails = failure == "push", NoGreen = failure == "green",
            Commits = failure == "commits" ? 6 : 1, Pulls = failure == "pulls" ? 0 : 1 };
        Assert.Equal("opened an issue: " + why, s.Tick());
        Assert.Equal(failure == "push" ? new[] { "label", "push", "issue" } : ["label", "issue"], s.Effects);
        Assert.Equal("Main red: no single culprit to revert (bbbbbbbbbbbb)", s.Title);
        Assert.Equal($"revert-culprit: first-red={Red}\nMain red: https://github.com/o/r/issues/9\n\nNo revert PR was opened: {why}. Failed tests:\n- `A.B.C.Method`", s.Body);
        if (failure == "conflict") Assert.Equal(new[] { "revert", "--abort" }, s.GitCalls.Last());
        if (failure is "parent" or "leftover") Assert.DoesNotContain(s.GitCalls, c => c.Contains("revert"));
        var effects = s.Effects.Count;
        s.ParentMissing = s.Leftover = s.Conflict = s.PushFails = s.NoGreen = false;
        s.Commits = s.Pulls = 1;
        s.Token = null;
        Assert.Equal("culprit issue already exists", s.Tick());
        Assert.Equal(effects, s.Effects.Count);
    }

    [Fact]
    public void A_batch_reverts_only_the_member_the_failing_suite_owns_and_otherwise_lists_the_candidates()
    {
        const string C = "cccccccccccccccccccccccccccccccccccccccc", D = "dddddddddddddddddddddddddddddddddddddddd";
        Scenario Batch(params string[][] files) => new()
        {
            Commits = 3, Batch = [C, D, Red], Parent = C, Test = "AgentBridge.Quality.Tests.RevertCulpritTests.Case",
            Files = files.Select((f, i) => (40 + i, f)).ToDictionary(p => p.Item1, p => p.Item2)
        };
        var s = Batch(["unowned/a.txt"], ["tools/AgentBridge.Quality/RevertCulprit.cs"], ["unowned/b.txt"]);
        Assert.Equal("opened a revert PR for #41", s.Tick());
        Assert.Contains(s.GitCalls, c => string.Join(' ', c) == $"rev-parse --verify --quiet {D}^1");
        Assert.EndsWith($"revert --no-edit {D}", string.Join(' ', s.GitCalls.Last()));
        Assert.StartsWith("Reverts https://github.com/o/r/pull/42 (commit dddddddddddd)", s.Body);
        Assert.Equal("Revert #41: culprit of main red", s.Title);
        s = Batch(["tools/AgentBridge.Quality/GitPush.cs"], ["tools/AgentBridge.Quality/RevertCulprit.cs"], ["unowned/b.txt"]);
        Assert.StartsWith("opened an issue: a merge-queue batch of 3 pull requests (#40, #41, #42) landed between the last green run and the first red run, and #40, #41 changed files owned by the failing suites (", s.Tick());
        Assert.DoesNotContain(s.GitCalls, c => c.Contains("revert") || c.Contains("--no-edit"));
        Assert.Equal(new[] { "label", "issue" }, s.Effects);
    }
}
