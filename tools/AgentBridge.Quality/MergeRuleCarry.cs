using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

// Carrying the generation checkpoint to a merge commit (publication barrier, S-A). Engineering, Dec 17: "S-A carries under
// conditions 2 to 5, i.e. exactly when a sweep would record the same generation, and the status says carried." A squash
// onto main M makes commit C with no checkpoint, so nothing else merges until a sweep. The generation hashes main's CI
// evidence, not its head: a job of its own records it on C, as the pending checkpoint a sweep would post first. That job
// holds the status poster's token and no merging one ("No job may hold both 'can merge' and 'can post merge-rule'"), and
// is handed C, M, the pull request and the generation as text it does not trust: each is re-derived from GitHub here.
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

    // Run after the merge and under the global writer's lock (merge-rule.yml's carry job takes the sweeps' group), so
    // session.Main and generation are main's evidence as a sweep starting now would read and hash them, and no sweep writes
    // a checkpoint meanwhile. Nothing is judged; the one write is the checkpoint, pending (only a sweep's drain completes a
    // generation). Exit 0 whether it carried or a condition did not hold ("carry: no", the sweep records that main); 1 when
    // GitHub or the rules could not be read, an argument is malformed, or the post failed.
    static int Carry(Session session, CheckoutFacts origin, Dictionary<string, string> options, string spec, string generation, string configPath, TextWriter output)
    {
        if (!options.TryGetValue("sha", out var commit) || !options.ContainsKey("post") || options.ContainsKey("allow-non-main") || options.ContainsKey("coalesce"))
            throw new ArgumentException("--carry MAIN,PR,GENERATION needs --sha COMMIT and --post, main's own evaluator, and no --coalesce.");
        var parts = spec.Split(',');
        var fault = true;
        string? Refusal()
        {
            if (parts.Length != 3 || !IsCommitSha(commit) || !IsCommitSha(parts[0]) || SameSha(commit, parts[0])
                || !Regex.IsMatch(parts[1], @"\A[1-9][0-9]{0,8}\z") || !Regex.IsMatch(parts[2], @"\A[0-9a-f]{64}\z")) return "malformed-input";
            var (main, judged) = (parts[0], parts[2]);
            if (origin.Dirty || origin.OtherRules || origin.BaseCommit is null || !SameSha(origin.Head, origin.BaseCommit)) return "the evaluator and rules are not main's";
            if (session.Main.State == "error") return "main's CI could not be read";
            fault = false;
            if (generation != judged) return $"superseded: main's evidence now hashes to generation {generation[..16]}, not {judged[..16]}";
            // Condition 2, from the immutable pair alone: C as GitHub stores it, its parents and its diff against its one
            // parent, every page, each entry's name and previous name. Never the pull request's file list, which follows
            // whatever its head is when read. A page that can't be read, or a diff past GitHub's 3,000 files, carries nothing.
            var paths = new List<string>();
            try
            {
                for (var page = 1; ; page++)
                {
                    using var stored = session.Rest($"repos/{session.Slug}/commits/{commit}?per_page=100&page={page}");
                    var parents = stored.RootElement.GetProperty("parents").EnumerateArray().Select(parent => parent.GetProperty("sha").GetString() ?? "").ToList();
                    if (!SameSha(stored.RootElement.GetProperty("sha").GetString() ?? "", commit) || parents.Count != 1 || !SameSha(parents[0], main)) return $"{Short(commit)}'s only parent is not {Short(main)}";
                    var files = stored.RootElement.GetProperty("files").EnumerateArray().ToList();
                    foreach (var file in files)
                        paths.AddRange(new[] { "filename", "previous_filename" }.Where(name => file.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String).Select(name => file.GetProperty(name).GetString()!));
                    if (files.Count < 100) break;
                    if (page == 30) return "paths-unreadable: the merge changed 3,000 files or more";
                }
                if (paths.Count == 0) return "paths-unreadable: the merge commit names no changed file";
                if (RuleInputs(session.Config, Catalog.Load(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath))!, "catalog.yml")), paths) is [var input, ..])
                    return $"rule-input {input}: a sweep judges with the new rules and records this main";
            }
            catch (Exception e) when (IsReadFailure(e) || e is IOException or YamlDotNet.Core.YamlException)
            {
                fault = true;
                return $"paths-unreadable: {e.Message}";
            }
            using var head = session.Rest($"repos/{session.Slug}/git/ref/heads/{session.Config.Base}");
            if (!SameSha(head.RootElement.GetProperty("object").GetProperty("sha").GetString() ?? "", commit)) return $"{session.Config.Base} has moved past {Short(commit)}";
            // M's checkpoint, by the status poster, still names this generation (what arm-check matched before the merge).
            var recorded = ReadCheckpointHistory(session, main, "merge-rule-generation");
            if (recorded.Count >= CheckpointStatusLimit - 1 || recorded.Current.ValueKind != JsonValueKind.Object || recorded.Current.GetProperty("description").GetString() != judged
                || recorded.Current.GetProperty("state").GetString() is not ("pending" or "success")) return $"{Short(main)}'s checkpoint does not name generation {judged[..16]}";
            // Last, just before the post: C has no checkpoint of the status poster's at all. One that is there, of any
            // generation or state, is a sweep's and newer than this read of main; posting over it could put back a generation
            // main has left. Checkpoints are written under the global writer's lock, which this run holds.
            if (ReadCheckpointHistory(session, commit, "merge-rule-generation").Current.ValueKind == JsonValueKind.Object) return $"already-recorded: {Short(commit)} has a checkpoint";
            return null;
        }
        string? refusal;
        try { refusal = Refusal(); }
        catch (Exception e) when (IsReadFailure(e)) { (refusal, fault) = ($"GitHub could not be read ({e.Message})", true); }
        if (refusal is null)
            try { session.GitHub.PostStatus(session.Slug, commit, "pending", "merge-rule-generation", parts[2], CarriedUrl(options.GetValueOrDefault("target-url"), parts[0], int.Parse(parts[1], CultureInfo.InvariantCulture), parts[2])); }
            catch (Exception e) when (e is InvalidOperationException or OperationCanceledException) { (refusal, fault) = ($"the checkpoint could not be posted ({e.Message})", true); }
        var line = refusal is null ? $"carry: yes generation {parts[2][..16]} carried from {Short(parts[0])} to {Short(commit)} by #{parts[1]}" : $"carry: no reason={MergeRule.Printable(refusal)}";
        output.WriteLine(line);
        if (options.TryGetValue("summary", out var summary) && summary.Length > 0) File.AppendAllText(summary, line + "\n");
        return refusal is null || !fault ? 0 : 1;
    }

    static string Short(string sha) => MergeRule.Short(sha);
}
