using System.Text.Json;
using static AgentBridge.Quality.IssueReconcileCommand;

namespace AgentBridge.Quality.Tests;

public sealed class IssueReconcileCommandTests
{
    const string Repo = "danswett/agent-bridge";
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    static Leaf Child(string state = "CLOSED", string? reason = "COMPLETED") => new(Repo, 2, state, reason, new(Repo, 10));
    static Parent Target(string body = "- [ ] child #2") =>
        new(Repo, 10, body, "2026-12-02T17:00:00Z", false, "OPEN", null, null, [Child()], true, [], true);
    static Snapshot Input(string body = "", Parent? parent = null) => new(Repo, 30, body, [Child()], [parent ?? Target()]);
    static Plan Fixture(Snapshot input) => Build(JsonSerializer.Deserialize<Snapshot>(JsonSerializer.Serialize(input, Json),
        new JsonSerializerOptions(Json) { RespectRequiredConstructorParameters = true })!);
    static bool Has(Plan plan, string kind) => plan.Operations.Any(o => o.Kind == kind);

    [Fact]
    public void Native_completed_ref_ticks_only_referenced_row_and_replan_is_empty()
    {
        var s = Input(parent: Target("- [ ] child #2\n- [ ] other #20"));
        var plan = Fixture(s);
        Assert.Equal(new[] { "tick-line", "upsert-progress" }, plan.Operations.Select(o => o.Kind));
        Assert.Equal("- [x] child #2\n- [ ] other #20", plan.Operations[0].Value);
        var parent = s.Parents[0] with { Body = plan.Operations[0].Value!,
            Comments = [new("comment", "github-actions[bot]", plan.Operations[1].Value!)] };
        Assert.Empty(Fixture(s with { Parents = [parent] }).Operations);
    }

    [Theory]
    [InlineData("OPEN", null)] [InlineData("CLOSED", "NOT_PLANNED")]
    public void Pending_or_not_completed_native_refs_never_complete_leaves(string state, string? reason)
    {
        var plan = Fixture(Input("Refs #2\nCloses #2") with { ClosingIssuesReferences = [Child(state, reason)] });
        Assert.False(Has(plan, "tick-line"));
        Assert.Contains(plan.Reports, r => r.Contains(state == "OPEN" ? "pending" : "not completed", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Part of #10", false)] [InlineData("Delivers #10: exact", true)]
    [InlineData("Delivers #10: absent", false)] [InlineData("```\nDelivers #10: exact\n```", false)]
    [InlineData("~~~\nDelivers #10: exact\n~~~", false)] [InlineData("`Delivers #10: exact`", false)]
    [InlineData("Delivers #10: Add `foo` support", true)]
    [InlineData("```\n````\nDelivers #10: exact", true)]
    public void Mapping_is_explicit_exact_and_ignores_code(string body, bool tick)
    {
        var plan = Fixture(Input(body, Target(body.Contains("foo", StringComparison.Ordinal) ? "- [ ] Add `foo` support" : "- [ ] exact"))
            with { ClosingIssuesReferences = [] });
        Assert.Equal(tick, Has(plan, "tick-line"));
        if (body == "Part of #10") Assert.Contains("evidence only", Assert.Single(plan.Operations).Value!, StringComparison.Ordinal);
        if (body.Contains("absent", StringComparison.Ordinal)) Assert.Contains(plan.Reports, r => r.Contains("missing mapping", StringComparison.Ordinal));
    }

    [Fact]
    public void Ambiguous_rows_or_mapping_lines_are_reported_without_ticks()
    {
        foreach (var s in new[] { Input("Delivers #10: exact", Target("- [ ] exact\n- [ ] exact")),
            Input("Delivers #10: exact\nDelivers #10: exact", Target("- [ ] exact\n- [ ] other")) })
        {
            var plan = Fixture(s);
            Assert.False(Has(plan, "tick-line"));
            Assert.Contains(plan.Reports, r => r.Contains("ambiguous", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(4859, false, "OPEN", Repo, "deny-list")] [InlineData(747, false, "OPEN", Repo, "deny-list")]
    [InlineData(10, true, "OPEN", Repo, "locked")] [InlineData(10, false, "CLOSED", Repo, "closed/not-planned")]
    [InlineData(10, false, "OPEN", "other/repo", "cross-repo")]
    public void Unsafe_targets_are_untouched(int n, bool locked, string state, string repo, string report)
    {
        var p = Target(AutoClose + "\n- [ ] child #2") with { Number = n, Locked = locked, State = state, Repo = repo };
        var plan = Fixture(Input($"Delivers #{n}: child #2", p));
        Assert.Empty(plan.Operations);
        Assert.Contains(plan.Reports, r => r.Contains(report, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, false)] [InlineData(true, true)] [InlineData(false, true)]
    public void Untrusted_or_duplicate_marker_is_not_selected(bool trusted, bool duplicate)
    {
        var c = new Comment("id", trusted ? "github-actions[bot]" : "human", Marker);
        var plan = Fixture(Input(parent: Target(AutoClose + "\n- [x] done") with { Comments = duplicate ? [c, c] : [c] }));
        Assert.False(Has(plan, "upsert-progress"));
        Assert.False(Has(plan, "close-parent"));
        Assert.Contains(plan.Reports, r => r.Contains("marker", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, true, true, true, true, true)]
    [InlineData(false, true, true, true, true, false)] [InlineData(true, false, true, true, true, false)]
    [InlineData(true, true, false, true, true, false)] [InlineData(true, true, true, false, true, false)]
    [InlineData(true, true, true, true, false, false)]
    public void Closure_requires_opt_in_completed_children_boxes_and_complete_connections(
        bool marker, bool children, bool boxes, bool commentsComplete, bool childrenComplete, bool close)
    {
        var p = Target((marker ? AutoClose + "\n" : "") + (boxes ? "- [x] done" : "- [ ] undone")) with
        { SubIssues = [Child(children ? "CLOSED" : "OPEN")], CommentsComplete = commentsComplete, SubIssuesComplete = childrenComplete };
        var plan = Fixture(Input("Part of #10", p));
        Assert.Equal(close, Has(plan, "close-parent"));
        if (!commentsComplete || !childrenComplete) Assert.False(Has(plan, "upsert-progress"));
        Assert.False(Has(Fixture(Input("Part of #10", Target(AutoClose) with { SubIssues = [] })), "close-parent"));
    }

    [Fact]
    public void Retention_watermark_is_bounded_and_stable_on_two_replans()
    {
        var old = Marker + "\n<!-- dropped:0 through:0 -->\n" +
            string.Join('\n', Enumerable.Range(1, 100).Select(n => $"- PR #{n}: merged"));
        var s = Input("Part of #10", Target("- [x] done") with { Comments = [new("id", "github-actions[bot]", old)] }) with { PrNumber = 101 };
        var op = Assert.Single(Fixture(s).Operations);
        Assert.Contains("dropped:1 through:1", op.Value!, StringComparison.Ordinal);
        s = s with { Parents = [s.Parents[0] with { Comments = [new("id", "github-actions[bot]", op.Value!)] }] };
        Assert.Empty(Fixture(s).Operations);
        Assert.Empty(Fixture(s with { PrNumber = 1 }).Operations);
    }

    [Theory]
    [InlineData("- [ ] https://github.com/danswett/agent-bridge/issues/2", true)]
    [InlineData("- [ ] https://github.com/other/repo/issues/2", false)]
    [InlineData("- [ ] [#2](https://github.com/other/repo/issues/2)", false)]
    [InlineData("- [ ] [#2](https://example.com/tickets/2)", false)]
    [InlineData("- [ ] [#2][ref]\n\n[ref]: https://example.com/tickets/2", false)]
    [InlineData("-  [ ] child #2", true)] [InlineData("1. [ ] child #2", true)]
    [InlineData("- [ ] `child #2`", false)] [InlineData("```\n- [ ] child #2\n```", false)]
    [InlineData("`code\n- [ ] child #2\nend`", false)]
    [InlineData("a ` b\n\n- [ ] child #2", true)]
    [InlineData("a ` b\n\n`code\n- [ ] child #2\nend`", false)]
    [InlineData("    - [ ] child #2", false)] [InlineData("- [ ] child #20", false)]
    public void Checklist_references_ignore_code_other_repositories_and_number_prefixes(string body, bool tick) =>
        Assert.Equal(tick, Has(Fixture(Input(parent: Target(body))), "tick-line"));
    [Fact]
    public void Indented_unfinished_acceptance_blocks_closure_and_custom_bot_is_honoured()
    {
        var s = Input("Part of #10", Target(AutoClose + "\n- [x] done\n    - [ ] nested"));
        Assert.False(Has(Fixture(s), "close-parent"));
        var plan = Fixture(s);
        s = s with { BotAuthor = "custom[bot]", Parents = [s.Parents[0] with
            { Comments = [new("id", "custom[bot]", Assert.Single(plan.Operations).Value!)] }] };
        Assert.Empty(Fixture(s).Operations);
    }

    [Theory]
    [InlineData("-  [ ] unfinished")] [InlineData("1. [ ] unfinished")] [InlineData("- [ ]")]
    public void Every_task_shape_blocks_premature_close(string row) =>
        Assert.False(Has(Fixture(Input("Part of #10", Target(AutoClose + "\n" + row))), "close-parent"));
    [Theory]
    [InlineData("- - [ ] child #2")] [InlineData("> - [ ] child #2")] [InlineData("> > 1. [ ] child #2")]
    [InlineData("+ > 2) * [ ] child #2")] [InlineData(">- [ ] child #2")]
    [InlineData("  - [ ] child #2")] [InlineData("   - [ ] child #2")]
    public void Container_tasks_count_but_are_never_rewritten(string row)
    {
        var plan = Fixture(Input("Part of #10\nDelivers #10: child #2", Target(AutoClose + "\n- [x] done\n" + row)));
        Assert.False(Has(plan, "tick-line"));
        Assert.False(Has(plan, "close-parent"));
    }
    [Theory]
    [InlineData("- [x] a\r- [ ] b")] [InlineData("- [x] a\r\n- [ ] b")]
    [InlineData("- [x] a\n``` not `a` fence\n- [ ] b")]
    [InlineData("- a\n  ```\n  code\n- [ ] b")] [InlineData("- a\n  ```\n  code\n> - [ ] b")]
    [InlineData("- a\n  ```\n  code\ndedented prose\n  - [ ] unfinished")]
    [InlineData("the ` char\n- [x] done [ ] unfinished")]
    public void Prose_tasks_survive_line_endings_and_invalid_fences(string body) =>
        Assert.False(Has(Fixture(Input("Part of #10", Target(AutoClose + "\n" + body))), "close-parent"));
    [Theory]
    [InlineData("prose [ ] unfinished")] [InlineData("- [x] done [ ] unfinished")]
    [InlineData("- [ ] child #2 [ ] unfinished")]
    public void Unaccounted_visible_boxes_block_closure_with_a_reason(string row)
    {
        var plan = Fixture(Input("Part of #10", Target(AutoClose + "\n- [x] done\n" + row)));
        Assert.False(Has(plan, "close-parent"));
        Assert.Contains(plan.Reports, r => r.Contains("unaccounted task row", StringComparison.Ordinal));
    }

    [Fact]
    public void All_checked_container_tasks_allow_nonvacuous_closure() =>
        Assert.True(Has(Fixture(Input("Part of #10", Target(AutoClose +
            "\n- - [x] done\n> - [X] done\n> > 1. [x] done\n+ > 2) * [x] done") with { SubIssues = [] })
            with { ClosingIssuesReferences = [] }), "close-parent"));
    [Theory]
    [InlineData("\r\n")] [InlineData("\r")] [InlineData("\n")]
    public void Ticking_preserves_every_original_line_ending(string ending)
    {
        var plan = Fixture(Input(parent: Target("- [ ] child #2" + ending + "- [x] done" + ending)));
        Assert.Equal("- [x] child #2" + ending + "- [x] done" + ending,
            Assert.Single(plan.Operations, o => o.Kind == "tick-line").Value);
    }
    [Theory]
    [InlineData("``` text\n- [ ] sample\n```")] [InlineData("text `[ ] sample`")]
    public void Unchecked_boxes_in_unambiguous_code_do_not_block_closure(string code) =>
        Assert.True(Has(Fixture(Input("Part of #10", Target(AutoClose + "\n- [x] done\n" + code))), "close-parent"));
    [Theory]
    [InlineData("```" + AutoClose + "```")] [InlineData(AutoClose + " `sample`")]
    public void Backticks_never_opt_in_to_closure(string marker) =>
        Assert.False(Has(Fixture(Input("Part of #10", Target(marker + "\n- [x] done"))), "close-parent"));

    [Fact]
    public void Malformed_trusted_marker_reports_without_losing_other_parent_operations()
    {
        var p = Target() with { Comments = [new("id", "github-actions[bot]", Marker + "\ninvalid")] };
        var plan = Fixture(Input() with { Parents = [p, Target() with { Number = 11 }] });
        Assert.Contains(plan.Reports, r => r.Contains("malformed", StringComparison.Ordinal));
        Assert.Contains(plan.Operations, o => o.Number == 11 && o.Kind == "upsert-progress");
        Assert.DoesNotContain(plan.Operations, o => o.Number == 10 && o.Kind == "upsert-progress");
    }

    [Theory]
    [InlineData("")] [InlineData(AutoClose + "\n")]
    public void Whole_input_cap_and_offline_cli_are_enforced(string prefix)
    {
        var s = Input("Part of #10") with { Parents = Enumerable.Range(10, 30).Select(n => Target(prefix + "- [ ] child #2") with { Number = n }).ToArray() };
        var plan = Fixture(s);
        Assert.Equal(25, plan.Operations.Length);
        Assert.Contains(plan.Reports, r => r.Contains("cap deferred tick-line", StringComparison.Ordinal));
        var tick = plan.Operations.Last(o => o.Kind == "tick-line");
        Assert.Equal(prefix.Length == 0 ? 22 : 18, tick.Number);
        var replan = Fixture(s with { Parents = [s.Parents.Single(p => p.Number == tick.Number) with { Body = tick.Value! }] });
        Assert.Contains(replan.Operations, o => o.Number == tick.Number && o.Kind == "upsert-progress");
        if (prefix.Length > 0) Assert.Contains(replan.Operations, o => o.Number == tick.Number && o.Kind == "close-parent");
        var path = Path.GetTempFileName();
        try
        {
            var json = JsonSerializer.Serialize(s, Json); File.WriteAllText(path, json);
            using var output = new StringWriter();
            Assert.Equal(0, Program.Run(["issue-reconcile", "--snapshot", path, "--json"], output));
            Assert.Equal(json, File.ReadAllText(path));
            Assert.Equal(25, JsonDocument.Parse(output.ToString()).RootElement.GetProperty("operations").GetArrayLength());
            Assert.Equal(2, Program.Run(["issue-reconcile", "--snapshot", path, "--apply"], TextWriter.Null));
            File.WriteAllText(path, "{\"repo\":null}");
            Assert.Equal(2, Program.Run(["issue-reconcile", "--snapshot", path], TextWriter.Null));
        }
        finally { File.Delete(path); }
    }
}
