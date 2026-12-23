using System.Text.RegularExpressions;

namespace AgentBridge.Quality.Tests;

// #2925: docs name no real machine; machines come only from the relay roster, and an example uses a neutral name
// ("Desktop", "a build VM"). Protocol vectors and examples are fixtures and stay as they are.
public class DocsMachineNameGuardTests
{
    static readonly string[] Excluded = ["docs/protocol/vectors/", "docs/protocol/examples/"];

    static readonly Regex MachineName = new(@"VM[1-9]|DSWETT-|dswett-arm|ARM8", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [Fact]
    public void Docs_name_no_real_machine()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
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
}
