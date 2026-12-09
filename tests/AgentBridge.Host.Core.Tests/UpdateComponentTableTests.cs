using Xunit;

// The update component table (docs/design/no-restart-update-architecture.md §6, #6371): every
// shipped component has a row, and the set of components an update restarts may only shrink.
public sealed class UpdateComponentTableTests
{
    const string Doc = "docs/design/no-restart-update-architecture.md";

    // Shrink only: a slice that removes a restart removes it here in the same PR. Never add one.
    static readonly string[] RestartNowPinned = ["AgentBridge.App", "AgentBridge.Host", "AgentBridge.HostLauncher", "AgentBridge.Injector"];
    static readonly string[] TargetPinned = ["AgentBridge.Host"];
    static readonly (string Name, string Now, string Target)[] WithPinned =
    [
        ("AgentBridge.App.Core", "with AgentBridge.App", "with AgentBridge.App"),
        ("AgentBridge.Host.Core", "with AgentBridge.Host", "with AgentBridge.Host"),
        ("AgentBridge.Host.Delivery", "with AgentBridge.Host", "with AgentBridge.Host"),
        ("AgentBridge.HomeAssistant", "with AgentBridge.Host", "with AgentBridge.Host"),
        ("AgentBridge.HostLauncher", "yes", "with AgentBridge.Host"),
        ("AgentBridge.Hooks", "with AgentBridge.Hook", "with AgentBridge.Hook"),
        ("AgentBridge.Local", "with AgentBridge.Host", "with AgentBridge.Host"),
        ("AgentBridge.Transport", "with AgentBridge.Host", "with AgentBridge.Host"),
        ("AgentBridge.Protocol", "with AgentBridge.Host", "with AgentBridge.Host"),
        ("AgentBridge.Roster", "with AgentBridge.Host", "with AgentBridge.Host"),
        ("AgentBridge.AgentEnvelope", "with AgentBridge.Host", "with AgentBridge.Host"),
        ("AgentBridge.FeedbackEnvelope", "with AgentBridge.App", "with AgentBridge.App")
    ];

    // Components that ship outside src/.
    static readonly string[] OutsideSrc = ["pwa", "release-feed"];

    [Fact]
    public void TableCoversEveryComponentAndOnlyShrinks()
    {
        var root = RepoRoot();
        Assert.Empty(Check(File.ReadAllText(Path.Combine(root, Doc)), Components(root)));
    }

    [Theory]
    [InlineData("AgentBridge.Hook", null)]
    [InlineData("AgentBridge.Injector", "restart now")]
    [InlineData("AgentBridge.Host", "target")]
    public void MissingRowFails(string component, string? pin)
    {
        var root = RepoRoot();
        var doc = string.Join('\n', File.ReadAllLines(Path.Combine(root, Doc)).Where(l => !l.StartsWith($"| `{component}` |", StringComparison.Ordinal)));
        Assert.Contains($"no row: {component}", Check(doc, Components(root)));
        if (pin is not null)
            Assert.Contains($"{pin} pin stale: {component}", Check(doc, Components(root).Where(c => c != component).ToArray()));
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

    [Theory]
    [InlineData(2, "restart now")]
    [InlineData(3, "target")]
    public void DependencyShrinkRequiresRetiringItsColumnPinAndCannotRegrow(int column, string label)
    {
        var root = RepoRoot();
        var original = File.ReadAllText(Path.Combine(root, Doc));
        var cells = new[] { "`AgentBridge.Host.Delivery`", "library", "with AgentBridge.Host", "with AgentBridge.Host" };
        cells[column] = "no";
        var shrunk = original.Replace(
            "| `AgentBridge.Host.Delivery` | library | with AgentBridge.Host | with AgentBridge.Host |",
            "| " + string.Join(" | ", cells) + " |", StringComparison.Ordinal);
        Assert.Contains($"{label} dependency pin stale: AgentBridge.Host.Delivery", Check(shrunk, Components(root)));
        var retired = WithPinned.Select(p => p.Name != "AgentBridge.Host.Delivery" ? p :
            (p.Name, column == 2 ? "no" : p.Now, column == 3 ? "no" : p.Target)).ToArray();
        Assert.Empty(Check(shrunk, Components(root), retired));
        Assert.Contains($"{label} dependency grew: AgentBridge.Host.Delivery", Check(original, Components(root), retired));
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

    static List<string> Check(string doc, IReadOnlyList<string> components,
        IReadOnlyList<(string Name, string Now, string Target)>? dependencies = null)
    {
        dependencies ??= WithPinned;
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
            var pin = dependencies.FirstOrDefault(p => p.Name == name);
            foreach (var (value, label, expected) in new[] { (cells[2], "restart now", pin.Now), (cells[3], "target", pin.Target) })
            {
                var ok = value is "yes" or "no" || (value.StartsWith("with ", StringComparison.Ordinal) && rows.ContainsKey(value[5..]) && value[5..] != name);
                if (!ok) { errors.Add($"bad value: {name} {value}"); }
                if (value.StartsWith("with ", StringComparison.Ordinal) && value != expected)
                    errors.Add($"{label} dependency grew: {name}");
                if (expected?.StartsWith("with ", StringComparison.Ordinal) == true && value != expected)
                    errors.Add($"{label} dependency pin stale: {name}");
            }
            if (cells[4].Length == 0) { errors.Add($"no reason: {name}"); }
            if (cells[3] == "yes" && cells[2] != "yes") { errors.Add($"target restarts more than today: {name}"); }
            if (cells[2] == "yes" && !RestartNowPinned.Contains(name)) { errors.Add($"restart now grew: {name}"); }
            if (cells[3] == "yes" && !TargetPinned.Contains(name)) { errors.Add($"target grew: {name}"); }
            if (cells[2] != "yes" && RestartNowPinned.Contains(name)) { errors.Add($"restart now pin stale: {name}"); }
            if (cells[3] != "yes" && TargetPinned.Contains(name)) { errors.Add($"target pin stale: {name}"); }
        }
        errors.AddRange(RestartNowPinned.Where(n => !rows.ContainsKey(n)).Select(n => $"restart now pin stale: {n}"));
        errors.AddRange(TargetPinned.Where(n => !rows.ContainsKey(n)).Select(n => $"target pin stale: {n}"));
        errors.AddRange(dependencies.Where(p => !rows.ContainsKey(p.Name)).Select(p => $"dependency pin stale: {p.Name}"));
        return errors;
    }
}
