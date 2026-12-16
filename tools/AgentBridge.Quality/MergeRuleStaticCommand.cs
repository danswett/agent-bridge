using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

/// <summary>
/// The merge rule's rules that need only the diff, in CI's plan job, so a pull request learns of a size failure in a minute rather
/// than from merge-rule's status. The facts are merge-rule's own: main's current quality/merge-rule.yml (never the PR's tree, so a
/// pull request can't loosen its own check, and a grant that lands on main counts on a rerun) and GitHub's compare of main...head,
/// read by MergeRuleCommand.CompareFiles, with the evaluators MergeRule.StaticRules. A failed read only warns: merge-rule stays the gate.
/// </summary>
static class MergeRuleStaticCommand
{
    const string Usage = """
          merge-rule-static --repository OWNER/REPO --pr N --head-sha SHA
              The merge rule's static rules on GitHub's compare of main...SHA, with
              main's quality/merge-rule.yml: size_cap fails (exit 1) as merge-rule
              would, over soft is a notice; outcome_guard only warns, as the
              description, which merge-rule reads, can satisfy it. A read that fails
              warns and exits 0.
        """;
    const string Title = "merge rule (static)";

    [QualityCommand("merge-rule-static", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output, GhCli.Instance);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, IGitHub github)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        if (args is not ["--repository", var slug, "--pr", var pr, "--head-sha", var head]
            || !Regex.IsMatch(slug, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z")
            || !int.TryParse(pr, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0
            || !Regex.IsMatch(head, @"\A[0-9a-fA-F]{40}\z"))
            throw new ArgumentException("Give --repository OWNER/REPO --pr N --head-sha SHA (40 hex).");
        PullRequestFacts facts;
        MergeRuleConfig config;
        try
        {
            using (var file = github.Rest($"repos/{slug}/contents/quality/merge-rule.yml?ref=main"))
                config = MergeRuleConfig.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(file.RootElement.GetProperty("content").GetString()!)));
            using var compare = github.Rest(MergeRuleCommand.ComparePath(slug, config.Base, head));
            var (files, complete, whole) = MergeRuleCommand.CompareFiles(compare.RootElement);
            facts = new PullRequestFacts(number, "OPEN", false, config.Base, head, [], files, complete, [], [], null, null) { Whole = whole };
        }
        catch (Exception e) when (e is InvalidOperationException or JsonException or FormatException or KeyNotFoundException or YamlDotNet.Core.YamlException
            or System.ComponentModel.Win32Exception)
        {
            output.WriteLine($"::warning title={Title}::Couldn't read main's merge rule or the compare, so this step judged nothing; merge-rule still does: {MergeRule.Printable(e.Message)}");
            return 0;
        }
        var (failures, notes, warnings) = Judge(config, facts);
        foreach (var failure in failures)
            output.WriteLine($"::error title={Title}::{failure}");
        foreach (var note in notes)
            output.WriteLine($"::notice title={Title}::{note}");
        foreach (var warning in warnings)
            output.WriteLine($"::warning title={Title}::{warning}");
        if (failures.Count > 0)
            return 1;
        output.WriteLine($"OK: the merge rule's static rules pass on {MergeRule.Short(head)} (size WHOLE={facts.Whole}, {facts.Files.Count} paths).");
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
}
