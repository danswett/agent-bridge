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

    (int Exit, string Output) Run(Action<JsonNode> change, Action<JsonNode>? checkpoint = null, string? freshnessRule = null, string? maxAgeHours = null)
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
        var path = Path.Combine(directory, "pr.json");
        File.WriteAllText(path, new JsonObject { ["data"] = new JsonObject { ["repository"] = new JsonObject { ["pullRequest"] = pr, ["main"] = main } } }.ToJsonString());
        using var output = new StringWriter();
        string? Variable(string name) => name switch { "FRESHNESS_RULE" => freshnessRule, "FRESHNESS_MAX_AGE_HOURS" => maxAgeHours, _ => null };
        return (ArmCheckCommand.Run(["--pr-json", path, "--repo", Root], output, Variable), output.ToString());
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

    // Freshness shadow (#8304 D3): the CI run's age is logged beside the answer and never changes it, however old or unreadable.
    [Theory]
    [InlineData(2.0, "hours=2.0 commits_behind=unreadable would_refuse=no (over 24h)")]
    [InlineData(30.0, "hours=30.0 commits_behind=unreadable would_refuse=yes (over 24h)")]
    [InlineData(null, "arm=yes run=9 unreadable")]
    public void The_freshness_shadow_logs_the_CI_runs_age_and_never_changes_the_answer(double? hoursAgo, string expected)
    {
        var result = Run(pr =>
        {
            if (hoursAgo is { } h)
                pr["commits"]!["nodes"]![0]!["commit"]!["checkSuites"]!["nodes"]![0]!["workflowRun"]!["createdAt"] = DateTimeOffset.UtcNow.AddHours(-h).ToString("o");
        }, freshnessRule: "shadow");
        Clear(result);
        Assert.Matches($@"freshness \(shadow\): pr=\d+ head=[0-9a-f]{{40}} arm=yes run=9 {(hoursAgo is null ? "unreadable" : "tested_at=")}", result.Output);
        Assert.Contains(expected, result.Output, StringComparison.Ordinal);
    }

    // Freshness enforced (FRESHNESS_RULE=on; owner, Dec 17: #6141 and #6602 merged on CI a week old and broke main). A tested base
    // older than the bound refuses, an unreadable age refuses (fail closed), and staleness alone prints the one line a refresh acts on.
    static void Tested(JsonNode pr, double hoursAgo) =>
        pr["commits"]!["nodes"]![0]!["commit"]!["checkSuites"]!["nodes"]![0]!["workflowRun"]!["createdAt"] = DateTimeOffset.UtcNow.AddHours(-hoursAgo).ToString("o");

    [Theory]
    [InlineData(2.0, null, null)]
    [InlineData(29.5, "48", null)]
    [InlineData(29.5, null, "success")]
    [InlineData(29.5, null, "Stale: tested base 30.0 h old (max 24 h)")]
    [InlineData(200.0, null, "Stale: tested base 192.0 h old (max 24 h)")]
    public void Enforced_freshness_refuses_a_stale_base_and_staleness_alone_prints_only_the_stale_line(double hoursAgo, string? maxAge, string? verdict)
    {
        var result = Run(pr =>
        {
            Tested(pr, hoursAgo);
            if (verdict is not (null or "success")) { Status(pr, "merge-rule")["state"] = "FAILURE"; Status(pr, "merge-rule")["description"] = verdict; }
        }, freshnessRule: "on", maxAgeHours: maxAge);
        if (verdict is null) { Clear(result); return; }
        Assert.Equal(1, result.Exit);
        Assert.Matches($@"\Aarm: no reason=stale head={Head} base=unknown age-hours={Math.Floor(hoursAgo)}\.\d run=9\z",
            Assert.Single(result.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), l => l.StartsWith("arm:", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("failure", "Draft: mark it ready for review; stale: tested base 30.0 h old (max 24 h)", false, "merge-rule merge-rule is not success")]
    [InlineData("failure", "Stale: tested base 30.0 h old (max 24 h); main's alert", false, "merge-rule merge-rule is not success")]
    [InlineData("success", "fine", true, "hold label 'hold'")]
    public void Staleness_beside_another_refusal_keeps_the_ordinary_lines(string state, string description, bool hold, string other)
    {
        var result = Run(pr =>
        {
            Tested(pr, 29.5);
            Status(pr, "merge-rule")["state"] = state.ToUpperInvariant();
            Status(pr, "merge-rule")["description"] = description;
            if (hold) pr["labels"] = new JsonObject { ["totalCount"] = 1, ["nodes"] = new JsonArray(new JsonObject { ["name"] = "hold" }) };
        }, freshnessRule: "on");
        No(other, result);
        No("freshness stale: tested base 30.0 h old (max 24 h)", result);
        Assert.DoesNotContain("reason=stale", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unreadable_tested_age_refuses_and_is_never_the_stale_only_line()
    {
        var result = Run(_ => { }, freshnessRule: "on");
        No("freshness stale: tested base age unreadable", result);
        Assert.DoesNotContain("reason=stale", result.Output, StringComparison.Ordinal);
        Clear(Run(_ => { }, freshnessRule: "shadow"));
        // A snapshot the reader can't parse refuses as unreadable too, beside the incomplete refusal.
        No("freshness stale: tested base age unreadable", Run(pr => pr.AsObject().Remove("labels"), freshnessRule: "on"));
    }

    // A stack layer (not into main) isn't judged by freshness: it keeps its own refusal and gains none.
    [Fact]
    public void A_pull_request_into_another_branch_is_not_judged_by_freshness()
    {
        var result = Run(pr => { Tested(pr, 29.5); pr["baseRefName"] = "feature"; }, freshnessRule: "on");
        No("base feature is not main", result);
        Assert.DoesNotContain("stale", result.Output, StringComparison.Ordinal);
    }

    // base= is the newest commit of main at or before the run's creation, when the snapshot's history of main reaches that far.
    [Theory]
    [InlineData(true, "base=bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")]
    [InlineData(false, "base=unknown")]
    public void The_stale_line_names_the_tested_base_when_mains_history_reaches_it(bool reaches, string expected)
    {
        JsonObject Commit(char c, double hoursAgo) => new() { ["oid"] = new string(c, 40), ["committedDate"] = DateTimeOffset.UtcNow.AddHours(-hoursAgo).ToString("o") };
        var result = Run(pr => Tested(pr, 30), main => main["target"]!["history"] = new JsonObject
            { ["nodes"] = reaches ? new JsonArray(Commit('a', 1), Commit('b', 31), Commit('c', 40)) : new JsonArray(Commit('a', 1), Commit('d', 29)) }, freshnessRule: "on");
        Assert.Equal(1, result.Exit);
        Assert.Contains($"arm: no reason=stale head={Head} {expected} age-hours=30.0 run=9", result.Output, StringComparison.Ordinal);
    }
    // FRESHNESS_RULE is off by default: absent, "off" or unknown logs nothing ("on" enforces, below).
    // FRESHNESS_MAX_AGE_HOURS must be finite and positive, else 24.
    [Theory]
    [InlineData(null, null, null)]
    [InlineData("off", null, null)]
    [InlineData("yes", null, null)]
    [InlineData("shadow", "Infinity", "would_refuse=yes (over 24h)")]
    [InlineData("shadow", "1e999", "would_refuse=yes (over 24h)")]
    [InlineData("shadow", "48", "would_refuse=no (over 48h)")]
    public void The_freshness_shadow_logs_only_when_its_switch_says_so_with_a_finite_bound(string? rule, string? maxAge, string? expected)
    {
        var result = Run(pr => pr["commits"]!["nodes"]![0]!["commit"]!["checkSuites"]!["nodes"]![0]!["workflowRun"]!["createdAt"] = DateTimeOffset.UtcNow.AddHours(-30).ToString("o"),
            freshnessRule: rule, maxAgeHours: maxAge);
        Clear(result);
        if (expected is null)
            Assert.DoesNotContain("freshness", result.Output, StringComparison.Ordinal);
        else
            Assert.Contains(expected, result.Output, StringComparison.Ordinal);
    }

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
    [InlineData("independent-review", "SUCCESS", "gpt-6.1-sol reviewed the exact head (verdict file)")]
    [InlineData("independent-review", "SUCCESS", "")]
    [InlineData("independent-review", "SUCCESS", "claude-sonnet-5.5 CLEAN FULL exact head (verdict file)")]
    [InlineData("independent-review-2", "SUCCESS", "gpt-6.1-sol CLEAN FULL exact head (verdict file)")]
    [InlineData("independent-review-2", "SUCCESS", "sonnet-5 CLEAN FULL exact head (verdict file)")]
    [InlineData("independent-review-2", "SUCCESS", "claude-haiku-4.5 CLEAN FULL exact head (verdict file)")]
    [InlineData("independent-review-2", "SUCCESS", "claude-sonnet-5.5 CLEAN FULL exact head (verdict file); haiku also read")]
    [InlineData("independent-review-2", "FAILURE", "claude-sonnet-5.5 CLEAN FULL exact head (verdict file)")]
    public void Guard2_any_receipt_present_must_match_its_contexts_clean_format_positively(string context, string state, string description) =>
        No("receipt-not-clean", Run(pr =>
        {
            Status(pr, context)["state"] = state;
            Status(pr, context)["description"] = description;
        }));

    // Real receipt lines (open PRs, Dec 17), with their sha set to this snapshot's head where they named one.
    [Theory]
    [InlineData("independent-review", "gpt-6.1-sol CLEAN FULL exact head HEAD40")]
    [InlineData("independent-review", "gpt-6.1-sol CLEAN FULL @HEAD8")]
    [InlineData("independent-review", "gpt-6.1-sol CLEAN FULL; P3 flag casing nonblocking")]
    [InlineData("independent-review", "gpt-6.1-sol, CLEAN FULL at HEAD40")]
    [InlineData("independent-review-2", "claude-sonnet-5.5: CLEAN FULL, no P1")]
    [InlineData("independent-review-2", "claude-sonnet-5.5: CLEAN FULL exact head HEAD8")]
    [InlineData("independent-review-2", "claude-sonnet-5.5: CLEAN, FULL, no P1")]
    [InlineData("independent-review-2", "claude-sonnet-5.5 CLEAN FULL exact head (carried from bbbbbbbb)")]
    [InlineData("independent-review-2", "claude-sonnet-5.5 CLEAN FULL exact head (carried from BBBBBBBB)")]
    public void Guard2_a_clean_full_read_arms_in_any_receipt_form_reviewers_post(string context, string description) =>
        Clear(Run(pr => Status(pr, context)["description"] = description
            .Replace("HEAD40", Head, StringComparison.Ordinal).Replace("HEAD8", Head[..8], StringComparison.Ordinal)));

    // A named sha must be the head; a DELTA, carry, remerge or qualified read isn't a FULL read of it.
    [Theory]
    [InlineData("independent-review", "gpt-6.1-sol CLEAN FULL exact head b886e37f384edb51c5f63dec8770bc81aae2d81d")]
    [InlineData("independent-review", "gpt-6.1-sol CLEAN FULL @0483de72")]
    [InlineData("independent-review", "gpt-6.1-sol CLEAN DELTA exact head HEAD40; no introduced P1; carried P2/P3")]
    [InlineData("independent-review", "gpt-6.1-sol CLEAN FULL source; subject-doc coverage UNKNOWN")]
    [InlineData("independent-review", "gpt-6.1-sol CLEAN FULL own-layer; no P1")]
    [InlineData("independent-review", "gpt-6.1-sol: qualified CLEAN FULL a0482130; no P1")]
    [InlineData("independent-review", "gpt-6.1-sol CLEAN FULL permitted own source; short-root normal form")]
    [InlineData("independent-review", "gpt-6.1-sol CLEAN FULL; excluded doc disclosed per owner ruling")]
    [InlineData("independent-review", "gpt-6.1-sol CLEAN: no P1; revocation P2 follow-up")]
    [InlineData("independent-review-2", "claude-sonnet-5.5: CLEAN DELTA, no P1")]
    [InlineData("independent-review-2", "claude-sonnet-5.5 CLEAN FULL DELTA exact head HEAD40")]
    [InlineData("independent-review-2", "claude-sonnet-5.5: CLEAN CARRY, no P1")]
    [InlineData("independent-review-2", "claude-sonnet-5.5 CLEAN REMERGE-DIFF exact head HEAD40")]
    [InlineData("independent-review-2", "claude-sonnet-5.5: FULL CLEAN, no P1")]
    [InlineData("independent-review", "gpt-6.1-sol CLEAN FULL @DEADBEEF")]
    [InlineData("independent-review", "gpt-6.1-sol CLEAN FULL exact head B886e37F384EDB51c5f63dec8770bc81aae2d81d")]
    [InlineData("independent-review-2", "claude-sonnet-5.5 CLEAN FULL at 0483DE72 (carried from bbbbbbbb)")]
    public void Guard2_a_wrong_sha_or_a_partial_read_is_not_clean(string context, string description) =>
        No("receipt-not-clean", Run(pr => Status(pr, context)["description"] = description.Replace("HEAD40", Head, StringComparison.Ordinal)));

    // #9875 (owner A): a CLEAN DELTA read of the head counts on a sensitive change when an earlier commit on this pull request's
    // own commit list has a CLEAN FULL read in the same context. Anything else stays not clean (fail closed).
    const string Earlier = "2222222222222222222222222222222222222222";

    static void History(JsonNode pr, params (string Context, string Description, string Poster)[] earlier)
    {
        var contexts = new JsonArray(earlier.Select(e => (JsonNode)new JsonObject
        {
            ["context"] = e.Context, ["state"] = "SUCCESS", ["description"] = e.Description.Replace("OLD8", Earlier[..8], StringComparison.Ordinal),
            ["creator"] = new JsonObject { ["login"] = e.Poster },
        }).ToArray());
        pr["history"] = new JsonObject
        {
            ["totalCount"] = 2,
            ["nodes"] = new JsonArray(
                new JsonObject { ["commit"] = new JsonObject { ["oid"] = Earlier, ["status"] = new JsonObject { ["contexts"] = contexts } } },
                new JsonObject { ["commit"] = new JsonObject { ["oid"] = Head, ["status"] = null } }),
        };
    }

    const string FullGpt = "gpt-6.1-sol CLEAN FULL @OLD8", FullSonnet = "claude-sonnet-5.5 CLEAN FULL exact head";

    [Theory]
    [InlineData("independent-review", "gpt-6.1-sol CLEAN DELTA exact head HEAD40; no introduced P1")]
    [InlineData("independent-review", "gpt-6.1-sol: CLEAN, DELTA @HEAD8")]
    [InlineData("independent-review-2", "claude-sonnet-5.5 CLEAN DELTA exact head")]
    public void Guard7_a_clean_delta_at_the_head_counts_after_a_clean_full_read_on_an_earlier_commit_of_the_pull_request(string context, string delta) =>
        Clear(Run(pr =>
        {
            SetFile(pr, "AGENTS.md", 10);
            History(pr, ("independent-review", FullGpt, "agent-bridge-receipts"), ("independent-review-2", FullSonnet, "danswett"));
            Status(pr, context)["description"] = delta.Replace("HEAD40", Head, StringComparison.Ordinal).Replace("HEAD8", Head[..8], StringComparison.Ordinal);
        }));

    [Theory]
    [InlineData("no-history", "gpt-6.1-sol CLEAN DELTA exact head")]
    [InlineData("no-full", "gpt-6.1-sol CLEAN DELTA exact head")]
    [InlineData("delta-only", "gpt-6.1-sol CLEAN DELTA exact head")]
    [InlineData("other-sha", "gpt-6.1-sol CLEAN DELTA exact head")]
    [InlineData("other-context", "gpt-6.1-sol CLEAN DELTA exact head")]
    [InlineData("untrusted", "gpt-6.1-sol CLEAN DELTA exact head")]
    [InlineData("failed", "gpt-6.1-sol CLEAN DELTA exact head")]
    [InlineData("full", "gpt-6.1-sol CLEAN DELTA PARTIAL exact head")]
    [InlineData("full", "gpt-6.1-sol CLEAN DELTA CARRY")]
    [InlineData("full", "gpt-6.1-sol CLEAN DELTA @DEADBEEF")]
    [InlineData("full", "gpt-6.1-sol NOT CLEAN DELTA")]
    [InlineData("full", "claude-opus-5.5 CLEAN DELTA exact head")]
    public void Guard7_a_delta_without_a_clean_full_read_on_an_earlier_commit_of_its_own_context_is_not_clean(string earlier, string delta)
    {
        var result = Run(pr =>
        {
            SetFile(pr, "AGENTS.md", 10);
            switch (earlier)
            {
                case "no-full": History(pr); break;
                case "delta-only": History(pr, ("independent-review", "gpt-6.1-sol CLEAN DELTA @OLD8", "danswett")); break;
                // A FULL read naming a sha that isn't its commit: a force-pushed head or another pull request's.
                case "other-sha": History(pr, ("independent-review", "gpt-6.1-sol CLEAN FULL @b886e37f", "danswett")); break;
                // Only the other context has a FULL read: the DELTA's own context never had one.
                case "other-context": History(pr, ("independent-review-2", FullSonnet, "danswett")); break;
                case "untrusted": History(pr, ("independent-review", FullGpt, "someone-else")); break;
                case "failed":
                    History(pr, ("independent-review", FullGpt, "danswett"));
                    pr["history"]!["nodes"]![0]!["commit"]!["status"]!["contexts"]![0]!["state"] = "FAILURE";
                    break;
                case "full": History(pr, ("independent-review", FullGpt, "danswett")); break;
            }
            Status(pr, "independent-review")["description"] = delta;
        });
        No("receipt-not-clean", result);
        No("families", result);
    }

    // A commit between the FULL read (Earlier) and the head, never read unless a test says so.
    const string Middle = "3333333333333333333333333333333333333333";

    // A three-commit history, oldest first: Earlier, Middle, the head; each receipt is a danswett status on its commit.
    static void Chain(JsonNode pr, params (string Oid, string Context, string Description)[] receipts)
    {
        JsonNode? Contexts(string oid) => receipts.Any(r => r.Oid == oid) ? new JsonObject
        {
            ["contexts"] = new JsonArray([.. receipts.Where(r => r.Oid == oid).Select(r => (JsonNode)new JsonObject
            {
                ["context"] = r.Context, ["state"] = "SUCCESS", ["description"] = Shas(r.Description),
                ["creator"] = new JsonObject { ["login"] = "danswett" },
            })]),
        } : null;
        pr["history"] = new JsonObject
        {
            ["totalCount"] = 3,
            ["nodes"] = new JsonArray([.. new[] { Earlier, Middle, Head }.Select(oid =>
                (JsonNode)new JsonObject { ["commit"] = new JsonObject { ["oid"] = oid, ["status"] = Contexts(oid) } })]),
        };
    }

    static string Shas(string text) => text.Replace("OLD8", Earlier[..8], StringComparison.Ordinal)
        .Replace("MID8", Middle[..8], StringComparison.Ordinal).Replace("HEAD8", Head[..8], StringComparison.Ordinal);

    // Fable on #9876: the receipts Quality posts today say "DELTA CLEAN" as often as "CLEAN DELTA", and a delta read names its
    // range OLD..HEAD. A named range's base must be a commit on the list that is itself clean in that context, FULL or DELTA.
    [Theory]
    [InlineData("independent-review", "gpt-6.1-sol DELTA CLEAN; nonblocking recovery P2; held dark", "none")]
    [InlineData("independent-review-2", "claude-sonnet-5.5 CLEAN DELTA OLD8..HEAD8 exact head HEAD8", "none")]
    [InlineData("independent-review", "gpt-6.1-sol CLEAN DELTA MID8..HEAD8", "delta-at-middle")]
    [InlineData("independent-review", "gpt-6.1-sol DELTA CLEAN MID8..HEAD8; no P1", "delta-at-middle")]
    public void Guard7_a_delta_in_either_word_order_or_naming_a_range_from_a_clean_commit_counts(string context, string delta, string middle) =>
        Clear(Run(pr =>
        {
            SetFile(pr, "AGENTS.md", 10);
            var receipts = new List<(string, string, string)> { (Earlier, "independent-review", FullGpt), (Earlier, "independent-review-2", FullSonnet) };
            if (middle == "delta-at-middle")
                receipts.Add((Middle, "independent-review", "gpt-6.1-sol CLEAN DELTA OLD8..MID8"));
            Chain(pr, [.. receipts]);
            Status(pr, context)["description"] = Shas(delta);
        }));

    [Theory]
    // The range starts at a commit no one read: the FULL read on Earlier says nothing about Middle.
    [InlineData("gpt-6.1-sol CLEAN DELTA MID8..HEAD8", "full")]
    [InlineData("gpt-6.1-sol DELTA CLEAN MID8..HEAD8", "full")]
    // The base is clean only in the other context, or its own DELTA has no clean base.
    [InlineData("gpt-6.1-sol CLEAN DELTA MID8..HEAD8", "middle-other-context")]
    [InlineData("gpt-6.1-sol CLEAN DELTA MID8..HEAD8", "middle-delta-unanchored")]
    // A base off the list, a range that doesn't end at the head, two ranges, a qualified or failed word order.
    [InlineData("gpt-6.1-sol CLEAN DELTA deadbeef..HEAD8", "full")]
    [InlineData("gpt-6.1-sol CLEAN DELTA OLD8..deadbeef", "full")]
    [InlineData("gpt-6.1-sol CLEAN DELTA OLD8..MID8 MID8..HEAD8", "full")]
    [InlineData("gpt-6.1-sol DELTA CLEAN PARTIAL", "full")]
    [InlineData("gpt-6.1-sol DELTA NOT CLEAN", "full")]
    // A history that is cut short, or doesn't end at the head, gives no earlier receipts.
    [InlineData("gpt-6.1-sol CLEAN DELTA exact head", "cut-short")]
    [InlineData("gpt-6.1-sol CLEAN DELTA OLD8..HEAD8", "not-at-head")]
    public void Guard7_a_delta_range_must_start_at_a_clean_commit_on_a_complete_history(string delta, string history)
    {
        var result = Run(pr =>
        {
            SetFile(pr, "AGENTS.md", 10);
            var receipts = new List<(string, string, string)> { (Earlier, "independent-review", FullGpt), (Earlier, "independent-review-2", FullSonnet) };
            if (history == "middle-other-context")
                receipts.Add((Middle, "independent-review-2", "claude-sonnet-5.5 CLEAN FULL @MID8"));
            if (history == "middle-delta-unanchored")
                receipts = [(Earlier, "independent-review-2", FullSonnet), (Middle, "independent-review", "gpt-6.1-sol CLEAN DELTA OLD8..MID8")];
            Chain(pr, [.. receipts]);
            if (history == "cut-short")
                pr["history"]!["totalCount"] = 4;
            if (history == "not-at-head")
                pr["history"]!["nodes"]![2]!["commit"]!["oid"] = "4444444444444444444444444444444444444444";
            Status(pr, "independent-review")["description"] = Shas(delta);
        });
        No("receipt-not-clean", result);
        No("families", result);
    }

    // The two receipts on #9835 at 1cde19f0, verbatim (Fable on #9876): each counts when its chain holds, and neither without it.
    [Theory]
    [InlineData("independent-review", "gpt-6.1-sol DELTA CLEAN; nonblocking recovery P2; held dark", true)]
    [InlineData("independent-review-2", "claude-sonnet-5.5 CLEAN DELTA d9b6f4f6..1cde19f0 exact head 1cde19f0fde1...", true)]
    [InlineData("independent-review", "gpt-6.1-sol DELTA CLEAN; nonblocking recovery P2; held dark", false)]
    [InlineData("independent-review-2", "claude-sonnet-5.5 CLEAN DELTA d9b6f4f6..1cde19f0 exact head 1cde19f0fde1...", false)]
    public void Guard7_the_real_delta_receipts_on_9835_count_only_when_their_chain_holds(string context, string delta, bool chain)
    {
        const string Base = "d9b6f4f6aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string At = "1cde19f0fde1bbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        StatusFact Receipt(string c, string d) => new(c, "success", d, "danswett", DateTimeOffset.UnixEpoch);
        var other = context == "independent-review" ? "independent-review-2" : "independent-review";
        StatusFact Full(string c) => Receipt(c, c == "independent-review" ? "gpt-6.1-sol CLEAN FULL @d9b6f4f6" : "claude-sonnet-5.5 CLEAN FULL exact head " + Base);
        // The chain: a FULL read on the range's base in the DELTA's own context; broken, the base was read only in the other.
        List<(string, StatusFact)> earlier = chain ? [(Base, Full(context)), (Base, Full(other))] : [(Base, Full(other))];
        Assert.Equal(chain, new AutoArmConfig().Clean(Receipt(context, delta), At, earlier));
    }

    // QL on #9876 (gpt P1): each family read FULL on a different ancestor, so no CLEAN FULL pair ever existed; DELTAs at the head
    // must root at one commit where both families read FULL. With or without ranges, a split foundation is not clean.
    [Theory]
    [InlineData("gpt-6.1-sol CLEAN DELTA exact head", "claude-sonnet-5.5 CLEAN DELTA exact head")]
    [InlineData("gpt-6.1-sol CLEAN DELTA OLD8..HEAD8", "claude-sonnet-5.5 CLEAN DELTA MID8..HEAD8")]
    [InlineData("gpt-6.1-sol CLEAN FULL", "claude-sonnet-5.5 CLEAN DELTA MID8..HEAD8")]
    public void Guard7_deltas_whose_full_reads_sit_on_different_ancestors_are_not_clean(string gpt, string sonnet)
    {
        var result = Run(pr =>
        {
            SetFile(pr, "AGENTS.md", 10);
            Chain(pr, (Earlier, "independent-review", FullGpt), (Middle, "independent-review-2", "claude-sonnet-5.5 CLEAN FULL @MID8"));
            Status(pr, "independent-review")["description"] = Shas(gpt);
            Status(pr, "independent-review-2")["description"] = Shas(sonnet);
        });
        No("families", result);
    }

    // An abbreviated base matching two commits on the list is ambiguous, even when only one of them has receipts.
    [Fact]
    public void Guard7_a_range_base_matching_two_commits_is_not_clean_even_when_one_has_no_receipts()
    {
        const string Read = "abcdef12aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Unread = "abcdef12bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        StatusFact Receipt(string c, string d) => new(c, "success", d, "danswett", DateTimeOffset.UnixEpoch);
        List<(string, StatusFact)> earlier = [(Read, Receipt("independent-review", "gpt-6.1-sol CLEAN FULL")),
            (Read, Receipt("independent-review-2", "claude-sonnet-5.5 CLEAN FULL"))];
        var delta = Receipt("independent-review", "gpt-6.1-sol CLEAN DELTA abcdef12..11111111");
        Assert.True(new AutoArmConfig().Clean(delta, Head, earlier, [Read, Head]));
        Assert.False(new AutoArmConfig().Clean(delta, Head, earlier, [Read, Unread, Head]));
    }

    // QL on #9876 (CCR r5045350555, Q24 issuecomment-8032275102): any ".." in a DELTA receipt must be the one strict OLD..HEAD
    // range or the receipt fails; it never reads as range-less. A 7- or 40-hex range still counts, as does a trailing cut sha.
    [Theory]
    [InlineData("gpt-6.1-sol CLEAN DELTA 333333..11111111", false)]
    [InlineData("gpt-6.1-sol CLEAN DELTA 22222222..111111", false)]
    [InlineData("gpt-6.1-sol CLEAN DELTA 333333...11111111", false)]
    [InlineData("gpt-6.1-sol CLEAN DELTA 22222222...11111111", false)]
    [InlineData("gpt-6.1-sol CLEAN DELTA 22222222..HEAD", false)]
    [InlineData("gpt-6.1-sol CLEAN DELTA 22222222222222222222222222222222222222222..11111111", false)]
    [InlineData("gpt-6.1-sol CLEAN DELTA ..11111111", false)]
    [InlineData("gpt-6.1-sol CLEAN DELTA 11111111..", false)]
    [InlineData("gpt-6.1-sol CLEAN DELTA 333333 .. 11111111", false)]
    [InlineData("gpt-6.1-sol CLEAN DELTA 22222222 .. 11111111", false)]
    [InlineData("gpt-6.1-sol CLEAN DELTA exact head 11111111; see notes.. ok", false)]
    [InlineData("gpt-6.1-sol CLEAN DELTA 22222222..11111111 ..", false)]
    [InlineData("gpt-6.1-sol CLEAN DELTA 22222222..11111111..33333333", false)]
    [InlineData("gpt-6.1-sol.. CLEAN DELTA 11111111", false)]
    [InlineData("gpt-6.1-sol-333333..11111111 CLEAN DELTA 11111111", false)]
    [InlineData("gpt-6.1-sol-22222222..11111111 DELTA CLEAN", false)]
    [InlineData("gpt..6.1-sol CLEAN DELTA", false)]
    [InlineData("gpt-6.1-sol .. CLEAN DELTA", false)]
    [InlineData("gpt-6.1-sol CLEAN.. DELTA", false)]
    [InlineData("gpt-6.1-sol CLEAN ..DELTA", false)]
    [InlineData("gpt-6.1-sol CLEAN DELTA.. 11111111", false)]
    [InlineData("gpt-6.1-sol DELTA.. CLEAN", false)]
    [InlineData("gpt-6.1-sol DELTA CLEAN.. 11111111", false)]
    [InlineData("gpt-6.1-sol CLEAN DELTA exact head 11111111..", false)]
    [InlineData("gpt-6.1-sol CLEAN DELTA 111111111111... exact head 111111111111...", false)]
    [InlineData("gpt-6.1-sol CLEAN DELTA 22222222..11111111 (carried from 44444444..55555555)", false)]
    [InlineData("gpt-6.1-sol CLEAN DELTA 2222222..1111111", true)]
    [InlineData("gpt-6.1-sol CLEAN DELTA 2222222222222222222222222222222222222222..1111111111111111111111111111111111111111", true)]
    [InlineData("gpt-6.1-sol CLEAN DELTA 22222222..11111111 exact head 111111111111...", true)]
    [InlineData("gpt-6.1-sol CLEAN DELTA 22222222..11111111 exact head 111111111111... (carried from 44444444)", true)]
    public void Guard7_any_dots_in_a_delta_receipt_must_be_one_strict_range(string delta, bool clean)
    {
        var result = Run(pr =>
        {
            SetFile(pr, "AGENTS.md", 10);
            Chain(pr, (Earlier, "independent-review", FullGpt), (Earlier, "independent-review-2", FullSonnet));
            Status(pr, "independent-review")["description"] = delta;
        });
        if (clean)
            Clear(result);
        else
            No("receipt-not-clean", result);
    }

    // Hex case never matters: the head sha in any case arms, a different sha in any case doesn't.
    [Theory]
    [InlineData("gpt-6.1-sol CLEAN FULL @abcdef12", true)]
    [InlineData("gpt-6.1-sol CLEAN FULL @ABCDEF12", true)]
    [InlineData("gpt-6.1-sol CLEAN FULL exact head AbCdEf1234567890abcdef1234567890ABCDEF12", true)]
    [InlineData("gpt-6.1-sol CLEAN FULL @ABCDEF13", false)]
    [InlineData("gpt-6.1-sol CLEAN FULL @DEADBEEF", false)]
    public void Guard2_a_named_sha_is_compared_to_the_head_in_any_case(string description, bool clean) =>
        Assert.Equal(clean, new AutoArmConfig().Clean(new StatusFact("independent-review", "success", description, "danswett", DateTimeOffset.UnixEpoch),
            "abcdef1234567890abcdef1234567890abcdef12"));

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

    // Owner decision: Sonnet and Opus count as the second review; it is an allowlist, so no other claude- model does.
    [Theory]
    [InlineData("claude-opus-5.5 CLEAN FULL exact head (verdict file)")]
    [InlineData("claude-opus-5.6: CLEAN FULL, no P1")]
    public void Guard7_a_clean_claude_opus_receipt_counts_as_review_2(string second) =>
        Clear(Run(pr =>
        {
            SetFile(pr, "AGENTS.md", 10);
            Status(pr, "independent-review-2")["description"] = second;
        }));

    [Theory]
    [InlineData("sonnet-5 CLEAN FULL exact head (verdict file)")]
    [InlineData("claude-haiku-5.5 CLEAN FULL exact head (verdict file)")]
    [InlineData("claude-haiku5.5 CLEAN FULL exact head (verdict file)")]
    [InlineData("claude-other-1 CLEAN FULL exact head (verdict file)")]
    [InlineData("claude-sonnetx-5 CLEAN FULL exact head (verdict file)")]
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
    [InlineData("independent-review-2: claude-", "independent-review-2: gpt-")]
    [InlineData("independent-review-2: claude-", "independent-review-2: claude-opus-")]
    [InlineData("independent-review-2: claude-", "independent-review-3: claude-")]
    [InlineData("independent-review: gpt-", "independent-review: ' '")]
    [InlineData("independent-review-2: claude-", "independent-review-2: sonnet-")]
    [InlineData("independent-review: gpt-", "independent-review: gpt-6.1-")]
    [InlineData("independent-review-2: claude-", "independent-review-2: claude-sonnet-")]
    public void Receipt_prefixes_can_only_restate_gpt_and_claude_for_their_contexts(string from, string to) =>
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

    [Fact]
    public void Missing_options_are_a_usage_error()
    {
        using var output = new StringWriter();
        Assert.Equal(2, Program.Run(["arm-check", "--repo", Root], output));
    }
}
