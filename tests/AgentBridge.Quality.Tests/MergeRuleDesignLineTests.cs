namespace AgentBridge.Quality.Tests;

public partial class MergeRuleTests
{
    const string DesignYaml = """

        design_line:
          enforced_from: "2026-12-18T08:00:00Z"
        """;

    static readonly MergeRuleConfig DesignConfig = MergeRuleConfig.Parse(ConfigYaml + DesignYaml);
    static readonly DateTimeOffset AfterCutover = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    static MergeVerdict Designed(string body, string[]? files = null, string[]? missing = null, DateTimeOffset? created = null) =>
        MergeRule.Evaluate(DesignConfig, MainGreen, Pr(files: files ?? ["src/AgentBridge.Host/Thing.cs"], statuses: [First()])
            with { Body = body, CreatedAt = created ?? AfterCutover, MissingDocs = missing ?? [] })!;

    [Fact]
    public void A_description_with_no_design_line_fails_and_names_the_accepted_forms()
    {
        var verdict = Designed("Moves a lane.\nDesign:   ");
        Assert.Equal("failure", verdict.State);
        Assert.Equal("its description has no Design: line: add one, 'Design: docs/design/<doc>.md', 'Design: #<issue>' or 'Design: no change, <reason>'",
            Assert.Single(verdict.Reasons));
    }

    [Theory]
    [InlineData("Design: #8327")]
    [InlineData("design: https://github.com/danswett/agent-bridge/issues/8327")]
    [InlineData("  Design: no change, a test-only refactor")]
    [InlineData("Design: docs/design/lanes.md")]
    [InlineData("Design: https://github.com/danswett/agent-bridge/blob/main/docs/protocol/wire.md#frames")]
    public void An_issue_a_reason_or_a_doc_the_diff_changes_passes(string line)
    {
        var verdict = Designed($"Summary.\n{line}\nTests.", files: ["src/AgentBridge.Host/Thing.cs", "docs/design/lanes.md", "docs/protocol/wire.md"]);
        Assert.Equal("success", verdict.State);
    }

    [Fact]
    public void An_existing_doc_the_diff_does_not_change_needs_no_change_and_a_reason()
    {
        Assert.Equal("its Design: line names docs/design/lanes.md but the diff doesn't change it: change it, or add 'no change, <reason>'",
            Assert.Single(Designed("Design: docs/design/lanes.md").Reasons));
        Assert.Equal("success", Designed("Design: docs/design/lanes.md - no change, behaviour it governs is untouched").State);
    }

    [Fact]
    public void A_doc_that_is_not_at_the_head_fails_even_with_a_reason()
    {
        var verdict = Designed("Design: docs/design/lnaes.md - no change, typo", missing: ["docs/design/lnaes.md"]);
        Assert.Equal("its Design: line names docs/design/lnaes.md, which isn't at the head: fix the path", Assert.Single(verdict.Reasons));
    }

    [Theory]
    [InlineData("Design: no change,")]
    [InlineData("Design: no change")]
    [InlineData("Design: #12, no change,  ")]
    public void No_change_with_no_reason_fails(string line) =>
        Assert.Equal("its Design: line says 'no change' with no reason: write 'no change, <reason>'", Assert.Single(Designed(line).Reasons));

    [Fact]
    public void A_design_line_naming_nothing_checkable_fails() =>
        Assert.StartsWith("its Design: line names no docs/design or docs/protocol doc, issue or reason", Assert.Single(Designed("Design: see the wiki").Reasons), StringComparison.Ordinal);

    [Fact]
    public void Pull_requests_created_before_the_cutover_are_not_judged()
    {
        Assert.Equal("success", Designed("", created: new DateTimeOffset(2026, 12, 18, 7, 59, 59, TimeSpan.Zero)).State);
        Assert.Equal("failure", Designed("", created: new DateTimeOffset(2026, 12, 18, 8, 0, 0, TimeSpan.Zero)).State);
        var unknown = Pr(statuses: [First()]) with { CreatedAt = null };
        Assert.Equal("success", MergeRule.Evaluate(DesignConfig, MainGreen, unknown)!.State);
        Assert.Throws<FormatException>(() => MergeRuleConfig.Parse(ConfigYaml + DesignYaml.Replace("2026-12-18T08:00:00Z", "soon", StringComparison.Ordinal)));
    }

    [Fact]
    public void The_committed_rules_enforce_the_design_line_from_the_cutover()
    {
        var config = MergeRuleConfig.Load(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml"));
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 8, 0, 0, TimeSpan.Zero), config.DesignLine!.From());
        var pr = Pr(statuses: [First(), Second()]) with { CreatedAt = AfterCutover };
        Assert.Equal("failure", MergeRule.Evaluate(config, MainGreen, pr)!.State);
        Assert.Equal("success", MergeRule.Evaluate(config, MainGreen, pr with { Body = "Design: #8327" })!.State);
    }
}
