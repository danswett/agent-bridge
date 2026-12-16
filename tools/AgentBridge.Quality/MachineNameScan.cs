using System.Diagnostics;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

/// <summary>
/// Fleet machine names in a change, caught at plan time (owner, Dec 15: four armed PRs sat red on the machine-name tests,
/// which only product shards run, and main push CI doesn't select them). The plan job scans the lines a change adds
/// with the same two rules as <c>MachineNameScanTests</c> (the whole repository, outside fixtures and the areas not yet
/// cleaned) and Protocol.Tests' <c>NeutralMachineNameTests</c> (the app, host, core and protocol tests), and fails with
/// each file:line. Those tests stay the backstop; a diff git can't produce warns and passes.
/// </summary>
static class MachineNameScan
{
    const string Usage = """
          machine-name-scan --base REF --head REF
              Fail when a line the change adds names a fleet machine (MachineNameScanTests'
              and NeutralMachineNameTests' rules), with a GitHub error per file:line.
        """;
    /// <summary>MachineNameScanTests' shapes: a numbered VM (also inside an underscore slug), the owner's name as a prefix, or the desktop's full hostname (Chief m285: full hostnames only, so the bracket keeps this line from naming it).</summary>
    internal static readonly Regex RepoNames = new(@"(?<![a-z0-9])vm[1-9]\d*(?![a-z0-9])|\bdswett-[a-z0-9]|\bdasdes[k]\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    /// <summary>Areas a later #2643 slice still has to clean; the list only shrinks (MachineNameScanTests).</summary>
    internal static readonly string[] NotYetCleaned = ["design/", "docs/design/", "pwa/", "tools/ha-contract/"];
    /// <summary>NeutralMachineNameTests' pattern, spelled as it is there.</summary>
    internal const string NeutralPattern = @"V[M][1-9]|DSWET[T]-|CP[C]-|AR[M]8|dswett_dev_v[m]";
    static readonly Regex NeutralNames = new(NeutralPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly string[] NeutralProjects = ["App", "Host", "Host.Core", "Protocol"];
    internal const string NeutralSpike = "spikes/s4-relay/js/test-sw.mjs";

    [QualityCommand("machine-name-scan", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output, Diff);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<string, string, string?> diff)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        if (args is not ["--base", var from, "--head", var to] || from.StartsWith('-') || to.StartsWith('-'))
        { output.WriteLine("machine-name-scan: expected --base REF --head REF."); return 2; }
        if (diff(from, to) is not { } text)
        {
            output.WriteLine($"::warning title=machine names::couldn't diff {from}..{to}, so this change wasn't scanned; the machine-name tests still run");
            return 0;
        }
        var hits = Added(text).Where(line => Names(line.Path, line.Text)).ToList();
        foreach (var (path, number, _) in hits)
            output.WriteLine($"::error file={path},line={number},title=machine name::{path}:{number} names a fleet machine. Write 'one VM', 'the sender' or a synthetic name ('Office', 'Lab', vm0X in fixtures).");
        output.WriteLine(hits.Count == 0 ? "No fleet machine names in the lines this change adds."
            : $"{hits.Count} added line(s) name a fleet machine (MachineNameScanTests / NeutralMachineNameTests would fail).");
        return hits.Count == 0 ? 0 : 1;
    }

    /// <summary>Whether a line at this path breaks either rule.</summary>
    internal static bool Names(string path, string text) =>
        (RepoNames.IsMatch(text) && !path.Split('/').Any(part => part.Equals("fixtures", StringComparison.OrdinalIgnoreCase))
            && !NotYetCleaned.Any(area => path.StartsWith(area, StringComparison.Ordinal)))
        || (Neutral(path) && NeutralNames.IsMatch(text));

    static bool Neutral(string path) => path == NeutralSpike || path.EndsWith(".cs", StringComparison.Ordinal)
        && NeutralProjects.Any(project => path.StartsWith($"tests/AgentBridge.{project}.Tests/", StringComparison.Ordinal)
            && !path[$"tests/AgentBridge.{project}.Tests/".Length..].Split('/').Any(part => part is "bin" or "obj"));

    /// <summary>The lines a unified diff with no context (-U0) adds, with their paths and new line numbers.</summary>
    internal static IEnumerable<(string Path, int Number, string Text)> Added(string diff)
    {
        string? path = null;
        var number = 0;
        // File headers come only between "diff --git" and a file's first hunk: inside a hunk, "+++ x" is an added "++ x".
        var header = false;
        foreach (var raw in diff.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("diff --git ", StringComparison.Ordinal)) { header = true; path = null; number = 0; continue; }
            if (header && line.StartsWith("+++ ", StringComparison.Ordinal))
            {
                path = NewPath(line[4..]);
                continue;
            }
            if (header && !line.StartsWith("@@ ", StringComparison.Ordinal)) continue;
            if (line.StartsWith("@@ ", StringComparison.Ordinal))
            {
                var hunk = Regex.Match(line, @"^@@ -\d+(?:,\d+)? \+(\d+)(?:,\d+)? @@");
                number = hunk.Success ? int.Parse(hunk.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
                header = false;
                continue;
            }
            if (path is null || number == 0) continue;
            if (line.StartsWith('+')) yield return (path, number++, line[1..]);
            else if (line.StartsWith(' ')) number++;
        }
    }

    // A "+++" header's path: git C-quotes one with a tab, quote, backslash or control character ("b/a\tb.cs", octal for other
    // bytes even with core.quotePath=false), and follows an unquoted one that has a space with a tab.
    internal static string? NewPath(string header)
    {
        if (header.StartsWith('"'))
        {
            if (!header.EndsWith('"') || header.Length < 2) return null;
            var bytes = new List<byte>();
            var body = header[1..^1];
            for (var i = 0; i < body.Length; i++)
            {
                if (body[i] != '\\')
                {
                    var length = char.IsHighSurrogate(body[i]) && i + 1 < body.Length ? 2 : 1;
                    bytes.AddRange(System.Text.Encoding.UTF8.GetBytes(body.Substring(i, length)));
                    i += length - 1;
                    continue;
                }
                if (++i == body.Length) return null;
                var c = body[i];
                if (i + 2 < body.Length && body.Substring(i, 3).All(d => d is >= '0' and <= '7'))
                {
                    bytes.Add(Convert.ToByte(body.Substring(i, 3), 8));
                    i += 2;
                    continue;
                }
                bytes.Add(c switch { 'a' => 7, 'b' => 8, 't' => 9, 'n' => 10, 'v' => 11, 'f' => 12, 'r' => 13, '"' => 34, '\\' => 92, _ => (byte)c });
            }
            header = System.Text.Encoding.UTF8.GetString(bytes.ToArray());
        }
        else if (header.EndsWith('\t')) header = header[..^1];
        return header.StartsWith("b/", StringComparison.Ordinal) ? header[2..] : null;
    }

    static string? Diff(string from, string to)
    {
        var start = new ProcessStartInfo("git") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        foreach (var arg in new[] { "-c", "core.quotePath=false", "diff", "-U0", "--no-color", "--no-renames", "--no-ext-diff", from, to, "--" })
            start.ArgumentList.Add(arg);
        try
        {
            using var git = Process.Start(start);
            if (git is null) return null;
            var stderr = git.StandardError.ReadToEndAsync();
            var text = git.StandardOutput.ReadToEnd();
            git.WaitForExit();
            _ = stderr.Result;
            return git.ExitCode == 0 ? text : null;
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }
}
