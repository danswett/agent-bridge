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
        var verdicts = new List<object>();
        foreach (var answer in AssessCompleted(session, prs.GroupBy(p => p.HeadSha.ToLowerInvariant()).ToList(), clock, drainFailures))
        {
            var judged = Judged(answer.Facts, answer.Sha, cut);
            if (judged.Count == 0) continue;
            var combined = MergeRule.Combine(judged);
            // A verdict is only ever for the head and the main generation it was judged against.
            verdicts.Add(new { Head = answer.Sha, Generation = generation, combined.State, combined.Description,
                PullRequests = judged.Select(j => j.Pr.Number).Order().ToArray() });
        }
        string? manifest = null, notPlannable = null;
        try
        {
            if (origin.BaseCommit is null) throw new InvalidOperationException("main's commit is not fetched");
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
        return cut is null && notPlannable is null ? 0 : 1;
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
