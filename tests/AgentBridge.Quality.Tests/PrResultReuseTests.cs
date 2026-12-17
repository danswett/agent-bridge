using System.Text.Json;
using System.Text.Json.Nodes;
using static AgentBridge.Quality.PrResultReuseCommand;

namespace AgentBridge.Quality.Tests;

public sealed class PrResultReuseTests
{
    static readonly string Head = new('a', 40), Tree = new('b', 40), Other = new('c', 40), Digest = new('d', 64);
    const string Now = "2026-12-09T01:00:00Z";
    static Context Merged() => new("example/repo", 42, Tree, Head, Head, Digest,
        ["product (linux)", "quality-gate"], Now, "enforce", true, true);
    static ResultRecord Green() => new(1, true, "example/repo", "example/repo", 42, Head, Head, Tree,
        Digest, 123, 1, 1, "pull_request", "completed", "success", "2026-12-09T00:00:00Z",
        "2026-12-10T00:00:00Z", [
            new("product (linux)", Head, 123, 1, "completed", "success"),
            new("quality-gate", Head, 123, 1, "completed", "success")]);

    [Fact]
    public void Only_an_attested_exact_head_tree_and_complete_green_first_attempt_can_be_reused()
        => Assert.Equal(new Decision("reuse", "eligible", true), Evaluate(Merged(), [Green()]));

    public static IEnumerable<object[]> Doubts()
    {
        var m = Merged(); var r = Green();
        yield return ["kill-switch", m with { KillSwitchClear = false }, r];
        yield return ["off", m with { Mode = "off" }, r];
        yield return ["unknown-mode", m with { Mode = "ENFORCE" }, r];
        yield return ["incomplete-snapshot", m with { SnapshotVerified = false }, r];
        yield return ["fork", m, r with { HeadRepository = "other/repo" }];
        yield return ["foreign-repo", m, r with { Repository = "other/repo" }];
        yield return ["other-pr", m, r with { PullRequest = 43 }];
        yield return ["invalid-pr", m with { PullRequest = 0 }, r with { PullRequest = 0 }];
        yield return ["edited-head", m with { CurrentHead = Other }, r];
        yield return ["same-tree-force-push", m with { MergedHead = Other, CurrentHead = Other }, r];
        yield return ["tested-merge-not-head", m, r with { TestedCommit = Other }];
        yield return ["different-merge-tree", m with { MainTree = Other }, r];
        yield return ["abbreviated-tree", m with { MainTree = "bbbb" }, r with { Tree = "bbbb" }];
        yield return ["different-workflow", m with { WorkflowDigest = new('e', 64) }, r];
        yield return ["missing-workflow", m with { WorkflowDigest = "" }, r with { WorkflowDigest = "" }];
        yield return ["unsigned", m, r with { AttestationVerified = false }];
        yield return ["unknown-schema", m, r with { Version = 2 }];
        yield return ["expired", m with { Now = r.ExpiresAt }, r];
        yield return ["over-24-hours", m, r with { CompletedAt = "2026-12-07T23:59:59Z" }];
        yield return ["future-completion", m, r with { CompletedAt = "2026-12-09T02:00:00Z" }];
        yield return ["extended-expiry", m, r with { ExpiresAt = "2026-12-11T00:00:00Z" }];
        yield return ["reversed-expiry", m, r with { ExpiresAt = r.CompletedAt }];
        yield return ["unzoned-clock", m with { Now = "2026-12-09T01:00:00" }, r];
        yield return ["invalid-clock", m with { Now = "tomorrow" }, r];
        yield return ["rerun-green-after-red", m, r with { Attempt = 2, LatestAttempt = 2 }];
        yield return ["rerun-started-after-attestation", m, r with { LatestAttempt = 2 }];
        yield return ["unknown-run", m, r with { RunId = 0 }];
        yield return ["privileged-event", m, r with { Event = "pull_request_target" }];
        yield return ["partial-run", m, r with { Status = "in_progress" }];
        yield return ["cancelled-run", m, r with { Conclusion = "cancelled" }];
        yield return ["failed-run", m, r with { Conclusion = "failure" }];
        yield return ["missing-check", m, r with { Checks = [r.Checks[0]] }];
        yield return ["duplicate-check", m, r with { Checks = [r.Checks[0], r.Checks[0]] }];
        yield return ["unknown-check-set", m with { RequiredChecks = [] }, r with { Checks = [] }];
        yield return ["duplicate-required", m with { RequiredChecks = ["quality-gate", "quality-gate"] }, r];
        yield return ["null-check", m, r with { Checks = [null, r.Checks[1]] }];
        foreach (var conclusion in new[] { "failure", "cancelled", "skipped", "neutral", "timed_out", "" })
            yield return [$"check-{conclusion}", m, r with { Checks = [r.Checks[0]! with { Conclusion = conclusion }, r.Checks[1]] }];
        yield return ["unfinished-check", m, r with { Checks = [r.Checks[0]! with { Status = "queued" }, r.Checks[1]] }];
        yield return ["wrong-check-head", m, r with { Checks = [r.Checks[0]! with { Head = Other }, r.Checks[1]] }];
        yield return ["mixed-runs", m, r with { Checks = [r.Checks[0]! with { RunId = 124 }, r.Checks[1]] }];
        yield return ["mixed-attempts", m, r with { Checks = [r.Checks[0]! with { Attempt = 2 }, r.Checks[1]] }];
        yield return ["renamed-check", m, r with { Checks = [r.Checks[0]! with { Name = "Product (linux)" }, r.Checks[1]] }];
    }

    [Theory]
    [MemberData(nameof(Doubts))]
    public void Every_doubt_requires_a_full_run(string scenario, object main, object record)
    {
        var decision = Evaluate(Assert.IsType<Context>(main), [Assert.IsType<ResultRecord>(record)]);
        Assert.True(decision.Result == "full-run" && !decision.WouldReuse, scenario);
        Assert.NotEmpty(decision.Reason);
    }

    [Fact]
    public void Missing_or_ambiguous_evidence_never_falls_back_to_an_older_green_record()
    {
        Assert.Equal("full-run", Evaluate(null, [Green()]).Result);
        foreach (ResultRecord?[]? records in new ResultRecord?[]?[] { null, [], [null], [Green(), Green()],
            [Green(), Green() with { Conclusion = "failure" }] })
            Assert.Equal("full-run", Evaluate(Merged(), records).Result);
    }

    [Fact]
    public void Shadow_logs_eligibility_but_never_skips_work_and_the_kill_switch_wins()
    {
        var shadow = Merged() with { Mode = "shadow" };
        Assert.Equal(new Decision("full-run", "shadow", true), Evaluate(shadow, [Green()]));
        Assert.False(Evaluate(shadow with { KillSwitchClear = false }, [Green()]).WouldReuse);
        Assert.False(Evaluate(shadow, [Green() with { AttestationVerified = false }]).WouldReuse);
        Assert.Equal("reuse", Evaluate(Merged(), [Green() with { Checks = Green().Checks.Reverse().ToArray() }]).Result);
    }

    [Theory]
    [InlineData("valid", 0, "reuse")]
    [InlineData("missing-field", 2, "full-run")]
    [InlineData("null-field", 2, "full-run")]
    [InlineData("duplicate-field", 2, "full-run")]
    [InlineData("unknown-field", 2, "full-run")]
    [InlineData("invalid-json", 2, "full-run")]
    [InlineData("missing-file", 2, "full-run")]
    public void The_offline_entry_point_refuses_malformed_input_without_echoing_it(string fault, int code, string result)
    {
        var path = Path.Combine(Path.GetTempPath(), $"reuse-{Guid.NewGuid():N}.json");
        var node = JsonSerializer.SerializeToNode(new Snapshot(Merged(), [Green()]))!;
        if (fault == "missing-field") node["Context"]!.AsObject().Remove("SnapshotVerified");
        if (fault == "null-field") node["Context"]!["RequiredChecks"] = null;
        if (fault == "unknown-field") node["pwned"] = true;
        var text = fault == "duplicate-field" ? node.ToJsonString().Replace("\"Version\":1", "\"Version\":1,\"Version\":1", StringComparison.Ordinal) : node.ToJsonString();
        try
        {
            if (fault != "missing-file") File.WriteAllText(path, fault == "invalid-json" ? "pwned" : text);
            using var output = new StringWriter();
            Assert.Equal(code, Run(["--snapshot", path], output));
            Assert.Equal(result, JsonNode.Parse(output.ToString())!["Result"]!.GetValue<string>());
            Assert.DoesNotContain("pwned", output.ToString());
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }
}
