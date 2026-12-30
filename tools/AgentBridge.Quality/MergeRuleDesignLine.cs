using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

/// <summary>
/// design_line (owner order, Dec 17): a pull request's description names what governs it on a "Design:" line: a doc under
/// docs/design/ or docs/protocol/, an issue, or "no change, &lt;reason&gt;". A named doc that exists is changed in the same diff unless the
/// line also says "no change, &lt;reason&gt;"; a named doc that isn't at the head is a typo and fails. Only pull requests created from
/// <see cref="EnforcedFrom"/> on are judged, so the open backlog isn't blocked at once.
/// </summary>
sealed class DesignLineConfig
{
    public string EnforcedFrom { get; set; } = "";

    const string Forms = "'Design: docs/design/<doc>.md', 'Design: #<issue>' or 'Design: no change, <reason>'";
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);
    static readonly Regex Line = new(@"^[ \t]*Design:[ \t]*(.*?)[ \t]*\r?$", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant, Timeout);
    static readonly Regex Doc = new(@"(?<![A-Za-z0-9_.-])docs/(?:design|protocol)/[A-Za-z0-9_./-]*?\.md(?![A-Za-z0-9_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);
    static readonly Regex Issue = new(@"(?<![\w&/])#[0-9]+\b|https://github\.com/[\w.-]+/[\w.-]+/issues/[0-9]+\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);
    static readonly Regex NoChange = new(@"\bno change\b[ \t]*(,[ \t]*(?<reason>.*))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);

    public DateTimeOffset From() => DateTimeOffset.Parse(EnforcedFrom, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    public void Validate()
    {
        if (!DateTimeOffset.TryParse(EnforcedFrom, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _))
            throw new FormatException("design_line needs an enforced_from time.");
    }

    /// <summary>Whether the rule judges this pull request: one created at or after the cutover. GitHub always sends createdAt; facts without it (old fixtures) are not judged.</summary>
    public bool Applies(PullRequestFacts pr) => pr.CreatedAt is { } created && created >= From();

    /// <summary>The docs the description's first Design: line names, as paths (a blob URL's path too).</summary>
    public static IReadOnlyList<string> Docs(string body) =>
        Line.Match(body) is { Success: true } line
            ? Doc.Matches(line.Groups[1].Value).Select(m => m.Value).Where(p => !p.Contains("..", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal).ToList()
            : [];

    /// <summary>The failure, or null. Read only with the head's files; a named doc the diff doesn't change is looked up at the head (MissingDocs).</summary>
    public string? Evaluate(PullRequestFacts pr)
    {
        if (!Applies(pr))
            return null;
        if (Line.Match(pr.Body) is not { Success: true } line || line.Groups[1].Value.Length == 0)
            return $"its description has no Design: line: add one, {Forms}";
        var value = line.Groups[1].Value;
        var noChange = NoChange.Match(value);
        if (noChange.Success && noChange.Groups["reason"].Value.Trim().Length == 0)
            return "its Design: line says 'no change' with no reason: write 'no change, <reason>'";
        var docs = Docs(pr.Body);
        if (docs.Count == 0 && !Issue.IsMatch(value) && !noChange.Success)
            return $"its Design: line names no docs/design or docs/protocol doc, issue or reason: use {Forms}";
        foreach (var doc in docs.Where(d => !pr.Files.Contains(d, StringComparer.Ordinal)))
        {
            if (pr.MissingDocs.Contains(doc, StringComparer.Ordinal))
                return $"its Design: line names {MergeRule.Printable(doc)}, which isn't at the head: fix the path";
            if (!noChange.Success)
                return $"its Design: line names {MergeRule.Printable(doc)} but the diff doesn't change it: change it, or add 'no change, <reason>'";
        }
        return null;
    }
}
