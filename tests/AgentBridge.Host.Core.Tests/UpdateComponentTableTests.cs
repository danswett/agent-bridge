using Xunit;

// The update component table (docs/design/no-restart-update-architecture.md §6, #6371): every
// shipped component has a row, and the set of components an update restarts may only shrink.
public sealed class UpdateComponentTableTests
{
    const string Doc = "docs/design/no-restart-update-architecture.md";

    // Shrink only: a slice that removes a restart removes it here in the same PR. Never add one.
    static readonly string[] RestartNowPinned = ["AgentBridge.App", "AgentBridge.Host", "AgentBridge.HostLauncher", "AgentBridge.Injector"];
    static readonly string[] TargetPinned = ["AgentBridge.Host"];
    static readonly string[] WithPinned =
    [
        "AgentBridge.App.Core with AgentBridge.App",
        "AgentBridge.Host.Core with AgentBridge.Host",
        "AgentBridge.Host.Delivery with AgentBridge.Host",
        "AgentBridge.HomeAssistant with AgentBridge.Host",
        "AgentBridge.HostLauncher with AgentBridge.Host",
        "AgentBridge.Hooks with AgentBridge.Hook",
        "AgentBridge.Local with AgentBridge.Host",
        "AgentBridge.Transport with AgentBridge.Host",
        "AgentBridge.Protocol with AgentBridge.Host",
        "AgentBridge.Roster with AgentBridge.Host",
        "AgentBridge.AgentEnvelope with AgentBridge.Host",
        "AgentBridge.FeedbackEnvelope with AgentBridge.App"
    ];

    // Components that ship outside src/.
    static readonly string[] OutsideSrc = ["pwa", "release-feed"];

    [Fact]
    public void TableCoversEveryComponentAndOnlyShrinks()
    {
        var root = RepoRoot();
        Assert.Empty(Check(File.ReadAllText(Path.Combine(root, Doc)), Components(root)));
    }

    [Fact]
    public void MissingRowFails()
    {
        var root = RepoRoot();
        var doc = string.Join('\n', File.ReadAllLines(Path.Combine(root, Doc)).Where(l => !l.StartsWith("| `AgentBridge.Hook` |", StringComparison.Ordinal)));
        Assert.Contains("no row: AgentBridge.Hook", Check(doc, Components(root)));
    }

    [Fact]
    public void NewRestartFails()
    {
        var root = RepoRoot();
        var doc = File.ReadAllText(Path.Combine(root, Doc)).Replace("| `AgentBridge.Hook` | exe, per call | no | no |", "| `AgentBridge.Hook` | exe, per call | yes | no |", StringComparison.Ordinal);
        Assert.Contains("restart now grew: AgentBridge.Hook", Check(doc, Components(root)));
    }

    [Theory]
    [InlineData(2, "restart now")]
    [InlineData(3, "target")]
    public void NewRestartDependencyFails(int column, string label)
    {
        var root = RepoRoot();
        var cells = new[] { "`AgentBridge.Hook`", "exe, per call", "no", "no" };
        cells[column] = "with AgentBridge.Host";
        var doc = File.ReadAllText(Path.Combine(root, Doc)).Replace(
            "| `AgentBridge.Hook` | exe, per call | no | no |",
            "| " + string.Join(" | ", cells) + " |", StringComparison.Ordinal);
        Assert.Contains($"{label} dependency grew: AgentBridge.Hook", Check(doc, Components(root)));
    }

    [Fact]
    public void StalePinFails()
    {
        var root = RepoRoot();
        var doc = File.ReadAllText(Path.Combine(root, Doc)).Replace("| `AgentBridge.Injector` | exe, per call | yes | no |", "| `AgentBridge.Injector` | exe, per call | no | no |", StringComparison.Ordinal);
        Assert.Contains("restart now pin stale: AgentBridge.Injector", Check(doc, Components(root)));
    }

    [Fact]
    public void UnknownRowAndBadValueFail()
    {
        var doc = "<!-- component-table:start -->\n| `A` | exe | maybe | no | x |\n| `Gone` | library | with Nope | with Nope | x |\n<!-- component-table:end -->";
        var errors = Check(doc, ["A"]);
        Assert.Contains("bad value: A maybe", errors);
        Assert.Contains("no component: Gone", errors);
        Assert.Contains("bad value: Gone with Nope", errors);
    }

    static string RepoRoot()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "AgentBridge.slnx"))) { root = Path.GetDirectoryName(root)!; }
        return root;
    }

    static IReadOnlyList<string> Components(string root) =>
        [.. Directory.GetDirectories(Path.Combine(root, "src")).Select(Path.GetFileName).OfType<string>(), .. OutsideSrc];

    static List<string> Check(string doc, IReadOnlyList<string> components)
    {
        var errors = new List<string>();
        var start = doc.IndexOf("<!-- component-table:start -->", StringComparison.Ordinal);
        var end = doc.IndexOf("<!-- component-table:end -->", StringComparison.Ordinal);
        if (start < 0 || end < start) { return ["no table markers"]; }
        var rows = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var line in doc[start..end].Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("| `", StringComparison.Ordinal)))
        {
            var cells = line.Trim('|').Split('|').Select(c => c.Trim()).ToArray();
            var name = cells[0].Trim('`');
            if (cells.Length != 5) { errors.Add($"bad row: {name}"); continue; }
            if (!rows.TryAdd(name, cells)) { errors.Add($"repeated row: {name}"); }
        }
        errors.AddRange(components.Where(c => !rows.ContainsKey(c)).Select(c => $"no row: {c}"));
        foreach (var (name, cells) in rows)
        {
            if (!components.Contains(name)) { errors.Add($"no component: {name}"); }
            foreach (var (value, label) in new[] { (cells[2], "restart now"), (cells[3], "target") })
            {
                var ok = value is "yes" or "no" || (value.StartsWith("with ", StringComparison.Ordinal) && rows.ContainsKey(value[5..]) && value[5..] != name);
                if (!ok) { errors.Add($"bad value: {name} {value}"); }
                if (value.StartsWith("with ", StringComparison.Ordinal) && !WithPinned.Contains($"{name} {value}"))
                    errors.Add($"{label} dependency grew: {name}");
            }
            if (cells[4].Length == 0) { errors.Add($"no reason: {name}"); }
            if (cells[3] == "yes" && cells[2] != "yes") { errors.Add($"target restarts more than today: {name}"); }
            if (cells[2] == "yes" && !RestartNowPinned.Contains(name)) { errors.Add($"restart now grew: {name}"); }
            if (cells[3] == "yes" && !TargetPinned.Contains(name)) { errors.Add($"target grew: {name}"); }
            if (cells[2] != "yes" && RestartNowPinned.Contains(name)) { errors.Add($"restart now pin stale: {name}"); }
            if (cells[3] != "yes" && TargetPinned.Contains(name)) { errors.Add($"target pin stale: {name}"); }
        }
        return errors;
    }
}
