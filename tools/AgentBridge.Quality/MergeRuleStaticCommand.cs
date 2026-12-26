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
/// A stack layer (--base-ref names another pull request's branch, not main) is measured on that branch...head, its own change:
/// main...head counts every layer under it, so the plan job failed on size and no shard of a layer ever ran (Dec 18: 142 layers
/// open, #8204 a 294-line layer read as WHOLE=714). Nothing judges a layer's size after this step, so there a failed read fails.
/// </summary>
static class MergeRuleStaticCommand
{
    const string Usage = """
          merge-rule-static --repository OWNER/REPO --pr N --head-sha SHA [--base-ref BRANCH]
              The merge rule's static rules on GitHub's compare of main...SHA (or
              BRANCH...SHA for a stack layer, whose base is BRANCH, not main), with
              main's quality/merge-rule.yml: size_cap fails (exit 1) as merge-rule
              would, over soft is a notice; outcome_guard only warns, as the
              description, which merge-rule reads, can satisfy it. A read that fails
              warns and exits 0; for a stack layer it fails (exit 1).
        """;
    const string Title = "merge rule (static)";

    [QualityCommand("merge-rule-static", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output, GhCli.Instance);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, IGitHub github)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        var (slug, pr, head, baseRef) = args switch
        {
            ["--repository", var s, "--pr", var p, "--head-sha", var h] => (s, p, h, ""),
            ["--repository", var s, "--pr", var p, "--head-sha", var h, "--base-ref", var b] => (s, p, h, b),
            _ => (null, null, null, null),
        };
        // An empty --base-ref is main's. A branch name only: it goes into the compare's path.
        if (slug is null || pr is null || head is null || baseRef is null
            || !Regex.IsMatch(slug, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z")
            || !int.TryParse(pr, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0
            || !Regex.IsMatch(head, @"\A[0-9a-fA-F]{40}\z")
            || baseRef.Length > 0 && (!Regex.IsMatch(baseRef, @"\A[A-Za-z0-9_][A-Za-z0-9_./-]{0,199}\z") || baseRef.Contains("..", StringComparison.Ordinal)))
            throw new ArgumentException("Give --repository OWNER/REPO --pr N --head-sha SHA (40 hex) [--base-ref BRANCH].");
        PullRequestFacts facts;
        MergeRuleConfig? config = null;
        var from = "";
        try
        {
            using (var file = github.Rest($"repos/{slug}/contents/quality/merge-rule.yml?ref=main"))
                config = MergeRuleConfig.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(file.RootElement.GetProperty("content").GetString()!)));
            from = baseRef.Length > 0 ? baseRef : config.Base;
            using var compare = github.Rest(MergeRuleCommand.ComparePath(slug, from, head));
            var (files, complete, whole) = MergeRuleCommand.CompareFiles(compare.RootElement);
            facts = new PullRequestFacts(number, "OPEN", false, config.Base, head, [], files, complete, [], [], null, null) { Whole = whole };
        }
        catch (Exception e) when (e is InvalidOperationException or JsonException or FormatException or KeyNotFoundException or YamlDotNet.Core.YamlException
            or System.ComponentModel.Win32Exception)
        {
            // Into main, merge-rule judges the size again, so this only warns. A layer has no later judge: it fails here.
            if (baseRef.Length > 0 && baseRef != (config?.Base ?? "main"))
            {
                output.WriteLine($"::error title={Title}::Couldn't read main's merge rule or the compare of {MergeRule.Printable(baseRef)}...head, and nothing else judges a stack layer's size: {MergeRule.Printable(e.Message)}");
                return 1;
            }
            output.WriteLine($"::warning title={Title}::Couldn't read main's merge rule or the compare, so this step judged nothing; merge-rule still does: {MergeRule.Printable(e.Message)}");
            return 0;
        }
        var layer = from == config.Base ? "" : $"measured as a stack layer on {MergeRule.Printable(from)}...head";
        if (layer.Length > 0) output.WriteLine($"::notice title={Title}::This pull request is into {MergeRule.Printable(from)}, not {config.Base}: its size is {layer}.");
        var (failures, notes, warnings) = Judge(config, facts);
        foreach (var failure in failures)
            output.WriteLine($"::error title={Title}::{failure}");
        foreach (var note in notes)
            output.WriteLine($"::notice title={Title}::{note}");
        foreach (var warning in warnings)
            output.WriteLine($"::warning title={Title}::{warning}");
        if (failures.Count > 0)
            return 1;
        output.WriteLine($"OK: the merge rule's static rules pass on {MergeRule.Short(head)} (size WHOLE={facts.Whole}, {facts.Files.Count} paths{(layer.Length > 0 ? ", " + layer : "")}).");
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
