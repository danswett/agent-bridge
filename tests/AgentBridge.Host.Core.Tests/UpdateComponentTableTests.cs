using Xunit;

// The component table in docs/design/no-restart-update-architecture.md §6 (#6371, slice U1) only
// shrinks: every src/ folder, pwa and release-feed has one row, and the restarts it allows are pinned.
public sealed class UpdateComponentTableTests
{
    public sealed record Row(string Component, string RestartNow, string Target, string Why);

    static readonly string[] RestartNowPins = ["AgentBridge.App", "AgentBridge.Host", "AgentBridge.HostLauncher", "AgentBridge.Injector"];
    static readonly string[] TargetPins = ["AgentBridge.Host"];
    static readonly string[] WithPins =
    [
        .. Both("AgentBridge.App", "AgentBridge.App.Core", "AgentBridge.FeedbackEnvelope"),
        .. Both("AgentBridge.Host", "AgentBridge.Host.Core", "AgentBridge.Host.Delivery", "AgentBridge.HomeAssistant", "AgentBridge.Local",
            "AgentBridge.Transport", "AgentBridge.Protocol", "AgentBridge.Roster", "AgentBridge.AgentEnvelope", "AgentBridge.Blueprint"),
        .. Both("AgentBridge.Hook", "AgentBridge.Hooks"),
        "AgentBridge.HostLauncher target with AgentBridge.Host",
    ];

    static IEnumerable<string> Both(string with, params string[] rows) =>
        rows.SelectMany(r => new[] { $"{r} restart now with {with}", $"{r} target with {with}" });

    static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AgentBridge.slnx"))) { return dir.FullName; }
        }
        throw new DirectoryNotFoundException("repository root (AgentBridge.slnx) not found");
    }

    const string Header = "| Component | Kind | Restart now | Target | Why |";
    const string Separator = "|---|---|---|---|---|";

    static string[] Doc() => File.ReadAllLines(Path.Combine(Root(), "docs", "design", "no-restart-update-architecture.md"));

    // Fails closed: the exact header and separator, and five cells inside one pair of boundary pipes.
    static List<Row> Parse(string[] lines)
    {
        var start = Array.IndexOf(lines, "<!-- component-table:start -->");
        var end = Array.IndexOf(lines, "<!-- component-table:end -->");
        Assert.True(start >= 0 && end > start + 2, "the component table markers are missing");
        Assert.Equal(Header, lines[start + 1]);
        Assert.Equal(Separator, lines[start + 2]);
        return lines[(start + 3)..end].Select(line =>
        {
            Assert.True(line.StartsWith("| ", StringComparison.Ordinal) && line.EndsWith(" |", StringComparison.Ordinal), $"not a table row: {line}");
            var cells = line[1..^1].Split('|').Select(c => c.Trim().Trim('`')).ToArray();
            Assert.True(cells.Length == 5, $"a component row needs 5 cells: {line}");
            return new Row(cells[0], cells[2], cells[3], cells[4]);
        }).ToList();
    }

    static List<Row> Table() => Parse(Doc());

    [Theory]
    [InlineData("swapped-columns")]
    [InlineData("bad-separator")]
    [InlineData("extra-cell")]
    [InlineData("no-markers")]
    public void The_table_parse_rejects_a_changed_shape(string change)
    {
        var lines = Doc();
        var start = Array.IndexOf(lines, "<!-- component-table:start -->");
        switch (change)
        {
            case "swapped-columns": lines[start + 1] = "| Component | Kind | Target | Restart now | Why |"; break;
            case "bad-separator": lines[start + 2] = "|---|---|---|---|"; break;
            case "extra-cell": lines[start + 3] = "| " + lines[start + 3]; break;
            case "no-markers": lines[start] = ""; break;
        }

        Assert.ThrowsAny<Exception>(() => Parse(lines));
    }

    static IEnumerable<string> Components() =>
        Directory.GetDirectories(Path.Combine(Root(), "src")).Select(Path.GetFileName).Append("pwa").Append("release-feed")!;

    internal static List<string> Problems(IReadOnlyList<Row> rows, IEnumerable<string> components)
    {
        var problems = new List<string>();
        var names = rows.Select(r => r.Component).ToHashSet();
        var expected = components.ToHashSet();
        problems.AddRange(rows.GroupBy(r => r.Component).Where(g => g.Count() > 1).Select(g => $"duplicate row {g.Key}"));
        problems.AddRange(expected.Except(names).Select(c => $"missing row {c}"));
        problems.AddRange(names.Except(expected).Select(c => $"unknown row {c}"));
        foreach (var r in rows)
        {
            if (string.IsNullOrWhiteSpace(r.Why)) { problems.Add($"{r.Component}: empty reason"); }
            foreach (var (column, value) in new[] { ("restart now", r.RestartNow), ("target", r.Target) })
            {
                var valid = value is "yes" or "no" || value.StartsWith("with ", StringComparison.Ordinal) && names.Contains(value[5..]) && value[5..] != r.Component;
                if (!valid) { problems.Add($"{r.Component}: invalid {column} '{value}'"); }
            }
            if (r.Target == "yes" && r.RestartNow != "yes") { problems.Add($"{r.Component}: target yes without restart now yes"); }
        }
        Pin("restart now yes", rows.Where(r => r.RestartNow == "yes").Select(r => r.Component), RestartNowPins);
        Pin("target yes", rows.Where(r => r.Target == "yes").Select(r => r.Component), TargetPins);
        Pin("with", rows.SelectMany(r => new[] { ("restart now", r.RestartNow), ("target", r.Target) }
            .Where(c => c.Item2.StartsWith("with ", StringComparison.Ordinal)).Select(c => $"{r.Component} {c.Item1} {c.Item2}")), WithPins);
        return problems;

        void Pin(string what, IEnumerable<string> actual, string[] pinned)
        {
            var set = actual.ToHashSet();
            if (!set.SetEquals(pinned)) { problems.Add($"{what} differs from its pin: +[{string.Join(", ", set.Except(pinned))}] -[{string.Join(", ", pinned.Except(set))}]"); }
        }
    }

    [Fact]
    public void The_table_has_one_valid_row_per_component_and_only_the_pinned_restarts() =>
        Assert.Empty(Problems(Table(), Components()));

    [Theory]
    [InlineData("new-src-folder", "missing row AgentBridge.Newcomer")]
    [InlineData("row-removed", "missing row AgentBridge.Hook")]
    [InlineData("unknown-row", "unknown row AgentBridge.Gone")]
    [InlineData("duplicate", "duplicate row AgentBridge.Hook")]
    [InlineData("invalid-value", "AgentBridge.Hook: invalid restart now 'sometimes'")]
    [InlineData("bad-reference", "AgentBridge.Hooks: invalid target 'with AgentBridge.Gone'")]
    [InlineData("empty-reason", "AgentBridge.Hook: empty reason")]
    [InlineData("target-without-restart", "AgentBridge.Hook: target yes without restart now yes")]
    [InlineData("new-yes", "restart now yes differs from its pin: +[AgentBridge.Hook]")]
    [InlineData("pinned-no-longer-yes", "restart now yes differs from its pin: +[] -[AgentBridge.Injector]")]
    [InlineData("new-with", "with differs from its pin: +[AgentBridge.Hook restart now with AgentBridge.Host]")]
    public void The_check_fails_each_change_it_guards(string change, string expected)
    {
        var rows = Table();
        var components = Components().ToList();
        Row Hook() => rows.Single(r => r.Component == "AgentBridge.Hook");
        void Set(Row row, Row next) => rows[rows.IndexOf(row)] = next;
        switch (change)
        {
            case "new-src-folder": components.Add("AgentBridge.Newcomer"); break;
            case "row-removed": rows.Remove(Hook()); break;
            case "unknown-row": rows.Add(new("AgentBridge.Gone", "no", "no", "A folder since removed.")); break;
            case "duplicate": rows.Add(Hook()); break;
            case "invalid-value": Set(Hook(), Hook() with { RestartNow = "sometimes" }); break;
            case "bad-reference": var hooks = rows.Single(r => r.Component == "AgentBridge.Hooks"); Set(hooks, hooks with { Target = "with AgentBridge.Gone" }); break;
            case "empty-reason": Set(Hook(), Hook() with { Why = " " }); break;
            case "target-without-restart": Set(Hook(), Hook() with { Target = "yes" }); break;
            case "new-yes": Set(Hook(), Hook() with { RestartNow = "yes" }); break;
            case "pinned-no-longer-yes": var injector = rows.Single(r => r.Component == "AgentBridge.Injector"); Set(injector, injector with { RestartNow = "no" }); break;
            case "new-with": Set(Hook(), Hook() with { RestartNow = "with AgentBridge.Host" }); break;
        }

        Assert.Contains(Problems(rows, components), p => p.StartsWith(expected, StringComparison.Ordinal));
    }
}
