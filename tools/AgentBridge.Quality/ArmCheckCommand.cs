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
    /// it, then the model's version, then " CLEAN FULL exact head". Opus and Copilot never count.
    /// </summary>
    public Dictionary<string, string> ReceiptPrefixes { get; set; } = new(StringComparer.Ordinal)
    {
        ["independent-review"] = "gpt-",
        ["independent-review-2"] = "claude-sonnet-",
    };

    // Quality's ruling: the context carries the family. The config may restate these, never change them.
    static readonly string[] Families = ["gpt-", "claude-sonnet-"];

    public void Validate(MergeRuleConfig config)
    {
        var contexts = new[] { config.IndependentReview.Context, config.CopilotWaiver.SecondReview };
        if (string.IsNullOrWhiteSpace(LastSliceLabel) || ReceiptPrefixes is null || ReceiptPrefixes.Count != 2
            || contexts.Where((c, i) => ReceiptPrefixes.GetValueOrDefault(c) != Families[i]).Any())
            throw new FormatException("auto_arm needs a last_slice_label, and receipt_prefixes may only restate "
                + $"{contexts[0]}: {Families[0]} and {contexts[1]}: {Families[1]}.");
    }

    public bool Clean(StatusFact? receipt) => receipt is { State: "success", Description: { } text }
        && ReceiptPrefixes.TryGetValue(receipt.Context, out var prefix)
        && Regex.IsMatch(text, @"\A" + Regex.Escape(prefix) + @"\S+ CLEAN FULL exact head", RegexOptions.CultureInvariant)
        && !text.Contains("NOT CLEAN", StringComparison.OrdinalIgnoreCase) && !text.Contains("opus", StringComparison.OrdinalIgnoreCase);
}

static class ArmCheckCommand
{
    internal const string Usage = """
          arm-check --pr-json FILE --repo DIR
              Offline decision only: may this pull request be armed for squash auto-merge? Reads a
              GraphQL PR snapshot and DIR's quality/merge-rule.yml and ruleset-main.json. Prints
              "arm: yes head=<oid>" (exit 0) or one "arm: no reason=<code>" line per refusal
              (exit 1); 2 = usage or unreadable input. Never arms, merges or calls GitHub.
          arm-check --stack-json FILE --pr-json FILE... --repo DIR
              Stack mode (merge queue): FILE is REST's stacks for the pull request, and one
              snapshot per open member. Yes, naming the top's head, only when every open member
              passes on its own head, based on the member below (main for the lowest).
        """;

    // A new pull request's WHOLE cap; a fix round (a receipt on an earlier head) may reach the hard
    // cap, which nothing passes. Either is lowered to merge-rule's size_cap hard limit for the class,
    // which dropped below 600 for sensitive changes on Dec 15. A sensitive pull request over the soft
    // cap still arms, with a warning.
    const long NewCap = 460, HardCap = 600, SensitiveSoft = 400;

    [QualityCommand("arm-check", Usage, 12)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output);

    public static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        var files = new List<string>();
        string? repo = null, stackFile = null;
        var ok = args.Count % 2 == 0;
        for (var i = 0; ok && i < args.Count; i += 2)
            switch (args[i])
            {
                case "--pr-json": files.Add(args[i + 1]); break;
                case "--repo" when repo is null: repo = args[i + 1]; break;
                case "--stack-json" when stackFile is null: stackFile = args[i + 1]; break;
                default: ok = false; break;
            }
        if (!ok || repo is null || files.Count == 0 || (stackFile is null && files.Count != 1))
        {
            output.WriteLine("arm-check: usage: arm-check [--stack-json FILE] --pr-json FILE... --repo DIR");
            return 2;
        }
        MergeRuleConfig config;
        (string Context, long App)[] required;
        var snapshots = new List<JsonDocument>();
        JsonDocument? stack = null;
        try
        {
            config = MergeRuleConfig.Load(Path.Combine(repo, "quality", "merge-rule.yml"));
            using (var ruleset = JsonDocument.Parse(File.ReadAllText(Path.Combine(repo, "quality", "ruleset-main.json"))))
                required = ruleset.RootElement.GetProperty("rules").EnumerateArray()
                    .Where(r => r.GetProperty("type").GetString() == "required_status_checks")
                    .SelectMany(r => r.GetProperty("parameters").GetProperty("required_status_checks").EnumerateArray())
                    .Select(c => (c.GetProperty("context").GetString() ?? "", c.GetProperty("integration_id").GetInt64()))
                    .Append((MergeRule.StatusContext, 0L)).DistinctBy(c => c.Item1).ToArray();
            foreach (var file in files)
                snapshots.Add(JsonDocument.Parse(File.ReadAllText(file)));
            stack = stackFile is null ? null : JsonDocument.Parse(File.ReadAllText(stackFile));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or JsonException
            or FormatException or KeyNotFoundException or InvalidOperationException or YamlDotNet.Core.YamlException)
        {
            snapshots.ForEach(s => s.Dispose());
            output.WriteLine($"arm-check: cannot read the snapshot, stack, merge-rule.yml or ruleset-main.json ({e.GetType().Name}).");
            return 2;
        }
        try
        {
            if (stack is null)
            {
                var (no, head, warning, _) = JudgeSnapshot(config, required, snapshots[0].RootElement, config.Base);
                return Verdict(output, no, head, warning);
            }
            return JudgeStack(output, config, required, stack.RootElement, snapshots);
        }
        finally
        {
            snapshots.ForEach(s => s.Dispose());
            stack?.Dispose();
        }
    }

    static int Verdict(TextWriter output, IReadOnlyList<string> no, string head, string warning)
    {
        if (warning.Length > 0)
            output.WriteLine($"warning: {warning}");
        if (no.Count == 0)
        {
            output.WriteLine($"arm: yes head={head}");
            return 0;
        }
        foreach (var reason in no)
            output.WriteLine($"arm: no reason={MergeRule.Printable(reason)}");
        return 1;
    }

    static JsonElement PullRequest(JsonElement root) =>
        root.TryGetProperty("data", out var data) ? data.GetProperty("repository").GetProperty("pullRequest") : root;

    static (List<string> No, string Head, string Warning, int Number) JudgeSnapshot(MergeRuleConfig config,
        (string Context, long App)[] required, JsonElement root, string baseRef)
    {
        string head = "", warning = "";
        var number = 0;
        try
        {
            var repository = root.TryGetProperty("data", out var data) ? data.GetProperty("repository") : default;
            var pr = PullRequest(root);
            number = pr.TryGetProperty("number", out var n) && n.ValueKind == JsonValueKind.Number ? n.GetInt32() : 0;
            var no = Judge(config, required, pr, CurrentGeneration(config, repository), baseRef, out head, out warning);
            return (no, head, warning, number);
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException or JsonException)
        {
            return ([$"incomplete the snapshot lacks a field the decision needs ({e.GetType().Name})"], head, warning, number);
        }
    }

    // Merge queue slice 3 (docs/design/merge-queue.md §3.5): a native stack lands by its top, as one group. The top is yes
    // only when the snapshots are exactly the stack's open members, each passes on its own head (the stack's, unmoved) and
    // is based on the member below (main for the lowest), and only the top closes an issue.
    static int JudgeStack(TextWriter output, MergeRuleConfig config, (string Context, long App)[] required, JsonElement stacks, List<JsonDocument> snapshots)
    {
        var no = new List<string>();
        var warnings = new List<string>();
        var head = "";
        try
        {
            var byNumber = snapshots.ToDictionary(s => PullRequest(s.RootElement).GetProperty("number").GetInt32(), s => s.RootElement);
            static int Number(JsonElement p) => p.GetProperty("number").GetInt32();
            var stack = (stacks.ValueKind == JsonValueKind.Array ? stacks.EnumerateArray().ToList() : [stacks])
                .FirstOrDefault(s => byNumber.Keys.All(n => s.GetProperty("pull_requests").EnumerateArray().Any(p => Number(p) == n)));
            var open = stack.ValueKind == JsonValueKind.Object
                ? stack.GetProperty("pull_requests").EnumerateArray().Where(p => p.GetProperty("state").GetString() == "open").ToList() : [];
            if (open.Count == 0 || stack.GetProperty("base").GetProperty("ref").GetString() != config.Base
                || !open.Select(Number).Order().SequenceEqual(byNumber.Keys.Order()))
                return Verdict(output, [$"stack the snapshots are not exactly the open members of one stack on {config.Base}"], "", "");
            for (var i = 0; i < open.Count; i++)
            {
                var number = Number(open[i]);
                var member = JudgeSnapshot(config, required, byNumber[number],
                    i == 0 ? config.Base : open[i - 1].GetProperty("head").GetProperty("ref").GetString() ?? "");
                if (member.Head != open[i].GetProperty("head").GetProperty("sha").GetString())
                    member.No.Add($"head-moved #{number}'s head is not the stack's");
                if (i < open.Count - 1 && PullRequest(byNumber[number]).GetProperty("closingIssuesReferences").GetProperty("nodes").GetArrayLength() > 0)
                    member.No.Add($"closes-issue #{number} is below the stack's top; only the last slice closes it");
                no.AddRange(member.No.Select(r => $"stack #{number} {r}"));
                warnings.AddRange(member.Warning.Length > 0 ? [$"#{number} {member.Warning}"] : []);
                head = member.Head;
            }
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException or JsonException or ArgumentException)
        {
            no.Add($"incomplete the stack or a member's snapshot lacks a field the decision needs ({e.GetType().Name})");
        }
        return Verdict(output, no, head, string.Join("; ", warnings));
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

    static List<string> Judge(MergeRuleConfig config, (string Context, long App)[] required, JsonElement json, string? generation, string baseRef, out string head, out string warning)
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
        if (pr.BaseRef != baseRef) no.Add($"base {pr.BaseRef} is not {baseRef}");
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
        // GraphQL shows only each context's newest status: one not from an allowed poster may hide
        // a failed receipt beneath it (merge-rule reads the REST history then), so it refuses here.
        if (MergeRuleCommand.ReceiptsHidden(config, pr))
            no.Add("incomplete a receipt context's newest status isn't an allowed poster's, so it may hide a failed receipt");
        foreach (var receipt in receipts.OfType<StatusFact>().Where(r => !config.AutoArm.Clean(r)))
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
        if (sensitive && !receipts.All(config.AutoArm.Clean))
            no.Add($"families a sensitive change needs both receipts clean on {head}: "
                + string.Join(", ", config.AutoArm.ReceiptPrefixes.Select(p => $"{p.Key} {p.Value}*")));
        return no;
    }

    static bool Complete(JsonElement connection) => connection.TryGetProperty("totalCount", out var total)
        && total.ValueKind == JsonValueKind.Number && total.GetInt32() == connection.GetProperty("nodes").GetArrayLength();
}
