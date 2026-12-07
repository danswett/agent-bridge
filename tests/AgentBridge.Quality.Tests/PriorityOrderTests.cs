using static AgentBridge.Quality.PriorityOrder;

namespace AgentBridge.Quality.Tests;

public class PriorityOrderTests
{
    static readonly DateOnly Today = new(2026, 12, 3);
    static Issue Epic => new("OPEN", ["epic"]);
    static Dictionary<int, Issue> Issues(int count = 8) => Enumerable.Range(1, count).ToDictionary(n => n, _ => Epic);
    static string Table(params string[] cells) => "## Current order (source)\n| Rank | Epic | Priority |\n|---|---|---|\n" +
        string.Join("\n", cells.Select((c, i) => $"| {i + 1} | {c} | ignored |"));
    static Order Ordered(Dictionary<int, Issue> issues, params int[] numbers) =>
        Parse(Table(numbers.Select(n => $"#{n}").ToArray()), issues, Today);
    static void Apply(Dictionary<int, Issue> issues, Plan plan)
    {
        foreach (var write in plan.Writes)
            issues[write.Number] = issues[write.Number] with { Labels = write.Add ? [.. issues[write.Number].Labels, write.Label] :
                issues[write.Number].Labels.Where(l => l != write.Label).ToArray() };
    }

    [Fact, Trait("Category", "Process")]
    public void Verbatim_body_selects_only_the_thirty_current_epics_and_derived_bands()
    {
        int[] numbers = [728, 4104, 5292, 4859, 1248, 1396, 2225, 1885, 1881, 747, 535, 568, 749, 750, 751,
            2293, 357, 597, 1146, 1547, 1548, 1549, 1724, 1843, 1882, 2353, 3052, 4100, 5040, 3238];
        var body = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory),
            "tests", "AgentBridge.Quality.Tests", "Fixtures", "priority-order-696.md"));
        var order = Parse(body, numbers.ToDictionary(n => n, _ => Epic), Today);
        Assert.Equal(numbers, order.Positions.Select(p => p.Number)); Assert.Equal("table", order.Source);
        Assert.Equal(new[] { "priority:P0", "priority:P0", "priority:P1", "priority:P1", "priority:P2", "priority:P2", "priority:P3" },
            order.Positions.Take(7).Select(p => p.Priority));
        Assert.Equal(Today, order.Confirmed); Assert.Empty(order.Ignored);
    }

    [Fact]
    public void Markers_override_tables_and_only_the_first_reference_per_entry_counts()
    {
        var issues = Issues();
        var order = Parse(Table("#8") + "\n<!-- roadmap-order -->\n1. #2 see #7\n| 1 | #3 see #6 |\n<!-- /roadmap-order -->", issues, Today);
        Assert.Equal("block", order.Source); Assert.Equal(new[] { 2, 3 }, order.Positions.Select(p => p.Number));
        order = Parse(Table("danswett/agent-bridge#2", "[epic #3](https://github.com/danswett/agent-bridge/issues/3)"), issues, Today);
        Assert.Equal(new[] { 2, 3 }, order.Positions.Select(p => p.Number));
        order = Parse(Table("#1 see #7", "https://github.com/danswett/agent-bridge/issues/2") +
            "\nend\n| 3 | #8 |\n## Earlier orders\n" + Table("#7"), issues, Today);
        Assert.Equal(new[] { 1, 2 }, order.Positions.Select(p => p.Number));
        Assert.Throws<ArgumentException>(() => Parse("## Earlier orders\n| Rank | Epic |\n|1|#1|", issues, Today));
        Assert.Throws<ArgumentException>(() => Parse("## Earlier orders\n" + Table("#1"), issues, Today));
        Assert.Throws<ArgumentException>(() => Parse(Table("#99"), issues, Today));
    }

    [Fact]
    public void Ignored_closed_non_epic_foreign_and_duplicate_entries_do_not_consume_positions()
    {
        var issues = Issues(); issues[1] = Epic with { State = "CLOSED" }; issues[2] = Epic with { Labels = [] };
        issues[3] = Epic with { Repository = "other/repo" };
        var order = Parse(Table("#1", "#2", "#3", "[#4](https://github.com/other/repo/issues/4)", "#4", "#4", "#5"), issues, Today);
        Assert.Equal(new[] { 4, 5 }, order.Positions.Select(p => p.Number));
        Assert.Equal(new[] { 1, 2 }, order.Positions.Select(p => p.Rank));
        Assert.Equal(new[] { "closed", "not epic", "other repository", "other repository", "duplicate" }, order.Ignored.Select(i => i.Reason));
    }

    [Theory]
    [InlineData("[fleet #395](https://github.com/danswett/slipgates-fleet/issues/395)", true)]
    [InlineData("[fleet #395](https://github.com/danswett/slipgates-fleet/issues/395)", false)]
    [InlineData("danswett/slipgates-fleet#395", true)]
    [InlineData("danswett/slipgates-fleet#395", false)]
    [InlineData("[fleet #395](<https://github.com/danswett/slipgates-fleet/issues/395>)", true)]
    [InlineData("[fleet #395](<https://github.com/danswett/slipgates-fleet/issues/395>)", false)]
    [InlineData("[fleet #395](https://GitHub.com/danswett/slipgates-fleet/issues/395)", true)]
    [InlineData("[fleet #395](https://GitHub.com/danswett/slipgates-fleet/issues/395)", false)]
    public void Foreign_references_never_rank_or_label_a_colliding_local_epic(string reference, bool collision)
    {
        var issues = Issues(); if (collision) issues[395] = Epic;
        var order = Parse(Table(reference, "#1"), issues, Today);
        Assert.Equal(1, Assert.Single(order.Positions).Number);
        Assert.Equal(new Ignored(395, "other repository"), Assert.Single(order.Ignored));
        Assert.Equal(1, Assert.Single(Labels(order, issues).Writes).Number);
    }

    [Fact]
    public void Historical_markers_do_not_override_the_current_table()
    {
        var order = Parse(Table("#1") + "\n## Earlier orders\n<!-- roadmap-order -->\n1. #2\n<!-- /roadmap-order -->", Issues(), Today);
        Assert.Equal("table", order.Source);
        Assert.Equal(1, Assert.Single(order.Positions).Number);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("Order confirmed 2026-12-01 by A\nOrder confirmed 2026-12-02 by B", "2026-12-02")]
    [InlineData("Order confirmed 2026-12-03 by A\nOrder confirmed 2026-12-01 by B", "2026-12-03")]
    [InlineData("Order confirmed 2026-12-05 by future\nOrder confirmed 2026-02-30 by invalid", null)]
    [InlineData("> **_oRdEr confirmed 2026-12-04 by someone_**", "2026-12-04")]
    public void Confirmation_uses_the_latest_valid_calendar_date_with_one_future_day_allowed(string text, string? expected) =>
        Assert.Equal(expected is null ? (DateOnly?)null : DateOnly.Parse(expected), Parse(Table("#1") + "\n" + text, Issues(), Today).Confirmed);

    [Fact]
    public void Planner_converges_removes_only_wrong_priority_labels_and_preserves_unranked_issues()
    {
        var issues = Issues(); issues[1] = Epic with { Labels = ["epic", "P0", "priority:P1", "priority:p0", "priority:p3"] };
        var order = Ordered(issues, 1); var plan = Labels(order, issues);
        Assert.Equal(new Write[] { new(1, "priority:P1", false), new(1, "priority:p3", false) }, plan.Writes);
        Apply(issues, plan);
        Assert.Empty(Labels(order, issues).Writes); Assert.Contains("P0", issues[1].Labels); Assert.Equal(0, plan.Remaining);
    }

    [Fact]
    public void Nested_epics_take_the_highest_band_and_traversal_is_open_same_repo_depth_three_and_cycle_safe()
    {
        var issues = Issues(12); issues[1] = Epic with { Children = [7, 9, 10] }; issues[7] = Epic with { Children = [11] };
        issues[9] = Epic with { State = "CLOSED", Children = [8] }; issues[10] = Epic with { Repository = "elsewhere/r", Children = [8] };
        issues[11] = Epic with { Children = [12, 1] }; issues[12] = Epic with { Children = [8] };
        var plan = Labels(Ordered(issues, 1, 2, 3, 4, 5, 6, 7), issues);
        Assert.Equal("priority:P0", Assert.Single(plan.Writes, w => w.Number == 7).Label);
        Assert.Equal(new[] { 1, 7, 11, 12, 2, 3, 4, 5, 6, 8 }, plan.Writes.Select(w => w.Number));
        Assert.Equal("priority:P3", Assert.Single(plan.Writes, w => w.Number == 8).Label);
        issues.Remove(11); Assert.Throws<ArgumentException>(() => Labels(Ordered(issues, 1), issues));
    }

    [Fact]
    public void Cap_counts_individual_writes_in_rank_order_and_redispatch_continues()
    {
        var issues = Issues(402); issues[402] = Epic with { Children = Enumerable.Range(1, 300).ToArray() };
        issues[1] = Epic with { Labels = ["epic", "priority:P3"] };
        var order = Ordered(issues, 402, 401); var first = Labels(order, issues);
        Assert.Equal(300, first.Writes.Count); Assert.Equal(3, first.Remaining);
        Assert.Equal(new[] { new Write(1, "priority:P0", true), new Write(1, "priority:P3", false) }, first.Writes.Take(2));
        Assert.Equal(Enumerable.Range(2, 298), first.Writes.Skip(2).Select(w => w.Number));
        Apply(issues, first);
        var second = Labels(order, issues);
        Assert.Equal(new[] { 300, 402, 401 }, second.Writes.Select(w => w.Number));
        Apply(issues, second); Assert.Empty(Labels(order, issues).Writes);
    }
}
