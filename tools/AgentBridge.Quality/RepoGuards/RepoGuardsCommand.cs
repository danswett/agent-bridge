using System.Diagnostics;
using System.Reflection;

namespace AgentBridge.Quality;

[AttributeUsage(AttributeTargets.Method)]
sealed class RepoGuardAttribute(string name) : Attribute { public string Name { get; } = name; }

sealed record RepoGuardViolation(string Text, string? File = null, int? Line = null); // File and Line, when known, place the annotation.

// Native repository guards, run by ci.yml's plan job (quality/README.md, "Repository guards"): working-tree checks moved out of the product shards so they
// fail in seconds. A guard is one file here: a static method (root -> violations) marked [RepoGuard("name")]; its xUnit class is a thin backstop.
static class RepoGuardsCommand
{
    internal const string Usage = """
          repo-guards [--guard NAME ...] [--root DIR]
              Run the repository guards (all, or each NAME) over the working tree: one ::error annotation per violation,
              one OK line per passing guard. Exit 1 when any guard fails.
        """;

    // Every [RepoGuard] method of this assembly, by name; a duplicate name fails the command, never shadows a guard.
    internal static readonly (string Name, Func<string, IEnumerable<RepoGuardViolation>> Run)[] All = typeof(RepoGuardsCommand).Assembly.GetTypes()
        .SelectMany(type => type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        .Select(method => (Method: method, Guard: method.GetCustomAttribute<RepoGuardAttribute>()))
        .Where(item => item.Guard is not null)
        .ToDictionary(item => item.Guard!.Name, item => item.Method.CreateDelegate<Func<string, IEnumerable<RepoGuardViolation>>>(), StringComparer.Ordinal)
        .OrderBy(item => item.Key, StringComparer.Ordinal).Select(item => (item.Key, item.Value)).ToArray();

    [QualityCommand("repo-guards", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output, All);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, IReadOnlyList<(string Name, Func<string, IEnumerable<RepoGuardViolation>> Run)> guards)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        var (names, root) = (new List<string>(), (string?)null);
        for (var i = 0; i < args.Count; i++)
            if (args[i] is not ("--guard" or "--root") || i + 1 == args.Count) { throw new ArgumentException("repo-guards: invalid options."); }
            else if (args[i] == "--guard") { names.Add(args[++i]); } else { root = args[++i]; }
        if (names.FirstOrDefault(name => guards.All(guard => guard.Name != name)) is { } unknown)
            throw new ArgumentException($"repo-guards: no guard {unknown} (guards: {string.Join(", ", guards.Select(guard => guard.Name))}).");
        root = ChangedFiles.RepoRoot(Path.GetFullPath(root ?? Directory.GetCurrentDirectory()));
        if (guards.Count == 0) { output.WriteLine("no repository guards registered"); return 0; }
        var failed = 0;
        foreach (var (name, run) in guards.Where(guard => names.Count == 0 || names.Contains(guard.Name)))
        {
            var (watch, violations) = (Stopwatch.StartNew(), run(root).ToArray());
            foreach (var v in violations)
                output.WriteLine($"::error {(v.File is null ? "" : $"file={Property(v.File)},")}{(v.Line is { } line ? $"line={line}," : "")}title={Property(name)}::{Data(v.Text)}");
            if (violations.Length == 0) { output.WriteLine($"OK {name} ({watch.Elapsed.TotalSeconds:0.0} s)"); } else { failed++; }
        }
        if (failed > 0) { output.WriteLine($"{failed} repository guard(s) failed."); }
        return failed == 0 ? 0 : 1;
    }

    // GitHub's workflow-command escaping: data escapes %, CR and LF; a property also : and ,.
    static string Data(string text) => text.Replace("%", "%25").Replace("\r", "%0D").Replace("\n", "%0A");
    static string Property(string text) => Data(text).Replace(":", "%3A").Replace(",", "%2C");
}
