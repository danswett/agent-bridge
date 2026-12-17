using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace AgentBridge.Quality;

// The publication barrier's first slice (docs/design/merge-rule-publication-barrier.md, Engineering's plan of Dec 14):
// plan only. Judges every open head against the main generation it read and writes the result to a file, beside the
// manifest the publishers will join on when this generation's authorized checkpoint can be identified. It posts no
// status, checkpoint or marker; nothing calls it yet, and the workflow still publishes through the global writer lock.
static partial class MergeRuleCommand
{
    static int WritePlan(Session session, CheckoutFacts origin, string configPath, string generation, string file,
        TextWriter output, Stopwatch clock, List<Exception> drainFailures, Func<string, string?> variable)
    {
        var config = session.Config;
        var (prs, cut) = FetchOpen(session);
        // The open list counts as complete only when it holds as many pull requests as GitHub says are open
        // into the base (stack members above it, slice 4, aren't in that count).
        if (cut is null && OpenTotal(session) is var total && total != prs.Count(p => p.StackBase is null))
            cut = $"listed {prs.Count(p => p.StackBase is null)} of {total} open pull requests";
        var listed = prs.GroupBy(p => p.HeadSha.ToLowerInvariant())
            .ToDictionary(g => g.Key, g => g.Select(p => p.Number).Order().ToArray(), StringComparer.Ordinal);
        var verdicts = new List<object>();
        var drift = new List<string>();
        var errors = session.Main.State == "error" ? 1 : 0;
        foreach (var answer in AssessCompleted(session, prs.GroupBy(p => p.HeadSha.ToLowerInvariant()).ToList(), clock, drainFailures))
        {
            var judged = Judged(answer.Facts, answer.Sha, cut);
            var numbers = judged.Select(j => j.Pr.Number).Order().ToArray();
            // A pull request that moved off this head (or onto it) while the plan read it: the plan can't stand for it.
            if (!listed.TryGetValue(answer.Sha.ToLowerInvariant(), out var expected) || !expected.SequenceEqual(numbers))
                drift.Add(MergeRule.Short(answer.Sha));
            if (judged.Count == 0) continue;
            var combined = MergeRule.Combine(judged);
            // Every pull request's own verdict: a shared head's worst can be another's failure, hiding an error.
            errors += judged.Count(j => j.Verdict.State == "error");
            // A verdict is only ever for the head and the main generation it was judged against.
            verdicts.Add(new { Head = answer.Sha, Generation = generation, combined.State, combined.Description, PullRequests = numbers });
        }
        string? manifest = null, notPlannable = null;
        try
        {
            if (origin.BaseCommit is null) throw new InvalidOperationException("main's commit is not fetched");
            if (drift.Count > 0) throw new InvalidOperationException($"pull requests moved while the plan read them ({string.Join(", ", drift)})");
            var source = new ManifestSource(session.Slug, config.Base, origin.Head, ConfigDigest(configPath), origin.BaseCommit,
                generation, long.TryParse(variable("GITHUB_RUN_ID"), out var run) ? run : 0,
                int.TryParse(variable("GITHUB_RUN_ATTEMPT"), out var attempt) ? attempt : 0, "sweep");
            manifest = PublicationManifest.Create(source, ReadCheckpointHistory(session, origin.BaseCommit, "merge-rule-generation").Current,
                config.StatusPoster, [.. prs.Select(p => (p.Number, p.HeadSha))], prs.Count, cut).Json;
        }
        catch (Exception e) when (e is InvalidOperationException || IsReadFailure(e))
        {
            notPlannable = e.Message;
        }
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            Version = 1,
            Generation = generation,
            MainCommit = origin.BaseCommit,
            Main = session.Main.State,
            Complete = cut is null,
            Verdicts = verdicts,
            Manifest = manifest is null ? (JsonElement?)null : JsonDocument.Parse(manifest).RootElement.Clone(),
            NotPlannable = notPlannable,
        }));
        output.WriteLine($"Planned {verdicts.Count} head(s) against generation {generation[..16]}; nothing posted."
            + (cut is null ? "" : $" The open list is cut short: {cut}.")
            + (notPlannable is null ? "" : $" No manifest: {notPlannable}"));
        output.WriteLine($"API: {session.Cost}.");
        if (errors > 0) output.WriteLine($"::warning::merge-rule: the plan judged {errors} head(s) or main as error.");
        return cut is null && notPlannable is null && errors == 0 ? 0 : 1;
    }

    const string OpenTotalQuery = """
        query($owner: String!, $name: String!, $base: String!) {
          repository(owner: $owner, name: $name) { pullRequests(states: OPEN, baseRefName: $base) { totalCount } }
        }
        """;

    static int OpenTotal(Session session)
    {
        var (owner, name) = Split(session.Slug);
        using var doc = session.GraphQL(OpenTotalQuery, new Dictionary<string, object> { ["owner"] = owner, ["name"] = name, ["base"] = session.Config.Base });
        return doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequests").GetProperty("totalCount").GetInt32();
    }

    // The rules the plan was judged by: main's merge-rule.yml and catalog.yml, byte for byte.
    static string ConfigDigest(string configPath)
    {
        var catalog = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath))!, "catalog.yml");
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(File.ReadAllBytes(configPath));
        if (File.Exists(catalog)) sha.AppendData(File.ReadAllBytes(catalog));
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }
}
