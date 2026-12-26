using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

/// <summary>auto_arm in quality/merge-rule.yml: what mechanical arming reads beyond the merge rule.</summary>
sealed class AutoArmConfig
{
    /// <summary>The label that lets a pull request with a closing reference (an issue's last slice) arm.</summary>
    public string LastSliceLabel { get; set; } = "last-slice";

    /// <summary>
    /// Each receipt context's model prefix: a receipt is clean only when its description starts with
    /// it, then the model's version, then CLEAN and FULL (any ':' or ',' between), and any sha it names
    /// is the head; or CLEAN and DELTA after a CLEAN FULL on an earlier commit (see the three-argument Clean).
    /// Carry, remerge, partial or qualified reads and Copilot never count; claude- admits only Sonnet and Opus (see Allowed).
    /// </summary>
    public Dictionary<string, string> ReceiptPrefixes { get; set; } = new(StringComparer.Ordinal)
    {
        ["independent-review"] = "gpt-",
        ["independent-review-2"] = "claude-",
    };

    // Quality's ruling: the context carries the family. The config may restate these, never change them.
    static readonly string[] Families = ["gpt-", "claude-"];

    // Owner decision: a positive allowlist per family, so Haiku or any other claude- model never counts.
    static readonly Dictionary<string, string[]> Allowed = new(StringComparer.Ordinal)
    {
        ["gpt-"] = ["gpt-"],
        ["claude-"] = ["claude-sonnet-", "claude-opus-"],
    };

    /// <summary>Whether <paramref name="model"/> is an allowed reader for <paramref name="context"/>: an allowed prefix, then a version.</summary>
    public bool AllowedModel(string context, string model) =>
        ReceiptPrefixes.TryGetValue(context, out var prefix) && Allowed[prefix].Any(a => model.Length > a.Length && model.StartsWith(a, StringComparison.Ordinal));

    public void Validate(MergeRuleConfig config)
    {
        var contexts = new[] { config.IndependentReview.Context, config.CopilotWaiver.SecondReview };
        if (string.IsNullOrWhiteSpace(LastSliceLabel) || ReceiptPrefixes is null || ReceiptPrefixes.Count != 2
            || contexts.Where((c, i) => ReceiptPrefixes.GetValueOrDefault(c) != Families[i]).Any())
            throw new FormatException("auto_arm needs a last_slice_label, and receipt_prefixes may only restate "
                + $"{contexts[0]}: {Families[0]} and {contexts[1]}: {Families[1]}.");
    }

    // Words that make a read less than a FULL read of the head, or not clean at all.
    static readonly Regex Qualified = new(@"\b(NOT\s+CLEAN|haiku|DELTA|REMERGE|CARRY|qualified|own|UNKNOWN|PARTIAL|excluded|permitted)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    static readonly Regex Sha = new(@"\b[0-9a-f]{7,40}\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // The receipt command's own carry across a plain merge of main (pipeline-rules row 147) names the old head.
    static readonly Regex Carried = new(@"(?:\s*\(carried from [0-9a-f]{7,40}\))+\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // A status sits on the head commit, so a receipt that names no sha is about the head; one that names a sha must name the head.
    public bool Clean(StatusFact? receipt, string head) => Read(receipt, head, "FULL");

    /// <summary>
    /// The one clean match for arm-check and everything that judges through it (landing-plan, merge-step): a CLEAN FULL read
    /// of the head, or a DELTA read of it ("CLEAN DELTA" or "DELTA CLEAN") backed by <paramref name="earlier"/> (this pull
    /// request's own earlier commits, oldest first, each with its allowed posters' receipts) in the same context (#9875, owner
    /// A: README's "a re-push after a CLEAN review is a Delta", applied to merge readiness). Its foundation is a CLEAN FULL
    /// pair: one earlier commit where every receipt context has a CLEAN FULL read. A DELTA naming its range OLD..HEAD needs
    /// OLD to be exactly one of <paramref name="commits"/> (the whole list, receipts or not; <paramref name="earlier"/>'s by
    /// default) and itself clean in the context: a FULL read on a paired commit, or a DELTA by this same rule. One naming no
    /// range needs any earlier paired commit, and trusts the reader to have covered the commits since.
    /// </summary>
    public bool Clean(StatusFact? receipt, string head, IReadOnlyList<(string Oid, StatusFact Receipt)> earlier, IReadOnlyList<string>? commits = null)
    {
        bool Paired(string oid) => ReceiptPrefixes.Keys.All(c => earlier.Any(e => e.Oid == oid && e.Receipt.Context == c && Clean(e.Receipt, oid)));
        var oids = commits ?? [.. earlier.Select(e => e.Oid).Distinct()];
        bool Delta(StatusFact? delta, string at, List<(string Oid, StatusFact Receipt)> before)
        {
            if (!Read(delta, at, "DELTA", out var from))
                return false;
            if (from is null)
                return before.Any(e => Paired(e.Oid));
            var bases = oids.Where(o => o.StartsWith(from, StringComparison.OrdinalIgnoreCase)).Distinct().ToList();
            if (bases.Count != 1)
                return false;
            var prior = before.TakeWhile(e => e.Oid != bases[0]).ToList();
            return before.Any(e => e.Oid == bases[0] && e.Receipt.Context == delta!.Context
                && (Clean(e.Receipt, e.Oid) ? Paired(e.Oid) : Delta(e.Receipt, e.Oid, prior)));
        }
        return Clean(receipt, head) || Delta(receipt, head, [.. earlier]);
    }

    bool Read(StatusFact? receipt, string sha, string tier) => Read(receipt, sha, tier, out _);

    /// <summary>Whether a receipt parses as a clean DELTA read of <paramref name="head"/>, and the OLD its range names (post-receipt's round trip).</summary>
    public bool DeltaRead(StatusFact receipt, string head, out string? from) => Read(receipt, head, "DELTA", out from);

    // A DELTA receipt is scanned whole for "..", before any other parsing: it may hold one OLD..HEAD after the tier (two 7-40
    // hex shas joined by exactly two dots, standing alone, its end the head) and one "..." closing a sha at its end, as on #9835
    // ("exact head 1cde19f0fde1..."). Any other ".." anywhere (model token, tier, between tokens, trailing) fails it.
    static readonly Regex Range = new(@"(?<![\w.])(?<from>[0-9a-f]{7,40})\.\.(?<to>[0-9a-f]{7,40})(?![\w.])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    static readonly Regex CutShort = new(@"(?<=\b[0-9a-f]{7,40})\.\.\.\s*\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // The tier word itself is the read's kind; any other qualifier, DELTA beside FULL included, still fails it. A DELTA read
    // may put its tier before CLEAN and may name one range; a FULL read keeps the one form.
    bool Read(StatusFact? receipt, string sha, string tier, out string? from)
    {
        from = null;
        Match? range = null;
        if (tier == "DELTA" && receipt?.Description is { } described)
        {
            // Only suffixes come off, so an index into what's left is one into the receipt.
            var whole = CutShort.Replace(Carried.Replace(described, ""), "");
            var ranges = Range.Matches(whole);
            if (ranges.Count > 1 || (ranges.Count == 1 ? whole.Remove(ranges[0].Index, ranges[0].Length) : whole).Contains("..", StringComparison.Ordinal))
                return false;
            range = ranges.Count == 1 ? ranges[0] : null;
        }
        var words = tier == "DELTA" ? @"(?:CLEAN[:,]?\s+(?<tier>DELTA)|(?<tier>DELTA)[:,]?\s+CLEAN)" : @"CLEAN[:,]?\s+(?<tier>" + tier + ")";
        if (receipt is not { State: "success", Description: { } text } || !ReceiptPrefixes.TryGetValue(receipt.Context, out var prefix)
            || Regex.Match(text, @"\A(?:" + string.Join("|", Allowed[prefix].Select(Regex.Escape)) + @")[\w.\-]+[:,]?\s+" + words + @"\b(?<rest>.*)\z",
                RegexOptions.CultureInvariant | RegexOptions.Singleline) is not { Success: true } match
            || Qualified.IsMatch(text.Remove(match.Groups["tier"].Index, match.Groups["tier"].Length)))
            return false;
        var rest = Carried.Replace(match.Groups["rest"].Value, "");
        if (range is not null)
        {
            var at = range.Index - match.Groups["rest"].Index;
            if (at < 0 || !sha.StartsWith(range.Groups["to"].Value, StringComparison.OrdinalIgnoreCase))
                return false;
            from = range.Groups["from"].Value;
            rest = rest.Remove(at, range.Length);
        }
        return Sha.Matches(rest).All(s => sha.StartsWith(s.Value, StringComparison.OrdinalIgnoreCase));
    }
}

static class ArmCheckCommand
{
    internal const string Usage = """
          arm-check --pr-json FILE --repo DIR
              Offline decision only: may this pull request be armed for squash auto-merge? Reads a
              GraphQL PR snapshot and DIR's quality/merge-rule.yml and ruleset-main.json. Prints
              "arm: yes head=<oid>" (exit 0) or one "arm: no reason=<code>" line per refusal
              (exit 1); 2 = usage or unreadable input. Never arms, merges or calls GitHub.
        """;

    // A new pull request's WHOLE cap; a fix round (a receipt on an earlier head) may reach the hard
    // cap, which nothing passes. Either is lowered to merge-rule's size_cap hard limit for the class,
    // which dropped below 600 for sensitive changes on Dec 15. A sensitive pull request over the soft
    // cap still arms, with a warning.
    const long NewCap = 460, HardCap = 600, SensitiveSoft = 400;

    [QualityCommand("arm-check", Usage, 12)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output);

    public static int Run(IReadOnlyList<string> args, TextWriter output, Func<string, string?>? variable = null)
    {
        variable ??= Environment.GetEnvironmentVariable;
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < args.Count && args[i] is "--pr-json" or "--repo"; i += 2)
            options.TryAdd(args[i], args[i + 1]);
        if (args.Count != 4 || options.Count != 2)
        {
            output.WriteLine("arm-check: usage: arm-check --pr-json FILE --repo DIR");
            return 2;
        }
        MergeRuleConfig config;
        (string Context, long App)[] required;
        JsonDocument snapshot;
        try
        {
            config = MergeRuleConfig.Load(Path.Combine(options["--repo"], "quality", "merge-rule.yml"));
            using (var ruleset = JsonDocument.Parse(File.ReadAllText(Path.Combine(options["--repo"], "quality", "ruleset-main.json"))))
                required = ruleset.RootElement.GetProperty("rules").EnumerateArray()
                    .Where(r => r.GetProperty("type").GetString() == "required_status_checks")
                    .SelectMany(r => r.GetProperty("parameters").GetProperty("required_status_checks").EnumerateArray())
                    .Select(c => (c.GetProperty("context").GetString() ?? "", c.GetProperty("integration_id").GetInt64()))
                    .Append((MergeRule.StatusContext, 0L)).DistinctBy(c => c.Item1).ToArray();
            snapshot = JsonDocument.Parse(File.ReadAllText(options["--pr-json"]));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or JsonException
            or FormatException or KeyNotFoundException or InvalidOperationException or YamlDotNet.Core.YamlException)
        {
            output.WriteLine($"arm-check: cannot read the snapshot, merge-rule.yml or ruleset-main.json ({e.GetType().Name}).");
            return 2;
        }
        using (snapshot)
        {
            var root = snapshot.RootElement;
            JsonElement repository = default;
            if (root.TryGetProperty("data", out var data))
            {
                repository = data.GetProperty("repository");
                root = repository.GetProperty("pullRequest");
            }
            List<string> no;
            string head = "", warning = "";
            try { no = Judge(config, required, root, CurrentGeneration(config, repository), out head, out warning); }
            catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException or JsonException)
            {
                no = [$"incomplete the snapshot lacks a field the decision needs ({e.GetType().Name})"];
            }
            if (warning.Length > 0)
                output.WriteLine($"warning: {warning}");
            // Freshness enforced (FRESHNESS_RULE=on; owner, Dec 17), as merge-rule judges it: a stale tested base never arms, and
            // an unreadable age refuses like any other reason. Staleness ALONE (nothing else refused, or only merge-rule's own
            // failure whose whole description is the stale reason) prints one line instead, the line a refresh acts on.
            string? staleOnly = null;
            if (MergeRuleCommand.FreshnessEnforced(variable("FRESHNESS_RULE")))
            {
                var unreadable = "freshness stale: tested base age unreadable";
                try
                {
                    var facts = MergeRuleCommand.ParseFacts(root, config);
                    var now = DateTimeOffset.UtcNow;
                    if (facts.BaseRef != config.Base || MergeRuleCommand.Stale(facts, now, MergeRuleCommand.FreshnessMaxAge(variable("FRESHNESS_MAX_AGE_HOURS"))) is not { } stale) { }
                    else if (facts.TestedAt is { } at && (no.Count == 0 || no.Count == 1 && StaleVerdict(config, facts, no[0])))
                        staleOnly = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                            $"arm: no reason=stale head={head} base={TestedBase(repository, at)} age-hours={(now - at).TotalHours:0.0} run={facts.TestedRunId}");
                    else
                        no.Add(facts.TestedAt is null ? unreadable : $"freshness {stale}");
                }
                catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException or JsonException) { no.Add(unreadable); }
            }
            var yes = no.Count == 0 && staleOnly is null;
            // Freshness shadow (#8304 D3), only with FRESHNESS_RULE=shadow: logged beside the answer, never part of it; commits behind needs main's history, which arm-check doesn't read.
            if (MergeRuleCommand.FreshnessOn(variable("FRESHNESS_RULE")))
            {
                try
                {
                    var facts = MergeRuleCommand.ParseFacts(root, config);
                    var maxAge = MergeRuleCommand.FreshnessMaxAge(variable("FRESHNESS_MAX_AGE_HOURS"));
                    output.WriteLine(MergeRuleCommand.FreshnessLine(facts, $"arm={(yes ? "yes" : "no")}", DateTimeOffset.UtcNow, maxAge, () => null));
                }
                catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException or JsonException)
                {
                    output.WriteLine($"freshness (shadow): head={(head.Length > 0 ? head : "unknown")} arm={(yes ? "yes" : "no")} unreadable");
                }
            }
            if (yes)
            {
                output.WriteLine($"arm: yes head={head}");
                return 0;
            }
            if (staleOnly is not null)
            {
                output.WriteLine(staleOnly);
                return 1;
            }
            foreach (var reason in no)
                output.WriteLine($"arm: no reason={MergeRule.Printable(reason)}");
            return 1;
        }
    }

    // Barrier slice 3: the main generation merge-rule last judged against, from the merge-rule-generation checkpoint on
    // main's head (pending while a sweep judges it, success once drained). Missing, foreign or malformed: none, so nothing arms.
    internal static string? CurrentGeneration(MergeRuleConfig config, JsonElement repository) =>
        repository.ValueKind == JsonValueKind.Object && repository.TryGetProperty("main", out var main) && main.ValueKind == JsonValueKind.Object
        && main.TryGetProperty("target", out var target) && target.ValueKind == JsonValueKind.Object
        && target.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object
        && status.TryGetProperty("context", out var checkpoint) && checkpoint.ValueKind == JsonValueKind.Object
        && checkpoint.TryGetProperty("creator", out var creator) && creator.ValueKind == JsonValueKind.Object
        && creator.TryGetProperty("login", out var login) && login.GetString() == config.StatusPoster
        && checkpoint.GetProperty("state").GetString() is "PENDING" or "SUCCESS"
        && checkpoint.GetProperty("description").GetString() is { } generation && Regex.IsMatch(generation, @"\A[0-9a-f]{64}\z")
            ? generation[..16] : null;

    // Merge-rule's own refusal is the only one, and all it says is the stale reason (its description capitalised, nothing joined to it).
    static bool StaleVerdict(MergeRuleConfig config, PullRequestFacts pr, string refusal) =>
        refusal.StartsWith($"{MergeRule.StatusContext} {MergeRule.StatusContext} is not success", StringComparison.Ordinal)
        && pr.Statuses.Where(s => s.Context == MergeRule.StatusContext && s.Creator == config.StatusPoster).OrderByDescending(s => s.CreatedAt).FirstOrDefault()
            is { State: "failure", Description: { } said } && Regex.IsMatch(said, @"\AStale: tested base \d+\.\d h old \(max \d+(\.\d+)? h\)\z");

    // The newest commit of main at or before the tested run's creation, if the snapshot's history of main reaches that far back.
    static string TestedBase(JsonElement repository, DateTimeOffset testedAt)
    {
        try
        {
            return repository.GetProperty("main").GetProperty("target").GetProperty("history").GetProperty("nodes").EnumerateArray()
                .Select(c => (Oid: c.GetProperty("oid").GetString() ?? "", At: c.GetProperty("committedDate").GetDateTimeOffset()))
                .Where(c => c.At <= testedAt && Regex.IsMatch(c.Oid, @"\A[0-9a-f]{40}\z")).OrderByDescending(c => c.At).Select(c => c.Oid).FirstOrDefault() ?? "unknown";
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException) { return "unknown"; }
    }

    static List<string> Judge(MergeRuleConfig config, (string Context, long App)[] required, JsonElement json, string? generation, out string head, out string warning)
    {
        var pr = MergeRuleCommand.ParseFacts(json, config);
        head = pr.HeadSha;
        warning = "";
        var no = new List<string>();
        var commit = json.GetProperty("commits").GetProperty("nodes")[0].GetProperty("commit");
        var suites = commit.GetProperty("checkSuites");
        var threads = json.GetProperty("reviewThreads");
        var files = json.GetProperty("files");
        var closing = json.GetProperty("closingIssuesReferences");

        // Completeness: every collection the decision reads says it is whole (totalCount equals what
        // was returned), every thread carries its first comment, and merge-rule's parser read it all.
        if (!Regex.IsMatch(head, @"\A[0-9a-f]{40}\z") || commit.GetProperty("oid").GetString() != head
            || json.GetProperty("title").ValueKind != JsonValueKind.String
            || commit.GetProperty("status").GetProperty("contexts").ValueKind != JsonValueKind.Array
            || !pr.FullyRead || !pr.LabelsComplete || pr.Checks.Any(c => c.Detail?.Contains("than the rule reads", StringComparison.Ordinal) == true)
            || new[] { json.GetProperty("labels"), threads, files, closing, suites }
                .Concat(suites.GetProperty("nodes").EnumerateArray().Select(s => s.GetProperty("checkRuns"))).Any(c => !Complete(c))
            || threads.GetProperty("nodes").EnumerateArray().Any(t => t.GetProperty("comments").GetProperty("nodes").GetArrayLength() == 0))
            no.Add($"incomplete the snapshot of {head} is not provably whole");

        // Guard 0: an open, ready, same-repository pull request into main whose required checks are
        // green on the head from their ruleset integration: merge-rule as its App's status (the
        // configured status_poster), every other check as a check run of that integration's suite.
        if (pr.State != "OPEN") no.Add($"not-open state={pr.State}");
        if (pr.IsDraft) no.Add("draft");
        if (json.GetProperty("isCrossRepository").GetBoolean()) no.Add("fork");
        if (pr.BaseRef != config.Base) no.Add($"base {pr.BaseRef} is not {config.Base}");
        foreach (var (context, app) in required)
        {
            var verdict = pr.Statuses.Where(s => s.Context == MergeRule.StatusContext && s.Creator == config.StatusPoster)
                .OrderByDescending(s => s.CreatedAt).FirstOrDefault();
            var green = context == MergeRule.StatusContext
                ? verdict?.State == "success"
                : suites.GetProperty("nodes").EnumerateArray()
                    .Where(s => s.TryGetProperty("app", out var a) && a.ValueKind == JsonValueKind.Object
                        && a.TryGetProperty("databaseId", out var id) && id.GetInt64() == app)
                    .Select(s => (Suite: s, Runs: s.GetProperty("checkRuns").GetProperty("nodes").EnumerateArray()
                        .Where(r => r.GetProperty("name").GetString() == context).ToList()))
                    .Where(s => s.Runs.Count > 0)
                    // Between runs, as merge-rule reads the head's: the newest whose run didn't finish cancelled (Dec 15: a
                    // cancelled duplicate hid the older run's green one), the newest when every one was. Within the run its
                    // latest attempt, so a cancelled retry is never passed over for an earlier green one.
                    .OrderBy(s => s.Suite.GetProperty("status").GetString() == "COMPLETED" && s.Suite.GetProperty("conclusion").GetString() == "CANCELLED" ? 1 : 0)
                    .ThenByDescending(s => s.Suite.TryGetProperty("workflowRun", out var w) && w.ValueKind == JsonValueKind.Object
                        ? w.GetProperty("databaseId").GetInt64() : s.Runs.Max(r => r.GetProperty("databaseId").GetInt64()))
                    .Select(s => s.Runs.MaxBy(r => r.GetProperty("databaseId").GetInt64()))
                    .FirstOrDefault() is { ValueKind: JsonValueKind.Object } run
                    && run.GetProperty("status").GetString() == "COMPLETED" && run.GetProperty("conclusion").GetString() == "SUCCESS";
            if (!green)
                no.Add($"{(context == MergeRule.StatusContext ? context : "required-check")} {context} is not success on {head}");
            // A success judged against another main generation is stale (Engineering ruling A, Dec 14): never arm on it.
            else if (context == MergeRule.StatusContext && (generation is null || MergeRuleCommand.GenerationTag(verdict!.TargetUrl) != generation))
                no.Add(generation is null
                    ? $"merge-rule main's merge-rule-generation checkpoint is missing or unreadable, so no success on {head} is provably current"
                    : $"merge-rule success on {head} was judged against generation {MergeRuleCommand.GenerationTag(verdict!.TargetUrl) ?? "none"}, not main's current {generation}");
        }

        // Guard 5: merge-rule's hold labels.
        foreach (var label in pr.Labels.Where(l => config.HoldLabels.Contains(l, StringComparer.OrdinalIgnoreCase)))
            no.Add($"hold label '{label}'");

        // Guard 1: a closing reference is an issue's last slice only when the label says so.
        if (closing.GetProperty("nodes").GetArrayLength() > 0
            && !pr.Labels.Contains(config.AutoArm.LastSliceLabel, StringComparer.OrdinalIgnoreCase))
            no.Add($"closes-issue without the '{config.AutoArm.LastSliceLabel}' label");

        // Guard 2: any receipt present on the head must be clean (Quality's positive format, see
        // AutoArmConfig.Clean), and no open thread is P1 (its first comment contains "P1").
        var receiptContexts = new[] { config.IndependentReview.Context, config.CopilotWaiver.SecondReview };
        var receipts = receiptContexts.Select(c => MergeRule.LatestReceipt(config, pr, c)).ToArray();
        var at = head;
        // GraphQL shows only each context's newest status: one not from an allowed poster may hide
        // a failed receipt beneath it (merge-rule reads the REST history then), so it refuses here.
        if (MergeRuleCommand.ReceiptsHidden(config, pr))
            no.Add("incomplete a receipt context's newest status isn't an allowed poster's, so it may hide a failed receipt");
        var earlier = EarlierReceipts(config, json, head, receiptContexts, out var commitList);
        foreach (var receipt in receipts.OfType<StatusFact>().Where(r => !config.AutoArm.Clean(r, at, earlier, commitList)))
            no.Add($"receipt-not-clean {receipt.Context} is {receipt.State} on {head}: {receipt.Description}");
        if (threads.GetProperty("nodes").EnumerateArray().Any(t => !t.GetProperty("isResolved").GetBoolean()
            && t.GetProperty("comments").GetProperty("nodes").EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } first
            && (first.GetProperty("body").GetString() ?? "").Contains("P1", StringComparison.Ordinal)))
            no.Add("p1-thread an unresolved review thread is marked P1");

        // Guard 3: no new PowerShell: an added or copied script, a rename into .ps1, or added .ps1
        // lines. A rename or copy that doesn't name its previous path refuses.
        var changed = files.GetProperty("nodes").EnumerateArray().Select(f => (Path: f.GetProperty("path").GetString() ?? "",
            Added: f.GetProperty("additions").GetInt64(), Deleted: f.GetProperty("deletions").GetInt64(),
            Change: f.GetProperty("changeType").GetString() ?? "",
            Previous: f.TryGetProperty("previousPath", out var old) && old.ValueKind == JsonValueKind.String ? old.GetString() : null)).ToList();
        if (changed.Count == 0 || changed.Any(f => f.Change is "RENAMED" or "COPIED" && string.IsNullOrEmpty(f.Previous)))
            no.Add("incomplete the file list is empty or a rename lacks its previous path");
        static bool Ps1(string? path) => path?.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) == true;
        foreach (var f in changed.Where(f => Ps1(f.Path) && (f.Added > 0 || f.Change is "ADDED" or "COPIED"
            || (f.Change == "RENAMED" && !Ps1(f.Previous)))))
            no.Add($"ps1 {MergeRule.Printable(f.Path)} {f.Change.ToLowerInvariant()} +{f.Added}");

        // Guard 4: size. A fix round is a pull request whose complete commit history (the optional
        // `history`, oldest first, ending at the head) has a receipt from an allowed poster on an
        // earlier commit; anything else is a new pull request.
        var whole = changed.Sum(f => f.Added + f.Deleted);
        var sensitive = MergeRule.MarkedSecurity(config, pr)
            || MergeRule.SensitiveFiles(config, changed.SelectMany(f => new[] { f.Path, f.Previous ?? f.Path })).Count > 0;
        var fixRound = false;
        if (json.TryGetProperty("history", out var history))
        {
            var commits = history.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("commit")).ToList();
            if (!Complete(history) || commits.Count == 0 || commits[^1].GetProperty("oid").GetString() != head)
                no.Add("incomplete the commit history is cut short or doesn't end at the head");
            else
                fixRound = commits.SkipLast(1).Any(c => c.GetProperty("status") is { ValueKind: JsonValueKind.Object } s
                    && s.GetProperty("contexts").EnumerateArray().Any(x => receiptContexts.Contains(x.GetProperty("context").GetString())
                        && x.GetProperty("creator") is { ValueKind: JsonValueKind.Object } who
                        && config.IndependentReview.Posters.Contains(who.GetProperty("login").GetString() ?? "", StringComparer.OrdinalIgnoreCase)));
        }
        var band = config.SizeCap is { } sizeCap ? (sensitive ? sizeCap.Sensitive : sizeCap.NonSensitive) : null;
        var cap = Math.Min(fixRound ? HardCap : NewCap, band?.Hard ?? HardCap);
        var soft = sensitive ? config.SizeCap?.Sensitive.Soft ?? SensitiveSoft : long.MaxValue;
        if (whole > cap)
            no.Add($"size WHOLE={whole} over {cap}{(sensitive ? " (sensitive)" : "")}");
        else if (whole > soft)
            warning = $"sensitive WHOLE={whole} is over the soft {soft}";

        // Guard 7: a sensitive change needs both receipts clean, each with its context's model prefix.
        if (sensitive && !receipts.All(r => config.AutoArm.Clean(r, at, earlier, commitList)))
            no.Add($"families a sensitive change needs both receipts clean on {head}: "
                + string.Join(", ", config.AutoArm.ReceiptPrefixes.Select(p => $"{p.Key} {p.Value}*")));
        return no;
    }

    // The receipts on this pull request's own earlier commits (its complete `history`, oldest first, ending at the head),
    // each context's newest from an allowed poster. A history that is missing, cut short or not ending at the head gives
    // none, so a DELTA read never counts on it. commitList is every commit on it, receipts or not.
    static List<(string Oid, StatusFact Receipt)> EarlierReceipts(MergeRuleConfig config, JsonElement json, string head, string[] contexts, out List<string> commitList)
    {
        commitList = [];
        if (!json.TryGetProperty("history", out var history) || !Complete(history))
            return [];
        var commits = history.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("commit")).ToList();
        if (commits.Count == 0 || commits[^1].GetProperty("oid").GetString() != head)
            return [];
        commitList = [.. commits.Select(c => c.GetProperty("oid").GetString() ?? "")];
        return [.. commits.SkipLast(1)
            .Where(c => c.GetProperty("status") is { ValueKind: JsonValueKind.Object })
            .SelectMany(c => c.GetProperty("status").GetProperty("contexts").EnumerateArray().Select(x => (Oid: c.GetProperty("oid").GetString() ?? "", Status: x)))
            .Where(x => contexts.Contains(x.Status.GetProperty("context").GetString())
                && x.Status.TryGetProperty("creator", out var who) && who.ValueKind == JsonValueKind.Object
                && config.IndependentReview.Posters.Contains(who.GetProperty("login").GetString() ?? "", StringComparer.OrdinalIgnoreCase))
            .Select(x => (x.Oid, new StatusFact(x.Status.GetProperty("context").GetString()!,
                (x.Status.TryGetProperty("state", out var s) ? s.GetString() ?? "" : "").ToLowerInvariant(),
                x.Status.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null,
                x.Status.GetProperty("creator").GetProperty("login").GetString(), DateTimeOffset.MinValue)))];
    }

    static bool Complete(JsonElement connection) => connection.TryGetProperty("totalCount", out var total)
        && total.ValueKind == JsonValueKind.Number && total.GetInt32() == connection.GetProperty("nodes").GetArrayLength();
}
