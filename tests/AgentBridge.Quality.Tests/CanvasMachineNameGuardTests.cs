using System.Text.RegularExpressions;

namespace AgentBridge.Quality.Tests;

// #2925: design canvas mocks name no real machine; a mock uses a neutral name ("Desktop"). Embedded images
// (data: URIs) are skipped, since base64 can spell anything.
public class CanvasMachineNameGuardTests
{
    static readonly Regex MachineName = new(@"VM[1-9]|DSWET[T]-|AR[M]8", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    static readonly Regex DataUri = new(@"data:[^""')\s]+", RegexOptions.CultureInvariant);

    [Fact]
    public void Canvas_mocks_name_no_real_machine()
    {
        var root = Root();
        var hits = Directory.EnumerateFiles(Path.Combine(root, "design", "canvas"), "*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .SelectMany(file => File.ReadAllLines(Path.Combine(root, file))
                .Select((line, i) => (file, line: i + 1, text: DataUri.Replace(line, "")))
                .Where(l => MachineName.IsMatch(l.text)))
            .Select(h => $"{h.file}:{h.line}: {MachineName.Match(h.text).Value}")
            .ToList();

        Assert.True(hits.Count == 0, "machine names in design canvas mocks (#2925):\n" + string.Join("\n", hits));
    }

    // quality-tool has no canvas triggers, so only a focused suite runs this guard on a canvas-only change.
    [Theory]
    [InlineData("design/canvas/sessions.html")]
    [InlineData("design/canvas/state.json")]
    public void A_canvas_change_selects_this_guard(string file)
    {
        var root = Root();
        var selector = new Selector(Catalog.Load(Path.Combine(root, "quality", "catalog.yml")), ProjectGraph.Load(root));

        Assert.Contains(selector.Select([file], ring: 1).Suites, s => s.Suite.Command?.Contains("FullyQualifiedName~CanvasMachineNameGuardTests", StringComparison.Ordinal) == true);
    }

    static string Root()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "AgentBridge.slnx"))) { root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No AgentBridge.slnx above the test's output."); }
        return root;
    }
}
