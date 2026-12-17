using System.Text.Json.Nodes;
using AgentBridge.Quality;

namespace AgentBridge.Quality.Tests;

public sealed class ArmCheckTests : IDisposable
{
    const string Head = "1111111111111111111111111111111111111111";
    static readonly string Root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
    readonly string directory = Directory.CreateTempSubdirectory("arm-check-").FullName;

    public void Dispose() => Directory.Delete(directory, recursive: true);

    // The main generation merge-rule last judged against (its merge-rule-generation checkpoint), and the success tagged with it.
    const string Generation = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    (int Exit, string Output) Run(Action<JsonNode> change, Action<JsonNode>? checkpoint = null)
    {
        using var output = new StringWriter();
        return (Program.Run(["arm-check", "--pr-json", Write(change, checkpoint), "--repo", Root], output), output.ToString());
    }

    string Write(Action<JsonNode> change, Action<JsonNode>? checkpoint = null, string name = "pr.json")
    {
        var pr = JsonNode.Parse(File.ReadAllText(Path.Combine(Root, "tests", "AgentBridge.Quality.Tests", "Fixtures", "arm-check-clear.json")))!;
        Status(pr, "merge-rule")["targetUrl"] = "https://run/1?generation=" + Generation[..16];
        change(pr);
        var main = new JsonObject
        {
            ["target"] = new JsonObject
            {
                ["oid"] = new string('9', 40),
                ["status"] = new JsonObject { ["context"] = new JsonObject
                {
                    ["state"] = "SUCCESS", ["description"] = Generation, ["creator"] = new JsonObject { ["login"] = "agent-bridge-merge-rule" },
                } },
            },
        };
        checkpoint?.Invoke(main);
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, new JsonObject { ["data"] = new JsonObject { ["repository"] = new JsonObject { ["pullRequest"] = pr, ["main"] = main } } }.ToJsonString());
        return path;
    }

    static JsonNode Status(JsonNode pr, string context) =>
        pr["commits"]!["nodes"]![0]!["commit"]!["status"]!["contexts"]!.AsArray().First(s => (string?)s!["context"] == context)!;

    static void SetFile(JsonNode pr, string path, int additions, int deletions = 0, string change = "MODIFIED", string? previous = null) =>
        pr["files"]!["nodes"]![0] = new JsonObject { ["path"] = path, ["additions"] = additions, ["deletions"] = deletions, ["changeType"] = change, ["previousPath"] = previous };

    static void No(string reason, (int Exit, string Output) result)
    {
        Assert.Equal(1, result.Exit);
        Assert.Contains($"arm: no reason={reason}", result.Output, StringComparison.Ordinal);
    }

    // Every guard passed: the verdict arms and names the exact head (guard 6).
    static void Clear((int Exit, string Output) result)
    {
        Assert.Equal(0, result.Exit);
        Assert.EndsWith($"arm: yes head={Head}", result.Output.Trim(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_clear_pull_request_passes_every_guard_naming_its_exact_head() => Clear(Run(_ => { }));

    [Theory]
    [InlineData("state", "not-open")]
    [InlineData("draft", "draft")]
    [InlineData("fork", "fork")]
    [InlineData("base", "base")]
    [InlineData("merge-rule-red", "merge-rule")]
    [InlineData("merge-rule-poster", "merge-rule")]
    [InlineData("quality-gate-red", "required-check")]
    [InlineData("quality-gate-missing", "required-check")]
    [InlineData("head-moved", "merge-rule")]
    [InlineData("quality-gate-other-app", "required-check")]
    [InlineData("quality-gate-classic-status", "required-check")]
    public void Guard0_only_an_open_ready_same_repo_main_PR_with_green_required_statuses_on_the_head_arms(string change, string reason) =>
        No(reason, Run(pr =>
        {
            var suite = pr["commits"]!["nodes"]![0]!["commit"]!["checkSuites"]!["nodes"]![0]!;
            switch (change)
            {
                case "state": pr["state"] = "CLOSED"; break;
                case "draft": pr["isDraft"] = true; break;
                case "fork": pr["isCrossRepository"] = true; break;
                case "base": pr["baseRefName"] = "release"; break;
                case "merge-rule-red": Status(pr, "merge-rule")["state"] = "FAILURE"; break;
                case "merge-rule-poster": Status(pr, "merge-rule")["creator"]!["login"] = "danswett"; break;
                case "quality-gate-red": suite["checkRuns"]!["nodes"]![0]!["conclusion"] = "FAILURE"; break;
                case "quality-gate-missing": suite["checkRuns"]!["nodes"]![0]!["name"] = "other"; break;
                case "head-moved": pr["headRefOid"] = new string('2', 40); break;
                case "quality-gate-other-app": suite["app"]!["databaseId"] = 999; break;
                default:
                    suite["checkRuns"]!["nodes"]![0]!["name"] = "other";
                    Status(pr, "merge-rule").Parent!.AsArray().Add(JsonNode.Parse(
                        """{"context":"quality-gate","state":"SUCCESS","description":"","createdAt":"2026-12-11T10:00:00Z","creator":{"login":"danswett"}}"""));
                    break;
            }
        }));

    // Barrier slice 3: a merge-rule success arms only when tagged with main's current generation; anything else refuses,
    // and auto-arm disarms on a refusal.
    [Theory]
    [InlineData("pending-checkpoint", 0)]
    [InlineData("stale-tag", 1)]
    [InlineData("untagged", 1)]
    [InlineData("no-checkpoint", 1)]
    [InlineData("foreign-checkpoint", 1)]
    [InlineData("failed-checkpoint", 1)]
    [InlineData("malformed-checkpoint", 1)]
    public void Merge_rule_arms_only_on_a_success_tagged_with_mains_current_generation(string change, int exit)
    {
        var result = Run(pr =>
        {
            if (change == "stale-tag") Status(pr, "merge-rule")["targetUrl"] = "https://run/1?generation=fedcba9876543210";
            if (change == "untagged") Status(pr, "merge-rule")["targetUrl"] = "https://run/1";
        }, main =>
        {
            var checkpoint = main["target"]!["status"]!["context"]!;
            switch (change)
            {
                case "pending-checkpoint": checkpoint["state"] = "PENDING"; break;
                case "no-checkpoint": main["target"]!["status"] = null; break;
                case "foreign-checkpoint": checkpoint["creator"]!["login"] = "danswett"; break;
                case "failed-checkpoint": checkpoint["state"] = "FAILURE"; break;
                case "malformed-checkpoint": checkpoint["description"] = "not a generation"; break;
            }
        });
        if (exit == 1) No("merge-rule", result);
        else Clear(result);
    }

    // Dec 15: a newer duplicate run, cancelled, never hides the older run's green required check; a newer one that failed does.
    [Theory]
    [InlineData("CANCELLED", 0)]
    [InlineData("FAILURE", 1)]
    public void A_newer_cancelled_required_check_never_hides_the_older_green_one(string newer, int exit)
    {
        var result = Run(pr =>
        {
            var suites = pr["commits"]!["nodes"]![0]!["commit"]!["checkSuites"]!;
            suites["totalCount"] = 2;
            suites["nodes"]!.AsArray().Add(JsonNode.Parse("""{"app":{"slug":"github-actions","databaseId":15368},"workflowRun":{"databaseId":10,"event":"pull_request","workflow":{"name":"CI"}},"status":"COMPLETED","conclusion":"NEWER","checkRuns":{"totalCount":1,"nodes":[{"databaseId":91,"name":"quality-gate","status":"COMPLETED","conclusion":"NEWER"}]}}""".Replace("NEWER", newer, StringComparison.Ordinal)));
        });
        if (exit == 1) No("required-check", result);
        else Clear(result);
    }

    // Within one run its latest attempt counts, as merge-rule reads it: a cancelled retry of a green job never arms, even
    // with an earlier merge-rule success still on the head.
    [Fact]
    public void A_cancelled_retry_within_the_run_never_falls_back_to_the_earlier_green_attempt() =>
        No("required-check", Run(pr =>
        {
            var suite = pr["commits"]!["nodes"]![0]!["commit"]!["checkSuites"]!["nodes"]![0]!;
            suite["conclusion"] = "CANCELLED";
            suite["checkRuns"] = JsonNode.Parse("""{"totalCount":2,"nodes":[{"databaseId":90,"name":"quality-gate","status":"COMPLETED","conclusion":"SUCCESS"},{"databaseId":92,"name":"quality-gate","status":"COMPLETED","conclusion":"CANCELLED"}]}""");
        }));

    [Fact]
    public void Guard1_a_closing_reference_arms_only_with_the_last_slice_label()
    {
        No("closes-issue", Run(pr => pr["closingIssuesReferences"] = JsonNode.Parse("""{"totalCount":1,"nodes":[{"number":5}]}""")));
        Clear(Run(pr =>
        {
            pr["closingIssuesReferences"] = JsonNode.Parse("""{"totalCount":1,"nodes":[{"number":5}]}""");
            pr["labels"] = JsonNode.Parse("""{"totalCount":1,"nodes":[{"name":"last-slice"}]}""");
        }));
    }

    [Theory]
    [InlineData("independent-review", "SUCCESS", "gpt-6.1-sol FULL NOT CLEAN")]
    [InlineData("independent-review", "SUCCESS", "gpt-6.1-sol CLEAN FULL exact head; NOT CLEAN after all")]
    [InlineData("independent-review", "SUCCESS", "gpt-6.1-sol CLEAN FULL exact head (verdict file); not clean")]
    [InlineData("independent-review", "SUCCESS", "gpt-6.1-sol CLEAN FULL exact head (verdict file); Not Clean")]
    [InlineData("independent-review-2", "SUCCESS", "claude-sonnet-5.5 CLEAN FULL exact head (verdict file); nOt CleAN")]
    [InlineData("independent-review-2", "SUCCESS", "claude-sonnet-5.5 CLEAN FULL exact head (verdict file); OPUS also read")]
    [InlineData("independent-review", "SUCCESS", "gpt-6.1-sol reviewed the exact head (verdict file)")]
    [InlineData("independent-review", "SUCCESS", "")]
    [InlineData("independent-review", "SUCCESS", "claude-sonnet-5.5 CLEAN FULL exact head (verdict file)")]
    [InlineData("independent-review-2", "SUCCESS", "gpt-6.1-sol CLEAN FULL exact head (verdict file)")]
    [InlineData("independent-review-2", "SUCCESS", "sonnet-5 CLEAN FULL exact head (verdict file)")]
    [InlineData("independent-review-2", "SUCCESS", "claude-opus-5.5 CLEAN FULL exact head (verdict file)")]
    [InlineData("independent-review-2", "FAILURE", "claude-sonnet-5.5 CLEAN FULL exact head (verdict file)")]
    public void Guard2_any_receipt_present_must_match_its_contexts_clean_format_positively(string context, string state, string description) =>
        No("receipt-not-clean", Run(pr =>
        {
            Status(pr, context)["state"] = state;
            Status(pr, context)["description"] = description;
        }));

    [Theory]
    [InlineData("independent-review")]
    [InlineData("independent-review-2")]
    public void Guard2_an_untrusted_newest_receipt_status_that_could_mask_a_failed_one_refuses(string context) =>
        No("incomplete", Run(pr => Status(pr, context)["creator"]!["login"] = "someone-else"));

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public void Guard2_an_unresolved_P1_review_thread_refuses(bool resolved, int exit)
    {
        var result = Run(pr => pr["reviewThreads"] = JsonNode.Parse(
            """{"totalCount":1,"nodes":[{"isResolved":RESOLVED,"comments":{"nodes":[{"body":"P1: the head moves"}]}}]}""".Replace("RESOLVED", resolved ? "true" : "false", StringComparison.Ordinal)));
        if (exit == 1) No("p1-thread", result);
        else Clear(result);
    }

    [Theory]
    [InlineData("ADDED", 10, 0, 1)]
    [InlineData("MODIFIED", 3, 5, 1)]
    [InlineData("MODIFIED", 0, 40, 0)]
    [InlineData("RENAMED", 0, 0, 1, "tools/Fleet/Thing.txt")]
    [InlineData("RENAMED", 0, 0, 0, "tools/Fleet/Old.ps1")]
    public void Guard3_a_new_ps1_file_or_added_ps1_lines_refuse_but_deletion_only_edits_arm(string change, int additions, int deletions, int exit, string? previous = null)
    {
        var result = Run(pr => SetFile(pr, "tools/Fleet/Thing.PS1", additions, deletions, change, previous));
        if (exit == 1) No("ps1", result);
        else Clear(result);
    }

    [Theory]
    [InlineData("src/AgentBridge.Fleet/Launch.cs", null, 460, 0, false)]
    [InlineData("src/AgentBridge.Fleet/Launch.cs", null, 461, 1, false)]
    [InlineData("src/AgentBridge.Fleet/Launch.cs", "agent-bridge-receipts", 600, 0, false)]
    [InlineData("src/AgentBridge.Fleet/Launch.cs", "agent-bridge-receipts", 601, 1, false)]
    [InlineData("src/AgentBridge.Fleet/Launch.cs", "", 600, 1, false)]
    [InlineData("src/AgentBridge.Fleet/Launch.cs", "someone-else", 600, 1, false)]
    [InlineData("AGENTS.md", null, 400, 0, false)]
    [InlineData("AGENTS.md", null, 401, 0, true)]
    [InlineData("AGENTS.md", null, 461, 1, false)]
    [InlineData("AGENTS.md", "danswett", 520, 0, true)]
    [InlineData("AGENTS.md", "danswett", 521, 1, false)]
    [InlineData("AGENTS.md", "danswett", 600, 1, false)]
    public void Guard4_size_new_460_fix_round_after_an_earlier_heads_receipt_600_capped_by_merge_rule_hard_sensitive_warns_over_400(string path, string? earlier, int whole, int exit, bool warns)
    {
        var result = Run(pr =>
        {
            SetFile(pr, path, whole - 7, 7);
            pr["commits"]!["totalCount"] = 2;
            if (earlier is not null)
                pr["history"] = JsonNode.Parse("""{"totalCount":2,"nodes":[{"commit":{"oid":"OLD","status":{"contexts":[RECEIPT]}}},{"commit":{"oid":"HEAD","status":null}}]}"""
                    .Replace("OLD", new string('3', 40)).Replace("HEAD", Head).Replace("RECEIPT", earlier.Length == 0 ? ""
                        : """{"context":"independent-review","state":"SUCCESS","creator":{"login":"WHO"}}""".Replace("WHO", earlier)));
        });
        Assert.Equal(warns, result.Output.Contains("warning: sensitive", StringComparison.Ordinal));
        if (exit == 1) No("size", result);
        else Clear(result);
    }

    [Theory]
    [InlineData("hold")]
    [InlineData("DO-NOT-MERGE")]
    public void Guard5_a_hold_label_from_merge_rule_refuses(string label) =>
        No("hold", Run(pr => pr["labels"] = JsonNode.Parse($$"""{"totalCount":1,"nodes":[{"name":"{{label}}"}]}""")));

    [Fact]
    public void Guard7_the_observed_clean_gpt_and_claude_sonnet_receipts_arm_a_sensitive_change() =>
        Clear(Run(pr => SetFile(pr, "AGENTS.md", 10)));

    [Theory]
    [InlineData("claude-opus-5.5 CLEAN FULL exact head (verdict file)")]
    [InlineData("sonnet-5 CLEAN FULL exact head (verdict file)")]
    [InlineData("gpt-6.2-sol CLEAN FULL exact head (verdict file)")]
    [InlineData(null)]
    [InlineData("gemini-4-neon CLEAN FULL exact head (verdict file)", "title")]
    [InlineData("gemini-4-neon CLEAN FULL exact head (verdict file)", "label")]
    [InlineData("gemini-4-neon CLEAN FULL exact head (verdict file)", "rename")]
    public void Guard7_sensitive_or_security_marked_changes_need_both_contexts_clean_gpt_then_claude_sonnet(string? second, string sensitive = "path") =>
        No("families", Run(pr =>
        {
            if (sensitive == "path") SetFile(pr, "AGENTS.md", 10);
            if (sensitive == "title") pr["title"] = "security: tighten the relay";
            if (sensitive == "label") pr["labels"] = JsonNode.Parse("""{"totalCount":1,"nodes":[{"name":"Security"}]}""");
            if (sensitive == "rename") SetFile(pr, "docs/agents-old.md", 0, 0, "RENAMED", "AGENTS.md");
            if (second is null) Status(pr, "independent-review-2").Parent!.AsArray().Remove(Status(pr, "independent-review-2"));
            else Status(pr, "independent-review-2")["description"] = second;
        }));

    [Theory]
    [InlineData("independent-review-2: claude-sonnet-", "independent-review-2: gpt-")]
    [InlineData("independent-review-2: claude-sonnet-", "independent-review-2: claude-opus-")]
    [InlineData("independent-review-2: claude-sonnet-", "independent-review-3: claude-sonnet-")]
    [InlineData("independent-review: gpt-", "independent-review: ' '")]
    [InlineData("independent-review-2: claude-sonnet-", "independent-review-2: sonnet-")]
    [InlineData("independent-review: gpt-", "independent-review: gpt-6.1-")]
    [InlineData("independent-review-2: claude-sonnet-", "independent-review-2: claude-sonnet-5.5-")]
    public void Receipt_prefixes_can_only_restate_gpt_and_claude_sonnet_for_their_contexts(string from, string to) =>
        Assert.Throws<FormatException>(() => MergeRuleConfig.Parse(
            File.ReadAllText(Path.Combine(Root, "quality", "merge-rule.yml")).Replace(from, to, StringComparison.Ordinal)));

    [Theory]
    [InlineData("files")]
    [InlineData("closingIssuesReferences")]
    [InlineData("isCrossRepository")]
    [InlineData("reviewThreads")]
    public void Missing_data_fails_closed(string field) =>
        No("incomplete", Run(pr => pr.AsObject().Remove(field)));

    [Theory]
    [InlineData("files")]
    [InlineData("labels")]
    [InlineData("reviewThreads")]
    [InlineData("closingIssuesReferences")]
    [InlineData("checkSuites")]
    [InlineData("checkRuns")]
    [InlineData("first-comment")]
    [InlineData("rename-previous")]
    [InlineData("history")]
    [InlineData("title-missing")]
    [InlineData("title-null")]
    public void Completeness_a_collection_without_its_full_totalCount_or_a_thread_without_its_first_comment_refuses(string what) =>
        No("incomplete", Run(pr =>
        {
            var suites = pr["commits"]!["nodes"]![0]!["commit"]!["checkSuites"]!;
            switch (what)
            {
                case "checkSuites": suites.AsObject().Remove("totalCount"); break;
                case "checkRuns": suites["nodes"]![0]!["checkRuns"]!["totalCount"] = 2; break;
                case "first-comment": pr["reviewThreads"] = JsonNode.Parse("""{"totalCount":1,"nodes":[{"isResolved":false,"comments":{"totalCount":1,"nodes":[]}}]}"""); break;
                case "rename-previous": SetFile(pr, "src/AgentBridge.Fleet/Moved.cs", 0, 0, "RENAMED"); break;
                case "history": pr["history"] = JsonNode.Parse("""{"totalCount":2,"nodes":[]}"""); break;
                case "title-missing": pr.AsObject().Remove("title"); break;
                case "title-null": pr["title"] = null; break;
                default: pr[what]!.AsObject().Remove("totalCount"); break;
            }
        }));

    // Merge queue slice 3: a stack (#7001 on main, #7002 on lane/a) is yes, naming its top's head, only when every open
    // member passes on the stack's head and base and only the top closes an issue; a member left out refuses.
    [Theory]
    [InlineData("clear", "")]
    [InlineData("lower-draft", "stack #7001 draft")]
    [InlineData("lower-closes", "stack #7001 closes-issue")]
    [InlineData("top-on-main", "stack #7002 base main is not lane/a")]
    [InlineData("top-moved", "stack #7002 head-moved")]
    [InlineData("member-missing", "stack the snapshots are not exactly the open members")]
    [InlineData("merged-lower", "")]
    public void A_stack_arms_only_its_top_and_only_when_every_open_member_below_passes(string change, string reason)
    {
        var lower = Write(pr => { if (change == "lower-draft") pr["isDraft"] = true;
            if (change == "lower-closes") pr["closingIssuesReferences"] = JsonNode.Parse("""{"totalCount":1,"nodes":[{"number":9}]}"""); }, name: "lower.json");
        var top = Write(pr => { pr["number"] = 7002; pr["baseRefName"] = change == "top-on-main" ? "main" : "lane/a"; }, name: "top.json");
        var members = new JsonArray(
            new JsonObject { ["number"] = 7000, ["state"] = change == "merged-lower" ? "closed" : "open", ["head"] = new JsonObject { ["ref"] = "lane/0", ["sha"] = Head } },
            new JsonObject { ["number"] = 7001, ["state"] = "open", ["head"] = new JsonObject { ["ref"] = "lane/a", ["sha"] = Head } },
            new JsonObject { ["number"] = 7002, ["state"] = "open", ["head"] = new JsonObject { ["ref"] = "lane/b", ["sha"] = change == "top-moved" ? new string('3', 40) : Head } });
        if (change != "merged-lower") members.RemoveAt(0);
        var stack = Path.Combine(directory, "stack.json");
        File.WriteAllText(stack, new JsonArray(new JsonObject { ["number"] = 1, ["base"] = new JsonObject { ["ref"] = "main" }, ["pull_requests"] = members }).ToJsonString());
        using var output = new StringWriter();
        var exit = Program.Run(change == "member-missing" ? ["arm-check", "--stack-json", stack, "--pr-json", top, "--repo", Root]
            : ["arm-check", "--stack-json", stack, "--pr-json", lower, "--pr-json", top, "--repo", Root], output);
        if (reason.Length == 0) Clear((exit, output.ToString()));
        else No(reason, (exit, output.ToString()));
    }

    [Fact]
    public void Missing_options_are_a_usage_error()
    {
        using var output = new StringWriter();
        Assert.Equal(2, Program.Run(["arm-check", "--repo", Root], output));
        Assert.Equal(2, Program.Run(["arm-check", "--pr-json", "a", "--pr-json", "b", "--repo", Root], output));
    }
}
