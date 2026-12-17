using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

// Carrying the generation checkpoint to a merge commit (publication barrier, S-A). Engineering, Dec 17: "S-A carries under
// conditions 2 to 5, i.e. exactly when a sweep would record the same generation, and the status says carried." A squash
// onto main M makes commit C with no checkpoint, so nothing else merges until a sweep. The generation hashes main's CI
// evidence, not its head: the merge job records it on C at once, as the pending checkpoint a sweep would post first.
static partial class MergeRuleCommand
{
    /// <summary>
    /// Rule inputs, in one place: merge-rule's sensitive_paths (quality/**, tools/AgentBridge.Quality/** and every source
    /// linked into it, .github/**, the build's inputs) and the catalog's global_triggers (what the required-jobs plan runs
    /// the whole ring for). Condition 2: "The PR touched no rule input: quality/**, tools/AgentBridge.Quality/**, .github/**,
    /// and also any file merge-rule.yml or the required-jobs plan reads." Such a merge is left to the sweep under the new rules.
    /// </summary>
    internal static List<string> RuleInputs(MergeRuleConfig config, Catalog catalog, IEnumerable<string> paths)
    {
        var plan = catalog.GlobalTriggers.Select(trigger => new Glob(trigger, ignoreCase: true)).ToList();
        var all = paths.Distinct(StringComparer.Ordinal).ToList();
        return MergeRule.SensitiveFiles(config, all).Union(all.Where(path => plan.Any(glob => glob.IsMatch(path))), StringComparer.Ordinal).ToList();
    }

    /// <summary>The carried checkpoint's target_url: it names M, the pull request and the generation. Its description stays the bare generation, which arm-check and every writer match.</summary>
    internal static string? CarriedUrl(string? url, string main, int pr, string generation) =>
        string.IsNullOrEmpty(url) ? url : WithGeneration($"{url}{(url.Contains('?', StringComparison.Ordinal) ? '&' : '?')}carried-from={main}&pr={pr.ToString(CultureInfo.InvariantCulture)}", generation);

    // Called after the merge, so session.Main and generation are main's evidence as a sweep starting now would read and hash
    // them (condition 3: "Main's evidence, re-read at merge time, hashes to the same generation."). Nothing is judged and no
    // head status is posted; the one write is the checkpoint, by the status poster's token, pending (never success: only a
    // sweep's drain completes a generation, and its success replaces this status).
    static int Carry(Session session, CheckoutFacts origin, Dictionary<string, string> options, string spec, string generation, TextWriter output)
    {
        var parts = spec.Split(',');
        if (!options.TryGetValue("sha", out var commit) || !options.ContainsKey("post") || options.ContainsKey("allow-non-main") || options.ContainsKey("coalesce")
            || parts.Length != 3 || !IsCommitSha(commit) || !IsCommitSha(parts[0]) || SameSha(commit, parts[0])
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var pr) || !Regex.IsMatch(parts[2], @"\A[0-9a-f]{64}\z"))
            throw new ArgumentException("--carry MAIN,PR,GENERATION needs --sha COMMIT and --post, main's own evaluator, and no --coalesce.");
        var (main, judged) = (parts[0], parts[2]);
        string? Refusal()
        {
            if (origin.Dirty || origin.OtherRules || origin.BaseCommit is null || !SameSha(origin.Head, origin.BaseCommit)) return "the evaluator and rules are not main's";
            if (session.Main.State == "error") return "main's CI could not be read";
            if (generation != judged) return $"main's evidence now hashes to generation {generation[..16]}, not {judged[..16]}";
            // Condition 2: "The commit's only parent is M." And it is still main's head: a checkpoint elsewhere records nothing.
            using var history = session.Rest($"repos/{session.Slug}/commits?sha={commit}&per_page=1");
            var top = history.RootElement.EnumerateArray().First();
            var parents = top.GetProperty("parents").EnumerateArray().Select(parent => parent.GetProperty("sha").GetString() ?? "").ToList();
            if (!SameSha(top.GetProperty("sha").GetString() ?? "", commit) || parents.Count != 1 || !SameSha(parents[0], main)) return $"{Short(commit)}'s only parent is not {Short(main)}";
            using var head = session.Rest($"repos/{session.Slug}/git/ref/heads/{session.Config.Base}");
            if (!SameSha(head.RootElement.GetProperty("object").GetProperty("sha").GetString() ?? "", commit)) return $"{session.Config.Base} has moved past {Short(commit)}";
            // M's checkpoint, by the status poster, still names this generation (what arm-check matched before the merge).
            var recorded = ReadCheckpointHistory(session, main, "merge-rule-generation");
            if (recorded.Count >= CheckpointStatusLimit - 1 || recorded.Current.ValueKind != JsonValueKind.Object || recorded.Current.GetProperty("description").GetString() != judged
                || recorded.Current.GetProperty("state").GetString() is not ("pending" or "success")) return $"{Short(main)}'s checkpoint does not name generation {judged[..16]}";
            return null;
        }
        string? refusal;
        try { refusal = Refusal(); }
        catch (Exception e) when (IsReadFailure(e)) { refusal = $"GitHub could not be read ({e.Message})"; }
        if (refusal is null)
            try { session.GitHub.PostStatus(session.Slug, commit, "pending", "merge-rule-generation", judged, CarriedUrl(options.GetValueOrDefault("target-url"), main, pr, judged)); }
            catch (Exception e) when (e is InvalidOperationException or OperationCanceledException) { refusal = $"the checkpoint could not be posted ({e.Message})"; }
        output.WriteLine(refusal is null ? $"carry: yes generation {judged[..16]} carried from {Short(main)} to {Short(commit)} by #{pr}" : $"carry: no reason={MergeRule.Printable(refusal)}");
        return refusal is null ? 0 : 1;
    }

    static string Short(string sha) => MergeRule.Short(sha);
}
