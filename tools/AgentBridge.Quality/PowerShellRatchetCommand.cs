using System.Globalization;

namespace AgentBridge.Quality;

static class PowerShellRatchetCommand
{
    const string CeilingPath = "quality/powershell-ceiling.txt";
    internal const string Usage = """
          powershell-ratchet [--base REF] [--repo DIR]
              Check indexed .ps1 paths against quality/powershell-ceiling.txt.
              Stage deletions and lower the one-line ceiling in the same change.
              The ceiling cannot exceed the merge-base limit (default: origin/main).
              Reads local git/files only; never fetches, writes or changes required checks.
              Exit 0 = valid, 1 = ratchet/input evidence failure, 2 = invalid arguments.
        """;

    [QualityCommand("powershell-ratchet", Usage)]
    internal static int Run(IReadOnlyList<string> args, TextWriter output) =>
        Run(args, output, ChangedFiles.Git, File.ReadAllText);

    internal static int Run(IReadOnlyList<string> args, TextWriter output,
        Func<string, string[], string> git, Func<string, string> readFile)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i += 2)
        {
            if (i + 1 == args.Count || args[i] is not ("--base" or "--repo") ||
                string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith('-') ||
                !options.TryAdd(args[i], args[i + 1]))
            {
                output.WriteLine("powershell-ratchet: expected [--base REF] [--repo DIR]; use --help.");
                return 2;
            }
        }
        try
        {
            var root = git(options.GetValueOrDefault("--repo") ?? Directory.GetCurrentDirectory(),
                ["rev-parse", "--show-toplevel"]).Trim();
            var tracked = Paths(git(root, ["ls-files", "-z"]));
            if (!tracked.Contains(CeilingPath, StringComparer.Ordinal))
                throw new FormatException($"powershell-ratchet: {CeilingPath} must be tracked.");
            var ceiling = ParseCeiling(readFile(Path.Combine(root, "quality", "powershell-ceiling.txt")));
            var mergeBase = git(root, ["merge-base", "--", options.GetValueOrDefault("--base") ?? "origin/main", "HEAD"]).Trim();
            var baseline = Paths(git(root, ["ls-tree", "-r", "--name-only", "-z", mergeBase]));
            var baseCount = CountScripts(baseline);
            // The first ratchet commit has no base ceiling yet; its tracked count still binds.
            var baseLimit = baseline.Contains(CeilingPath, StringComparer.Ordinal)
                ? Math.Min(baseCount, ParseCeiling(git(root, ["show", $"{mergeBase}:{CeilingPath}"])))
                : baseCount;
            var count = CountScripts(tracked);
            if (count > ceiling)
                throw new FormatException($"powershell-ratchet: tracked .ps1 count {count} exceeds ceiling {ceiling}.");
            if (ceiling > baseLimit)
                throw new FormatException($"powershell-ratchet: ceiling {ceiling} exceeds base limit {baseLimit}.");
            if (count < ceiling)
                throw new FormatException($"powershell-ratchet: tracked .ps1 count {count}; lower the ceiling to {count} in the same change.");
            output.WriteLine($"powershell-ratchet: tracked .ps1 count {count}, ceiling {ceiling}, base limit {baseLimit} ({mergeBase}).");
            return 0;
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            output.WriteLine($"powershell-ratchet: {e.Message}");
            return 1;
        }
    }

    static string[] Paths(string text) =>
        text.Split('\0', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToArray();

    static int CountScripts(IEnumerable<string> paths) =>
        paths.Count(path => path.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase));

    static int ParseCeiling(string text)
    {
        var number = text.EndsWith("\r\n", StringComparison.Ordinal) ? text[..^2]
            : text.EndsWith('\n') ? text[..^1] : text;
        if (!int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var ceiling))
            throw new FormatException($"{CeilingPath} must contain one nonnegative integer line.");
        return ceiling;
    }
}
