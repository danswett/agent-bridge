using System.Text.RegularExpressions;

namespace AgentBridge.Quality.Tests;

// #2925: design canvas mocks name no real machine; a mock uses a neutral name ("Desktop"). Embedded images
// (data: URIs) are skipped, since base64 can spell anything.
public class CanvasMachineNameGuardTests
{
    static readonly Regex MachineName = new(@"VM[1-9]|DSWETT-|dswett-arm|ARM8", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    static readonly Regex DataUri = new(@"data:[^""')\s]+", RegexOptions.CultureInvariant);

    [Fact]
    public void Canvas_mocks_name_no_real_machine()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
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
}
