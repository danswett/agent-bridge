using System.Text.RegularExpressions;

namespace AgentBridge.Quality.Tests;

// #2925: docs name no real machine; machines come only from the relay roster, and an example uses a neutral name
// ("Desktop", "a build VM"). Protocol vectors and examples are fixtures and stay as they are.
public class DocsMachineNameGuardTests
{
    static readonly string[] Excluded = ["docs/protocol/vectors/", "docs/protocol/examples/"];

    static readonly Regex MachineName = new(@"VM[1-9]|DSWET[T]-|AR[M]8", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [Fact]
    public void Docs_name_no_real_machine()
    {
        var root = Root();
        var files = Directory.EnumerateFiles(Path.Combine(root, "docs"), "*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .Where(f => !Excluded.Any(f.StartsWith))
            .Append("quality/README.md");

        var hits = files.SelectMany(file => File.ReadAllLines(Path.Combine(root, file))
                .Select((line, i) => (file, line: i + 1, text: line))
                .Where(l => MachineName.IsMatch(l.text)))
            .Select(h => $"{h.file}:{h.line}: {h.text.Trim()}")
            .ToList();

        Assert.True(hits.Count == 0, "machine names in docs (#2925):\n" + string.Join("\n", hits));
    }

    // Docs Markdown and HTML are no_test_paths, so only a focused suite runs this guard on a docs-only change.
    [Theory]
    [InlineData("docs/design/ui.md")]
    [InlineData("docs/design/mock.html")]
    [InlineData("docs/guide.md")]
    public void A_docs_change_selects_this_guard(string file)
    {
        var root = Root();
        var selector = new Selector(Catalog.Load(Path.Combine(root, "quality", "catalog.yml")), ProjectGraph.Load(root));

        Assert.Contains(selector.Select([file], ring: 1).Suites, s => s.Suite.Command?.Contains("FullyQualifiedName~DocsMachineNameGuardTests", StringComparison.Ordinal) == true);
    }

    static string Root()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "AgentBridge.slnx"))) { root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No AgentBridge.slnx above the test's output."); }
        return root;
    }
}
