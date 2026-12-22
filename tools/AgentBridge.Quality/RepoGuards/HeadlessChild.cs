using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

// A child the host or app starts must never open a console window (#1528): with
// UseShellExecute off, a console program still gets a window of its own (or a Windows
// Terminal tab) unless CreateNoWindow is set. A session's own console is started by
// WindowsAgentStarter (CreateProcess), deliberately visible, and is not a ProcessStartInfo.
// Moved from Host.Tests' HeadlessChildTests (#1538): the same disk walk of src/ (obj skipped), the same path:line.
static class HeadlessChild
{
    static readonly Regex Start = new(@"new\s+(System\.Diagnostics\.)?ProcessStartInfo\b", RegexOptions.CultureInvariant);
    static readonly Regex Launch = new(@"\bProcess(Launch)?\.Start\(|\.Start\(\)", RegexOptions.CultureInvariant);

    [RepoGuard("headless-child")]
    internal static IEnumerable<RepoGuardViolation> Run(string root)
    {
        root = Path.GetFullPath(root);
        var windowed = new List<RepoGuardViolation>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)) { continue; }
            var code = File.ReadAllText(file);
            foreach (Match site in Start.Matches(code))
            {
                // From the construction to the call that starts it.
                var end = Launch.Match(code, site.Index);
                var statement = code[site.Index..(end.Success ? end.Index : code.Length)];
                if (!statement.Contains("CreateNoWindow = true", StringComparison.Ordinal))
                {
                    var (path, line) = (Path.GetRelativePath(root, file), code[..site.Index].Count(c => c == '\n') + 1);
                    windowed.Add(new($"{path}:{line}", path.Replace('\\', '/'), line));
                }
            }
        }
        return windowed;
    }
}
