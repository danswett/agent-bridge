using System.Text.Json;
using System.Text.Json.Nodes;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public sealed class PrResultCiTests
{
    const string Repo = "danswett/agent-bridge";
    static readonly string Head = new('a', 40), Tree = new('b', 40);
    static Dictionary<string, JsonNode> Facts() => new()
    {
        ["actions/runs/123"] = JsonNode.Parse($$"""{"id":123,"event":"pull_request","path":".github/workflows/ci.yml","head_sha":"{{Head}}","run_attempt":1,"status":"completed","conclusion":"success","updated_at":"2026-12-09T08:00:00Z","head_repository":{"full_name":"{{Repo}}"},"pull_requests":[{"number":42}]}""")!,
        ["pulls/42"] = JsonNode.Parse("""{"number":42,"draft":false,"head":{"sha":"HEAD","ref":"feature","repo":{"full_name":"REPO"}},"base":{"ref":"main","repo":{"full_name":"REPO"}}}""".Replace("HEAD", Head).Replace("REPO", Repo))!,
        ["git/ref/heads/feature"] = JsonNode.Parse("""{"object":{"sha":"HEAD"}}""".Replace("HEAD", Head))!,
        ["actions/runs/123/attempts/1/jobs?per_page=100"] = JsonSerializer.SerializeToNode(new
        {
            total_count = 16,
            jobs = new[] { "plan", "product-complete", "quality-gate" }
                .Concat(from os in new[] { "ubuntu-latest", "windows-latest" } from shard in Enumerable.Range(1, os == "windows-latest" ? 9 : 4) select $"product ({os}, {shard}/{(os == "windows-latest" ? 9 : 4)})")
                .Select(name => new
                {
                    name,
                    head_sha = Head,
                    run_attempt = 1,
                    status = "completed",
                    conclusion = "success",
                    steps = new[] { new { name = "Prove reusable head tests", conclusion = "success" } }
                })
        })!
    };
    static string PolicyTree(string blob, string path = ".github/workflows/ci.yml") =>
        $"100644 blob {Head}\tquality/catalog.yml\0" + $"100644 blob {blob}\t{path}";
    static PrResultReuseCommand.ResultRecord Collect(Dictionary<string, JsonNode> facts, bool differentPolicy = false, string policyPath = ".github/workflows/ci.yml")
        => PrResultCi.Collect(123, (tool, args) =>
        {
            if (tool == "gh") return facts[args[1].Replace($"repos/{Repo}/", "", StringComparison.Ordinal)].ToJsonString();
            if (args[0] == "rev-parse") return args[1].EndsWith("^{tree}", StringComparison.Ordinal) ? Tree : Head;
            if (args[0] == "ls-tree") return PolicyTree(differentPolicy && args[2] == Head ? Tree : Head, policyPath);
            return "";
        });

    [Fact]
    public void A_changed_linked_stage_plan_cannot_reuse_an_old_policy_result()
    {
        Assert.Equal(Head, Collect(Facts(), policyPath: "src/AgentBridge.App.Core/SelfTestShard.cs").TestedCommit);
        Assert.Throws<InvalidDataException>(() => Collect(Facts(), differentPolicy: true, "src/AgentBridge.App.Core/SelfTestShard.cs"));
    }

    [Fact]
    public void The_protected_collector_binds_a_complete_first_attempt_to_the_actual_same_repo_head()
    {
        var record = Collect(Facts());
        Assert.False(record.AttestationVerified);
        Assert.Equal(Head, record.TestedCommit);
        Assert.Equal(Tree, record.Tree);
        Assert.Equal(16, record.Checks.Length);
    }

    [Theory]
    [InlineData("fork")]
    [InlineData("draft")]
    [InlineData("changed-head")]
    [InlineData("deleted-head")]
    [InlineData("rerun")]
    [InlineData("failed")]
    [InlineData("pagination")]
    [InlineData("missing-leg")]
    [InlineData("missing-proof")]
    [InlineData("workflow-change")]
    public void Incomplete_or_untrusted_CI_evidence_is_never_attested(string doubt)
    {
        var f = Facts();
        if (doubt == "fork") f["actions/runs/123"]["head_repository"]!["full_name"] = "fork/repo";
        if (doubt == "draft") f["pulls/42"]["draft"] = true;
        if (doubt == "changed-head") f["git/ref/heads/feature"]["object"]!["sha"] = new string('c', 40);
        if (doubt == "deleted-head") f.Remove("git/ref/heads/feature");
        if (doubt == "rerun") f["actions/runs/123"]["run_attempt"] = 2;
        if (doubt == "failed") f["actions/runs/123"]["conclusion"] = "failure";
        var jobs = f["actions/runs/123/attempts/1/jobs?per_page=100"];
        if (doubt == "pagination") jobs["total_count"] = 101;
        if (doubt == "missing-leg") jobs["jobs"]!.AsArray().RemoveAt(3);
        if (doubt == "missing-proof") jobs["jobs"]![3]!["steps"]![0]!["conclusion"] = "skipped";
        Assert.ThrowsAny<Exception>(() => Collect(f, doubt == "workflow-change"));
    }

    [Theory]
    [InlineData("valid", true)]
    [InlineData("draft-run", true)]
    [InlineData("bad-signature", false)]
    [InlineData("changed-record", false)]
    [InlineData("different-tree", false)]
    [InlineData("expired", false)]
    [InlineData("off", false)]
    [InlineData("enforce", false)]
    [InlineData("kill-switch", false)]
    public void The_main_adapter_authenticates_after_run_PR_associations_disappear_but_can_only_shadow(string fault, bool eligible)
    {
        var facts = Facts();
        var main = new string('c', 40);
        facts[$"commits/{main}/pulls?per_page=100"] = JsonNode.Parse(
            """[{"number":42,"merged_at":"2026-12-09T08:30:00Z","merge_commit_sha":"MAIN","head":{"sha":"HEAD"}}]""".Replace("MAIN", main).Replace("HEAD", Head))!;
        facts[$"actions/workflows/ci.yml/runs?event=pull_request&head_sha={Head}&per_page=100"] =
            JsonNode.Parse(fault == "draft-run" ? """{"total_count":2,"workflow_runs":[{"id":122},{"id":123}]}"""
                : """{"total_count":1,"workflow_runs":[{"id":123}]}""")!;
        facts["actions/artifacts?name=pr-result-123&per_page=100"] =
            JsonNode.Parse("""{"total_count":1,"artifacts":[{"expired":false,"workflow_run":{"id":456}}]}""")!;
        facts["actions/runs/456"] = JsonNode.Parse(
            $$"""{"path":".github/workflows/pr-result-attest.yml","head_sha":"{{main}}","event":"workflow_run","head_branch":"main","status":"completed","conclusion":"success","run_attempt":1}""")!;
        var clock = DateTimeOffset.UtcNow.AddMinutes(fault == "expired" ? -1500 : -5).ToString("O");
        facts["actions/runs/123"]["updated_at"] = clock;
        var signed = Collect(facts);
        facts["actions/runs/123"]["pull_requests"] = new JsonArray();
        if (fault == "changed-record") signed = signed with { AttestationVerified = true };
        var settings = new Dictionary<string, string>
        {
            ["GITHUB_REPOSITORY"] = Repo,
            ["GITHUB_EVENT_NAME"] = "push",
            ["GITHUB_REF"] = "refs/heads/main",
            ["GITHUB_SHA"] = main,
            ["AB_CI_RESULT_REUSE"] = fault is "off" or "enforce" ? fault : "shadow",
            ["AB_CI_RESULT_REUSE_KILL_SWITCH"] = fault == "kill-switch" ? "" : "clear"
        };
        using var output = new StringWriter();
        var verified = false;
        var code = PrResultCi.Run(["--ci-shadow"], output, (tool, args) =>
        {
            if (tool == "gh" && args[0] == "api")
                return facts[args[1].Replace($"repos/{Repo}/", "", StringComparison.Ordinal)].ToJsonString();
            if (tool == "gh" && args[0] == "run") File.WriteAllText(Path.Combine(args[^1], "result.json"), JsonSerializer.Serialize(signed));
            if (tool == "gh" && args[0] == "attestation")
            {
                Assert.Contains("--deny-self-hosted-runners", args);
                Assert.Contains("--signer-digest", args);
                Assert.Contains("--source-ref", args);
                if (fault == "bad-signature") throw new InvalidDataException("bad signature");
                verified = true;
            }
            if (tool == "git" && args[0] == "rev-parse")
                return args[1] == "HEAD" ? main : args[1] == "HEAD^{tree}" && fault == "different-tree" ? main : Tree;
            if (tool == "git" && args[0] == "ls-tree") return PolicyTree(Head);
            return "";
        }, name => settings.GetValueOrDefault(name));
        Assert.Equal(0, code);
        var result = JsonNode.Parse(output.ToString())!;
        Assert.Equal("full-run", (result["Decision"] ?? result)["Result"]!.GetValue<string>());
        Assert.Equal(eligible, (result["Decision"]?["WouldReuse"]?.GetValue<bool>()).GetValueOrDefault());
        if (eligible) Assert.True(verified);
    }
    [Fact]
    public void Normal_platform_skips_are_not_flakes_but_original_failures_remain_disqualifying()
    {
        ProductTrxCase passed = new("A", Outcome: "Passed"), skipped = new("A", Outcome: "NotExecuted"), failed = new("A", Outcome: "Failed");
        Assert.True(PrResultCi.FirstPass([passed, skipped]));
        Assert.False(PrResultCi.FirstPass([passed, skipped, failed]));
        Assert.False(PrResultCi.FirstPass([skipped]));
        Assert.False(PrResultCi.FirstPass([]));
    }
    [Fact]
    public void Signing_uses_only_protected_code_and_the_optional_proof_cannot_mask_a_failure()
    {
        YamlMappingNode Workflow(string name)
        {
            var yaml = new YamlStream();
            using var reader = File.OpenText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", name));
            yaml.Load(reader);
            return (YamlMappingNode)yaml.Documents[0].RootNode;
        }
        var attest = Workflow("pr-result-attest.yml");
        Assert.True(((YamlMappingNode)attest["on"]).Children.ContainsKey("workflow_run"));
        Assert.Contains(Catalog.Load(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "catalog.yml")).Suites,
            s => s.Where is { } where && Completeness.ParseWhere(where).Any(w => w.File == "pr-result-attest.yml" && w.Jobs.Contains("attest-result")));
        var steps = (YamlSequenceNode)((YamlMappingNode)((YamlMappingNode)attest["jobs"])["attest-result"])["steps"];
        Assert.Equal("${{ github.workflow_sha }}", ((YamlMappingNode)((YamlMappingNode)steps[0])["with"])["ref"].ToString());
        var jobs = (YamlMappingNode)Workflow("ci.yml")["jobs"];
        var shadow = ((YamlSequenceNode)((YamlMappingNode)jobs["plan"])["steps"]).Children.Cast<YamlMappingNode>()
            .Single(s => s.Children.TryGetValue("name", out var n) && n.ToString() == "Shadow PR-result reuse (never skips tests)");
        Assert.Equal("1", shadow["timeout-minutes"].ToString());
        Assert.Equal("true", shadow["continue-on-error"].ToString());
        var product = (YamlMappingNode)jobs["product"];
        var proof = ((YamlSequenceNode)product["steps"]).Children.Cast<YamlMappingNode>()
            .Single(s => s.Children.TryGetValue("name", out var n) && n.ToString() == "Prove reusable head tests");
        Assert.Equal("steps.reuse-proof.outcome == 'success'", proof["if"].ToString());
        Assert.False(proof.Children.ContainsKey("continue-on-error"));
    }
}
