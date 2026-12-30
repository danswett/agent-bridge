using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

// Copy in the Windows app, the host and its launcher that names the product (old or new) or the
// host service by hand, rather than through Product and the brand token: what a rename would miss (#537). The
// bundled fonts' family names (Slipgates Sans and Mono) are the fonts', not the product's. Comments may name it; the
// generated design resources name the bundled font, which is the design's to rename (#544).
// ScriptTaskPlan.Folder's scheduled-script task folder is an identifier, not copy.
// Moved from App.Tests' AppBrandTests (#636, #4638): the same disk walk, the same path:line: code.
static class AppBrand
{
    static readonly Regex Literal = new("\"[^\"\\r\\n]*(Agent Bridge|Bridge Host|Slipgates(?! ?(Sans|Mono)))[^\"\\r\\n]*\"");
    static readonly string[] Projects = ["AgentBridge.App", "AgentBridge.App.Core", "AgentBridge.Host", "AgentBridge.Host.Core", "AgentBridge.Host.Delivery", "AgentBridge.HostLauncher", "AgentBridge.Local"];

    [RepoGuard("app-brand")]
    internal static IEnumerable<RepoGuardViolation> Run(string root)
    {
        root = Path.GetFullPath(root);
        var generated = Path.Combine("src", "AgentBridge.App", "Design") + Path.DirectorySeparatorChar;
        List<RepoGuardViolation> typed = [];
        foreach (var project in Projects)
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src", project), "*.*", SearchOption.AllDirectories)
                .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".xaml", StringComparison.Ordinal)))
            {
                var relative = Path.GetRelativePath(root, file);
                if (relative.StartsWith(generated, StringComparison.Ordinal) || relative.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") || relative.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")) { continue; }
                var lines = File.ReadAllLines(file);
                for (var i = 0; i < lines.Length; i++)
                {
                    var code = lines[i].TrimStart();
                    if (code.StartsWith("//", StringComparison.Ordinal) || code.StartsWith("<!--", StringComparison.Ordinal)) { continue; }
                    if (relative == Path.Combine("src", "AgentBridge.Local", "ScriptTaskPlan.cs")
                        && code.TrimEnd() == """public const string Folder = @"\Slipgates\";""") { continue; }
                    if (Literal.IsMatch(code)) { typed.Add(new($"{relative}:{i + 1}: {code}", relative.Replace('\\', '/'), i + 1)); }
                }
            }
        }
        return typed;
    }
}
