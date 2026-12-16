using System.Globalization;

namespace AgentBridge.Quality;

/// <summary>
/// The merge rule's rules that need only the diff, in CI's plan job, so a pull request learns of a size failure in a minute
/// rather than from merge-rule's status. The same config (the base's side, as merge-rule reads main's, so a pull request can't
/// loosen its own check) and the same evaluators (MergeRule.StaticRules) on the facts git gives as GitHub's compare would.
/// </summary>
static class MergeRuleStaticCommand
{
    const string Usage = """
          merge-rule-static --base REF --head REF [--pr N] [--head-sha SHA] [--config PATH]
              The merge rule's static rules on git diff BASE HEAD, with PATH
              (quality/merge-rule.yml) read at BASE: size_cap fails (exit 1) as
              merge-rule would, over soft is a notice; outcome_guard only warns, as
              the description, which merge-rule reads, can satisfy it.
        """;
    const string Title = "merge rule (static)";
    // GitHub's compare lists at most 300 files, and merge-rule counts 300 as incomplete.
    const int CompareFileCap = 300;

    [QualityCommand("merge-rule-static", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(Directory.GetCurrentDirectory(), args, output);

    internal static int Run(string repo, IReadOnlyList<string> args, TextWriter output)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i += 2)
            if (args[i] is not ("--base" or "--head" or "--pr" or "--head-sha" or "--config") || i + 1 == args.Count
                || args[i + 1].StartsWith('-') || !options.TryAdd(args[i], args[i + 1]))
                throw new ArgumentException($"Unexpected argument {args[i]}. Give --base REF and --head REF.");
        if (!options.TryGetValue("--base", out var @base) || !options.TryGetValue("--head", out var head))
            throw new ArgumentException("Give --base REF and --head REF.");
        var number = 0;
        if (options.TryGetValue("--pr", out var pr) && !(int.TryParse(pr, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0))
            throw new ArgumentException($"--pr {pr} isn't a pull request number.");
        var config = MergeRuleConfig.Parse(ChangedFiles.Git(repo, "show", $"{@base}:{options.GetValueOrDefault("--config", "quality/merge-rule.yml")}"));
        var headSha = options.GetValueOrDefault("--head-sha") ?? ChangedFiles.Git(repo, "rev-parse", "--verify", head + "^{commit}").Trim();
        var facts = Facts(repo, @base, head, number, headSha, config.Base);
        var (failures, notes, warnings) = Judge(config, facts);
        foreach (var failure in failures)
            output.WriteLine($"::error title={Title}::{failure}");
        foreach (var note in notes)
            output.WriteLine($"::notice title={Title}::{note}");
        foreach (var warning in warnings)
            output.WriteLine($"::warning title={Title}::{warning}");
        if (failures.Count > 0)
            return 1;
        output.WriteLine($"OK: the merge rule's static rules pass on {MergeRule.Short(headSha)} (size WHOLE={facts.Whole}, {facts.Files.Count} paths).");
        return 0;
    }

    /// <summary>What merge-rule would show for these facts' static rules: size_cap's failure (as its status opens with it) and note, and outcome_guard's failure as a warning.</summary>
    internal static (List<string> Failures, List<string> Notes, List<string> Warnings) Judge(MergeRuleConfig config, PullRequestFacts pr)
    {
        var (size, outcome) = MergeRule.StaticRules(config, pr, MergeRule.SensitiveFiles(config, pr.Files));
        return (size.Failure is { } f ? [MergeRule.Printable(MergeRule.Capitalize(f))] : [],
            size.Note is { } n ? [MergeRule.Printable(n)] : [],
            outcome is { } o ? [MergeRule.Printable($"{MergeRule.Capitalize(o)} (merge-rule reads the description; this step can't)")] : []);
    }

    /// <summary>
    /// The files and WHOLE as merge-rule reads them from GitHub's compare: renames detected, so a pure rename counts 0 and both
    /// paths are listed (new, then old); a binary file and a mode change count 0; 300 files or more is an incomplete list.
    /// </summary>
    internal static PullRequestFacts Facts(string repo, string @base, string head, int number, string headSha, string baseRef)
    {
        var fields = ChangedFiles.Git(repo, "diff", "--numstat", "-z", "-M", "--no-ext-diff", "--no-textconv", @base, head, "--").Split('\0');
        var files = new List<string>();
        long whole = 0;
        var entries = 0;
        for (var i = 0; i < fields.Length; i++)
        {
            if (fields[i].Length == 0)
                continue;
            var parts = fields[i].Split('\t', 3);
            if (parts.Length != 3 || (parts[2].Length == 0 && i + 2 >= fields.Length))
                throw new InvalidDataException($"git diff --numstat gave an unreadable line: {MergeRule.Printable(fields[i])}");
            entries++;
            whole += Lines(parts[0]) + Lines(parts[1]);
            if (parts[2].Length > 0)
                files.Add(parts[2]);
            else
            {
                files.Add(fields[i + 2]);
                files.Add(fields[i + 1]);
                i += 2;
            }
        }
        var complete = entries < CompareFileCap;
        return new PullRequestFacts(number, "OPEN", false, baseRef, headSha, [], files, complete, [], [], null, null) { Whole = complete ? whole : null };

        static long Lines(string count) => count == "-" ? 0 : long.Parse(count, NumberStyles.None, CultureInfo.InvariantCulture);
    }
}
