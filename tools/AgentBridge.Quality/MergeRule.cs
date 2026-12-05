using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace AgentBridge.Quality;

/// <summary>
/// quality/merge-rule.yml: what a pull request into main needs before GitHub may merge it, beyond
/// green CI and resolved threads, which main's ruleset checks itself (AGENTS.md, "Pull requests").
/// </summary>
sealed class MergeRuleConfig
{
    public string Base { get; set; } = "";
    public string StatusPoster { get; set; } = "";
    public string CopilotReviewer { get; set; } = "";
    public List<string> HoldLabels { get; set; } = [];
    public IndependentReviewConfig IndependentReview { get; set; } = new();
    public SecurityMarksConfig SecurityMarks { get; set; } = new();
    public CodeQlConfig Codeql { get; set; } = new();
    public List<string> IgnoreWorkflows { get; set; } = [];
    public MainGreenConfig MainGreen { get; set; } = new();
    public Arm64WaiverConfig? Arm64Waiver { get; set; }
    public CodexWaiverConfig? CodexWaiver { get; set; }
    public CopilotWaiverConfig CopilotWaiver { get; set; } = new();
    public List<string> SensitivePaths { get; set; } = [];
    public SizeCapConfig? SizeCap { get; set; }

    public static MergeRuleConfig Parse(string yaml)
    {
        // Unlike the catalog, an unknown key fails: a misspelled sensitive_paths would otherwise
        // read as an empty list, and every pull request would skip the independent review.
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .Build();
        var config = deserializer.Deserialize<MergeRuleConfig?>(yaml) ?? throw new FormatException("quality/merge-rule.yml is empty.");
        config.HoldLabels ??= [];
        config.IgnoreWorkflows ??= [];
        config.SensitivePaths ??= [];
        config.IndependentReview ??= new();
        config.IndependentReview.Posters ??= [];
        config.SecurityMarks ??= new();
        config.SecurityMarks.Labels ??= [];
        config.Codeql ??= new();
        config.MainGreen ??= new();
        config.MainGreen.ExemptLabels ??= [];
        config.MainGreen.ExemptPaths ??= [];
        config.MainGreen.Jobs ??= [];
        config.MainGreen.LegFamilies ??= [];
        config.MainGreen.InfraSteps ??= [];
        config.CopilotWaiver ??= new();
        config.CopilotWaiver.Labels ??= [];
        config.CopilotWaiver.OneReviewPaths ??= [];
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(config.Base)) missing.Add("base");
        if (string.IsNullOrWhiteSpace(config.StatusPoster)) missing.Add("status_poster");
        if (string.IsNullOrWhiteSpace(config.CopilotReviewer)) missing.Add("copilot_reviewer");
        if (string.IsNullOrWhiteSpace(config.IndependentReview.Context)) missing.Add("independent_review.context");
        if (config.IndependentReview.Posters.Count == 0) missing.Add("independent_review.posters");
        if (string.IsNullOrWhiteSpace(config.Codeql.Workflow)) missing.Add("codeql.workflow");
        if (string.IsNullOrWhiteSpace(config.Codeql.Check)) missing.Add("codeql.check");
        if (string.IsNullOrWhiteSpace(config.MainGreen.Workflow)) missing.Add("main_green.workflow");
        if (config.MainGreen.Jobs.Count == 0 || config.MainGreen.Jobs.Any(string.IsNullOrWhiteSpace))
            missing.Add("main_green.jobs");
        if (config.MainGreen.LegFamilies.Any(f => f is null || f.Count == 0 || f.Any(string.IsNullOrWhiteSpace)
            || f.Distinct(StringComparer.Ordinal).Count() != f.Count))
            missing.Add("valid main_green.leg_families");
        if (config.MainGreen.InfraSteps.Any(p => string.IsNullOrWhiteSpace(p.Key)
            || p.Value is null || p.Value.Count == 0 || p.Value.Any(string.IsNullOrWhiteSpace)))
            missing.Add("valid main_green.infra_steps");
        if (config.MainGreen.RelianceRecordFrom is { } recordFrom && !DateTimeOffset.TryParse(recordFrom, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out _))
            missing.Add("valid main_green.reliance_record_from");
        if (config.SensitivePaths.Count == 0) missing.Add("sensitive_paths");
        // With nowhere to read the second review from, one review would stand in for two on a
        // sensitive change, so the config refuses to load rather than guess.
        if (string.IsNullOrWhiteSpace(config.CopilotWaiver.SecondReview))
            missing.Add("copilot_waiver.second_review");
        if (missing.Count > 0)
            throw new FormatException($"quality/merge-rule.yml has no {string.Join(", ", missing)}.");
        if (config.Arm64Waiver is { } arm64 && (arm64.Jobs is null || arm64.Jobs.Count != 3 || arm64.Jobs.Distinct(StringComparer.Ordinal).Count() != 3
            || !arm64.Jobs.All(name => arm64.Allows(name, "failure"))))
            throw new FormatException("arm64_waiver needs exactly the three arm64 jobs.");
        if (config.CodexWaiver is { } codex && (codex.Switch != "CODEX_WAIVER" || string.IsNullOrEmpty(codex.Description) || codex.Description != codex.Description.Trim()))
            throw new FormatException("codex_waiver needs CODEX_WAIVER and a description with no surrounding spaces.");
        config.SizeCap?.Validate();
        return config;
    }

    public static MergeRuleConfig Load(string path) => Parse(File.ReadAllText(path));

    public bool HasOnlySizeExceptionChanges(string yaml)
    {
        if (yaml.Length > 65536)
            throw new FormatException("head config exceeds 65536 characters");
        // Bound both source nesting and expanded aliases before typed validation/serialization.
        var parser = new YamlDotNet.Core.Parser(new StringReader(yaml));
        var depth = 0;
        var declared = new HashSet<YamlDotNet.Core.AnchorName>();
        var completed = new HashSet<YamlDotNet.Core.AnchorName>();
        var open = new Stack<(YamlDotNet.Core.AnchorName Anchor, bool Mapping, bool Key)>();
        while (parser.MoveNext())
        {
            var current = parser.Current;
            if ((current is NodeEvent or AnchorAlias) && open.TryPeek(out var parent) && parent.Mapping)
            {
                if (parent.Key && current is not Scalar)
                    throw new FormatException("head config needs scalar YAML mapping keys");
                open.Pop();
                open.Push((parent.Anchor, true, !parent.Key));
            }
            if (current is NodeEvent { Anchor.IsEmpty: false } anchored && !declared.Add(anchored.Anchor))
                throw new FormatException("head config has duplicate YAML anchors");
            // Completed unique anchors make a DAG before the representation model loads aliases.
            if (current is AnchorAlias alias && !completed.Contains(alias.Value))
                throw new FormatException("head config aliases need completed anchors");
            if (current is SequenceStart or MappingStart)
            {
                if (++depth > 32) throw new FormatException("head config exceeds YAML proof complexity");
                open.Push((((NodeEvent)current).Anchor, current is MappingStart, true));
            }
            else if (current is SequenceEnd or MappingEnd)
            {
                var container = open.Pop();
                if (!container.Anchor.IsEmpty) completed.Add(container.Anchor);
                depth--;
            }
            else if (current is Scalar { Anchor.IsEmpty: false } scalar)
                completed.Add(scalar.Anchor);
        }
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        if (stream.Documents.Count != 1)
            throw new FormatException("head config needs one YAML document");
        var pending = new Stack<YamlNode>();
        pending.Push(stream.Documents[0].RootNode);
        var budget = 65536;
        while (pending.TryPop(out var node))
        {
            budget -= 1 + (node is YamlScalarNode scalar ? scalar.Value?.Length ?? 0 : 0);
            if (budget < pending.Count)
                throw new FormatException("head config exceeds YAML proof complexity");
            IEnumerable<YamlNode> children = node switch
            {
                YamlSequenceNode sequence => sequence.Children,
                YamlMappingNode mapping => mapping.Children.SelectMany(pair => new[] { pair.Key, pair.Value }),
                _ => [],
            };
            foreach (var child in children)
            {
                if (pending.Count >= budget)
                    throw new FormatException("head config exceeds YAML proof complexity");
                pending.Push(child);
            }
        }
        var candidate = Parse(yaml);
        if (SizeCap is null || candidate.SizeCap is null
            || JsonSerializer.Serialize(SizeCap.Exceptions) == JsonSerializer.Serialize(candidate.SizeCap.Exceptions))
            return false;
        // Compare every parsed rule, including future fields, replacing only the validated rows.
        candidate.SizeCap.Exceptions = SizeCap.Exceptions;
        return JsonSerializer.Serialize(this) == JsonSerializer.Serialize(candidate);
    }
}

sealed class IndependentReviewConfig
{
    public string Context { get; set; } = "";
    public List<string> Posters { get; set; } = [];
}

sealed class SecurityMarksConfig
{
    public string TitlePrefix { get; set; } = "";
    public List<string> Labels { get; set; } = [];
}

sealed class CodeQlConfig
{
    public string Workflow { get; set; } = "";
    public string Check { get; set; } = "";
}

sealed class MainGreenConfig
{
    /// <summary>The workflow whose latest push run on the base commit supplies the named jobs.</summary>
    public string Workflow { get; set; } = "";
    public List<string> ExemptLabels { get; set; } = [];
    /// <summary>The exempt label lifts a red main only when every changed file matches one of these.</summary>
    public List<string> ExemptPaths { get; set; } = [];
    public List<string> Jobs { get; set; } = [];
    public List<List<string>> LegFamilies { get; set; } = [];
    public Dictionary<string, List<string>> InfraSteps { get; set; } = [];
    /// <summary>When main's plan job began recording what each run relied on (#2454): a run created from then on with no record holds main, never "relied on nothing". Unset: relied on nothing.</summary>
    public string? RelianceRecordFrom { get; set; }
}

sealed class Arm64WaiverConfig
{
    public List<string> Jobs { get; set; } = [];

    // Permanent (owner, Nov 22, #2454): Arm64 jobs run and report but never gate. Exact names only.
    public bool Active() => true;

    public bool Allows(string name, string? conclusion) => conclusion == "failure"
        && (name is "app (win-arm64)" or "app-installer (win-arm64)" or "product (windows-11-arm)")
        && Jobs is not null && Jobs.Contains(name, StringComparer.Ordinal);
}

/// <summary>
/// Owner decision (#2454, Nov 22): while Codex is down, a second receipt (independent-review-2) whose description is exactly
/// <see cref="Description"/> stands in for the second model family, next to a clean first receipt that names one, and only while the
/// repository variable <see cref="Switch"/> is exactly "on" (unset: off). It never stands in for the first receipt. Revert when Codex returns.
/// </summary>
sealed class CodexWaiverConfig
{
    public string Switch { get; set; } = "";
    public string Description { get; set; } = "";
}

/// <summary>
/// The standing rule (#955, owner decision 2026-11-05): labels that let independent reviews'
/// receipts stand in for Copilot's review. A change that needs the independent review also needs
/// a second one, posted as <see cref="SecondReview"/>, from a different model family.
/// </summary>
sealed class CopilotWaiverConfig
{
    public List<string> Labels { get; set; } = [];

    /// <summary>The status context the second model family's receipt is posted as.</summary>
    public string SecondReview { get; set; } = "";

    /// <summary>
    /// Sensitive paths for which one receipt is enough under the waiver: a status.md row that the
    /// receipt has checked against its decision (Product, hub 6675322154).
    /// </summary>
    public List<string> OneReviewPaths { get; set; } = [];
}

/// <summary>
/// The base branch's CI, read once per run: success, failure (a named job not green or a missing
/// run) or error (couldn't be read), and the reason, which a blocked pull request's description
/// starts with.
/// </summary>
sealed record MainFact(string State, string Reason)
{
    public IReadOnlyList<string> Alerts { get; init; } = [];
}

/// <summary>A commit status on the head: GitHub keeps every one posted, newest last by time.</summary>
sealed record StatusFact(string Context, string State, string? Description, string? Creator, DateTimeOffset CreatedAt);

/// <summary>
/// A submitted review. <c>IsBot</c> is GraphQL's typename, which no user account can claim.
/// <c>Body</c> is what it said: Copilot posts its failures as reviews too (#706).
/// </summary>
sealed record ReviewFact(string Author, bool IsBot, string State, string? CommitOid, string? Body);

/// <summary>A workflow run's or check run's progress, in GraphQL's words (COMPLETED, SUCCESS...).</summary>
sealed record RunFact(string Status, string? Conclusion);

/// <summary>
/// A check run or status on the head: success, pending or failure, and GitHub's word for it.
/// <c>PostMerge</c>: a post-merge tier job that hasn't passed, counted as success but shown.
/// </summary>
sealed record CheckFact(string Name, string State, string? Detail, long? WaivedRunId = null, bool PostMerge = false);

sealed record HeadRuleConfig(string HeadSha, string Yaml);

sealed record PullRequestFacts(
    int Number,
    string State,
    bool IsDraft,
    string BaseRef,
    string HeadSha,
    IReadOnlyList<string> Labels,
    IReadOnlyList<string> Files,
    bool FilesComplete,
    IReadOnlyList<ReviewFact> Reviews,
    IReadOnlyList<StatusFact> Statuses,
    RunFact? CodeQlRun,
    RunFact? CodeQlCheck)
{
    public string Title { get; init; } = "";
    public long? Whole { get; init; }
    public HeadRuleConfig? HeadRules { get; init; }
    public string? HeadRulesError { get; init; }

    /// <summary>Every other check run and status on the head (MergeRuleCommand.ReadChecks says which count).</summary>
    public IReadOnlyList<CheckFact> Checks { get; init; } = [];

    /// <summary>
    /// False when read without the head's checks and files (the open list), which can then only
    /// fail it, never pass it.
    /// </summary>
    public bool FullyRead { get; init; } = true;

    /// <summary>False when the pull request has more labels than were read: a hold could be among the rest.</summary>
    public bool LabelsComplete { get; init; } = true;

    /// <summary>Whether the CODEX_WAIVER variable is "on" (codex_waiver): off unless set.</summary>
    public bool CodexWaiverOn { get; init; }
}

/// <summary>The `merge-rule` status to post: success, pending, failure or error, and why.</summary>
sealed record MergeVerdict(string State, string Description, IReadOnlyList<string> Reasons, IReadOnlyList<string> SensitiveFiles);

static class MergeRule
{
    public const string StatusContext = "merge-rule";
    public const string RulePath = "quality/merge-rule.yml";
    // GitHub truncates nothing: it refuses a longer description.
    const int MaxDescription = 140;

    /// <summary>
    /// One status for pull requests that share a head: the worst verdict, failure or error before
    /// pending before success, naming its pull request when there's more than one.
    /// </summary>
    public static MergeVerdict Combine(IReadOnlyList<(PullRequestFacts Pr, MergeVerdict Verdict)> judged)
    {
        static int Rank(string state) => state switch { "failure" or "error" => 2, "pending" => 1, _ => 0 };
        var (pr, worst) = judged.OrderByDescending(j => Rank(j.Verdict.State)).ThenBy(j => j.Pr.Number).First();
        return judged.Count == 1 ? worst : worst with { Description = Truncate($"#{pr.Number}: {worst.Description}") };
    }

    /// <summary>
    /// What to post when a pull request's facts couldn't be read: error, which fails the required
    /// check like failure, so an earlier success doesn't stand on facts no one could check.
    /// </summary>
    public static MergeVerdict ReadError(PullRequestFacts pr, string message) =>
        new("error", Truncate(Printable($"Couldn't read #{pr.Number} on {Short(pr.HeadSha)}: {message}")), [message], []);

    /// <summary>
    /// What to post instead of success when the open list stopped partway: a held pull request on
    /// the same head could be among those unread.
    /// </summary>
    public static MergeVerdict ListCut(string sha, string message) =>
        new("error", Truncate(Printable($"Couldn't read every open pull request, so one on {Short(sha)} may be unread: {message}")), [message], []);

    /// <summary>
    /// The verdict on one pull request, or null when the rule doesn't apply (closed, or into
    /// another branch). Failure is anything a person must act on; pending is what's on its way
    /// (Copilot's review, CodeQL). Every missing piece is named, failures first, and a red main
    /// before them all. Error, when main's CI couldn't be read, fails it like failure.
    /// </summary>
    public static MergeVerdict? Evaluate(MergeRuleConfig config, MainFact main, PullRequestFacts pr)
    {
        if (pr.State != "OPEN" || pr.BaseRef != config.Base)
            return null;
        var sha = Short(pr.HeadSha);
        var failures = new List<string>();
        var pending = new List<string>();

        // Auto-merge doesn't pause for a red main, so nothing lands on one but the fix: a pull
        // request with an exempt label, which only someone with triage rights can add. It skips
        // this check alone.
        var exemptBy = pr.Labels.FirstOrDefault(l => config.MainGreen.ExemptLabels.Contains(l, StringComparer.OrdinalIgnoreCase));
        // Tests-only: an unread or cut-short file list fails closed, since it could hide a source change.
        var exemptGlobs = config.MainGreen.ExemptPaths.Select(p => new Glob(p, ignoreCase: true)).ToList();
        if (exemptBy is not null && !(pr.FullyRead && pr.FilesComplete && pr.Files.Count > 0 && pr.Files.All(f => exemptGlobs.Any(g => g.IsMatch(f)))))
            exemptBy = null;
        var mainBlocks = main.State != "success" && exemptBy is null;
        if (mainBlocks)
            failures.Add(main.Reason);

        if (pr.IsDraft)
            failures.Add("draft: mark it ready for review");
        foreach (var label in pr.Labels.Where(l => config.HoldLabels.Contains(l, StringComparer.OrdinalIgnoreCase)))
            failures.Add($"held by the label '{label}'");
        if (!pr.LabelsComplete)
            failures.Add("it has more labels than the rule reads, so a hold label could be hidden");

        // Copilot's review of the exact head, by the bot itself, that actually completed. Copilot
        // posts an error, a billing failure, a refusal or a review that didn't run in full as a
        // COMMENTED review by the same bot on the same commit (#706: #406 and #358's billing
        // errors), so that much proves nothing ran.
        // One completed review on the head is enough, even beside a failed retry; a review of an
        // earlier commit never stands in for it.
        var onHead = pr.Reviews.Where(r => r.IsBot
            && string.Equals(r.Author, config.CopilotReviewer, StringComparison.Ordinal)
            && string.Equals(r.CommitOid, pr.HeadSha, StringComparison.OrdinalIgnoreCase)
            && r.State is not ("PENDING" or "DISMISSED")).ToList();
        var copilot = onHead.Any(r => CopilotReviewFailure(r.Body) is null);
        var receipt = LatestReceipt(config, pr, config.IndependentReview.Context);

        var sensitive = pr.FullyRead ? SensitiveFiles(config, pr.Files) : [];
        string? exceptionPathNote = null;
        if (IsSizeExceptionCandidate(config, pr))
        {
            try
            {
                if (pr.HeadRules is { } rules && string.Equals(rules.HeadSha, pr.HeadSha, StringComparison.OrdinalIgnoreCase)
                    && config.HasOnlySizeExceptionChanges(rules.Yaml))
                {
                    sensitive.Clear();
                    exceptionPathNote = $"size-exception-only config on {pr.HeadSha}: non-sensitive config delta; other gates unchanged";
                }
                else
                    exceptionPathNote = $"size-exception light path refused on {pr.HeadSha}: {pr.HeadRulesError ?? "missing exact-head proof, other rules changed, or no exception delta"}";
            }
            catch (Exception e) when (e is FormatException or YamlDotNet.Core.YamlException)
            {
                exceptionPathNote = $"size-exception light path refused on {pr.HeadSha}: {e.Message}";
            }
        }
        var size = pr.FullyRead && config.SizeCap is { } cap
            ? cap.Evaluate(pr, sensitive.Count > 0) : default;
        if (size.Failure is not null)
            failures.Add(size.Failure);
        var marked = MarkedSecurity(config, pr);
        var needsReceipt = marked || (pr.FullyRead && (sensitive.Count > 0 || !pr.FilesComplete));
        // A file list GitHub cut short could hide a sensitive file, so it counts as one.
        var what = sensitive.Count > 0 ? $"it touches {Printable(sensitive[0])}{More(sensitive.Count)}"
            : marked ? "it's marked as a security change"
            : "its file list is incomplete";

        // The standing rule (owner decision 2026-11-08, after #955's per-pull-request label): the
        // independent review's success receipt on the head is the review requirement, and Copilot's
        // review is an optional extra. A change that needs that review needs a second one too, from
        // another model family, unless every sensitive file it touches is one that one review is
        // enough for. A completed Copilot review is that other family (Quality's choice on #962,
        // option a), and a Copilot error or timeout is not a verdict either way. The copilot-waived
        // label is still accepted in the config but changes nothing.
        var oneReview = config.CopilotWaiver.OneReviewPaths.Select(p => new Glob(p, ignoreCase: true)).ToList();
        var needsSecond = marked || (pr.FullyRead && (!pr.FilesComplete || sensitive.Any(f => !oneReview.Any(g => g.IsMatch(f)))));
        // A reviewer's failure in the second context blocks below whatever else is on the head
        // (sr-962b).
        var second = LatestReceipt(config, pr, config.CopilotWaiver.SecondReview);
        var realFamilies = needsSecond && receipt is not null && second is not null && DifferentFamilies(receipt.Description, second.Description);
        // The owner waiver (codex_waiver): the whole, case-sensitive description of a successful second receipt from an allowed poster, next to a
        // successful first receipt that names a model family; it never stands in for the first. Off unless the switch is on.
        var ownerWaived = needsSecond && pr.CodexWaiverOn && config.CodexWaiver is { } owner && !realFamilies
            && receipt is { State: "success" } && ModelFamily.IsMatch(receipt.Description ?? "")
            && second is { State: "success" } && string.Equals(second.Description, owner.Description, StringComparison.Ordinal);
        var families = realFamilies || ownerWaived;
        // Copilot never replaces the first receipt; it only stands in for the second.
        var waived = receipt?.State == "success"
            && (!needsSecond || copilot || (second?.State == "success" && families));
        if (!waived)
        {
            if (receipt?.State == "success" && second?.State != "success")
            {
                // A failed second receipt is reported below.
                if (second is not { State: "failure" or "error" })
                    failures.Add($"{Capitalize(what)}, so it needs a second review's receipt ({config.CopilotWaiver.SecondReview}) on {sha}, from another model family");
            }
            else if (receipt?.State == "success")
                failures.Add($"the two receipts on {sha} must each name a model, from different families");
            else if (!needsReceipt && receipt is not { State: "failure" or "error" })
                pending.Add($"waiting for an independent review of {sha}");
        }

        // A reviewer's failure blocks any pull request, sensitive or not.
        if (receipt is { State: "failure" or "error" })
            failures.Add($"the independent review of {sha} failed: {receipt.Description}");
        else if (needsReceipt && receipt?.State != "success")
            failures.Add($"needs an independent review of {sha}: {what}");
        foreach (var runId in pr.Checks.Where(c => c.WaivedRunId is not null).Select(c => c.WaivedRunId).Distinct())
            if (receipt?.State != "success" || !Regex.IsMatch(receipt.Description ?? "", $@"(?<!\d){runId}(?!\d)"))
                failures.Add($"the independent review receipt must name waived CI run {runId}");
        if (second is { State: "failure" or "error" })
            failures.Add($"the second review of {sha} failed: {second.Description}");

        // Read without its checks and files, a pull request is judged on the rest alone, which can
        // fail it but never pass it: the caller reads them whenever this isn't already a failure.
        if (!pr.FullyRead)
        {
            if (failures.Count == 0)
                pending.Add($"its checks and files on {sha} aren't read yet");
        }
        // Pending, since CodeQL starts with the push; but a pull request retargeted onto main gets
        // no run until a push or a reopen (codeql.yml's types), so the description says so.
        else if (pr.CodeQlRun is null)
            pending.Add($"no {config.Codeql.Workflow} run on {sha} yet (after a retarget, push or reopen)");
        else if (pr.CodeQlRun.Status != "COMPLETED")
            pending.Add($"{config.Codeql.Workflow} is running on {sha}");
        else if (pr.CodeQlRun.Conclusion != "SUCCESS")
            failures.Add($"{config.Codeql.Workflow} ended {pr.CodeQlRun.Conclusion?.ToLowerInvariant() ?? "without a result"} on {sha}");
        // Code scanning's own check: absent when no language was analysed, neutral when some were
        // not, failure on new alerts at GitHub's threshold.
        if (pr.CodeQlCheck is { } check)
        {
            if (check.Status != "COMPLETED")
                pending.Add($"code scanning is still comparing {sha}'s {config.Codeql.Check} results");
            else if (check.Conclusion is not ("SUCCESS" or "NEUTRAL" or "SKIPPED"))
                failures.Add($"code scanning's {config.Codeql.Check} check is {check.Conclusion?.ToLowerInvariant()}: new alerts?");
        }

        // Every other check and status on the head too, not only quality-gate: CodeQL's jobs,
        // Dependencies, Workflow lint, Relay deploy, Perf and the native clients sit outside it,
        // and only quality-gate and merge-rule are required.
        var red = pr.Checks.Where(c => c.State == "failure").ToList();
        if (red.Count > 0)
            failures.Add($"check {red[0].Name} ended {red[0].Detail ?? "badly"} on {sha}{More(red.Count)}");
        var running = pr.Checks.Where(c => c.State == "pending").ToList();
        if (running.Count > 0)
            pending.Add($"waiting for {running[0].Name}{More(running.Count)}");

        var reasons = failures.Concat(pending).ToList();
        var state = failures.Count > 0 ? (mainBlocks && main.State == "error" ? "error" : "failure") : pending.Count > 0 ? "pending" : "success";
        var description = state == "success"
            ? $"{(copilot ? $"Copilot reviewed {sha}" : needsSecond ? (ownerWaived ? $"One model family's review and the owner waiver ({config.CodexWaiver!.Description})" : "Two model families' reviews on file") : "Independent review on file")}; every check passed{(copilot ? "; independent review on file" : "")}{(main.State != "success" ? $"; fixes-main tests-only bypass used" : "")}"
            : Capitalize(string.Join("; ", reasons));
        if (size.Failure is not null)
            description = $"{(mainBlocks ? $"{config.Base} {main.State}; " : "")}{(pr.IsDraft ? "draft; " : "")}"
                + $"{(!pr.LabelsComplete || pr.Labels.Any(l => config.HoldLabels.Contains(l, StringComparer.OrdinalIgnoreCase)) ? "held; " : "")}"
                + Capitalize(size.Failure);
        if (size.Note is not null)
        {
            if (state == "success")
                description = $"{size.Note}; {description}";
            reasons.Add(size.Note);
        }
        // Blocking reasons first: alerts are informational, and the 140-character cut must never
        // drop a hold. The detailed log names every alert.
        if (main.Alerts.Count > 0)
            description += $"; {main.Alerts[0]}{More(main.Alerts.Count)}";
        reasons.AddRange(main.Alerts);
        if (exceptionPathNote is not null) reasons.Add(exceptionPathNote);
        var later = pr.Checks.Where(c => c.PostMerge).Select(c => $"post-merge, not counted: {c.Name} {c.Detail ?? "pending"}").ToList();
        if (later.Count > 0)
            description += $"; {later[0]}{More(later.Count)}";
        reasons.AddRange(later);
        return new MergeVerdict(state, Truncate(Printable(description)), reasons, sensitive);
    }

    /// <summary>
    /// The changed paths that need the independent review: those a sensitive glob matches, and any
    /// with a control character or one GitHub couldn't decode (U+FFFD), which no glob should have
    /// to anticipate.
    /// </summary>
    public static List<string> SensitiveFiles(MergeRuleConfig config, IEnumerable<string> files)
    {
        var globs = config.SensitivePaths.Select(p => new Glob(p, ignoreCase: true)).ToList();
        return files.Where(f => f.Any(c => char.IsControl(c) || c == '\uFFFD') || globs.Any(g => g.IsMatch(f)))
            .Distinct(StringComparer.Ordinal).ToList();
    }

    public static bool IsSizeExceptionCandidate(MergeRuleConfig config, PullRequestFacts pr) =>
        pr.FullyRead && pr.FilesComplete && config.SizeCap is not null && pr.Files.Contains(RulePath, StringComparer.Ordinal)
        && SensitiveFiles(config, pr.Files) is [RulePath];

    static bool MarkedSecurity(MergeRuleConfig config, PullRequestFacts pr) =>
        (config.SecurityMarks.TitlePrefix.Length > 0 && pr.Title.TrimStart().StartsWith(config.SecurityMarks.TitlePrefix, StringComparison.OrdinalIgnoreCase))
        || pr.Labels.Any(l => config.SecurityMarks.Labels.Contains(l, StringComparer.OrdinalIgnoreCase));

    /// <summary>The newest status in this context on the head from one of the review posters.</summary>
    static StatusFact? LatestReceipt(MergeRuleConfig config, PullRequestFacts pr, string context) =>
        string.IsNullOrWhiteSpace(context) ? null : pr.Statuses
            .Where(s => s.Context == context
                && s.Creator is not null && config.IndependentReview.Posters.Contains(s.Creator, StringComparer.OrdinalIgnoreCase))
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefault();

    // A model's family is the first word of its name ("claude-opus-5.5", "gpt-6.1-sol"). The second
    // review exists to catch what one model's blind spots miss (#836's HIGH, found by Copilot after
    // two claude-opus-5.5 reviews), so a receipt that names no model, or two that share a family,
    // don't count as two families.
    static readonly Regex ModelFamily = new(@"(?<![a-z0-9])(claude|gpt|gemini|grok|mai|llama|mistral|qwen|deepseek)(?=[-\s.\d]|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// True when each receipt names at least one model family and none is shared: one receipt
    /// naming both families doesn't make the other's review independent.
    /// </summary>
    public static bool DifferentFamilies(string? first, string? second)
    {
        static HashSet<string> Families(string? text) =>
            ModelFamily.Matches(text ?? "").Select(m => m.Groups[1].Value.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        var a = Families(first);
        var b = Families(second);
        return a.Count > 0 && b.Count > 0 && !a.Overlaps(b);
    }

    /// <summary>
    /// Null when a Copilot review's body shows it completed; otherwise why it doesn't count. Only
    /// a review that opens with its overview counts, recognised by the marker Copilot starts it
    /// with. Anything before the marker is a notice that the review fell short, and fails it even
    /// with an overview and findings below: "couldn't run its full agentic review because it
    /// didn't start before the timeout" (169 of the first 1,509 reviews here) and "unable to run
    /// its full agentic suite" are incomplete reviews, which #706 rules out. Anything else (an
    /// error, a diff too large to review, a body this doesn't know) fails closed too: Copilot
    /// changing its format blocks merges until this learns it, rather than letting an unknown
    /// outcome pass.
    /// </summary>
    public static string? CopilotReviewFailure(string? body)
    {
        var lines = (body ?? "").Split('\n');
        var marker = Array.FindIndex(lines, l => l.Trim() == CopilotOverviewMarker);
        var preamble = string.Join('\n', marker < 0 ? lines : lines[..marker]);
        if (ReportedError.IsMatch(preamble))
            return "it reported an error";
        if (CouldNotReview.IsMatch(preamble))
            return "it couldn't review the change";
        if (marker < 0)
            return "its outcome isn't recognized";
        if (!string.IsNullOrWhiteSpace(preamble))
            return "it was incomplete";
        if (lines[(marker + 1)..].All(string.IsNullOrWhiteSpace))
            return "its overview is empty";
        return null;
    }

    const string CopilotOverviewMarker = "<!-- ccr-overview-v2 -->";
    static readonly Regex ReportedError = new(@"\berror", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex CouldNotReview = new(@"\b(able|couldn't|could not|can't|cannot|failed)( to)? review", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;

    static string More(int count) => count > 1 ? $" (+{count - 1} more)" : "";

    static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    static string Truncate(string s) => s.Length <= MaxDescription ? s : s[..(MaxDescription - 1)] + "…";

    /// <summary>Control characters shown as \uXXXX, so a path with a line break can't break a status or a log line.</summary>
    public static string Printable(string s)
    {
        if (!s.Any(char.IsControl))
            return s;
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
            sb.Append(char.IsControl(c) ? $"\\u{(int)c:x4}" : c.ToString());
        return sb.ToString();
    }

    /// <summary>A Markdown table cell can't hold a pipe or a line break.</summary>
    public static string Cell(string s) => Regex.Replace(s.Replace("|", "\\|", StringComparison.Ordinal), @"\s+", " ");
}
