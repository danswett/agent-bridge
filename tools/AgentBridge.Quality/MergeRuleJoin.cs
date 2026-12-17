using System.Text.Json;

namespace AgentBridge.Quality;

static partial class MergeRuleCommand
{
    // One exact-SHA publisher's report: main-produced transport data, never executable input or a credential.
    internal sealed record PublicationResult(string Manifest, long RunId, int Attempt, string Generation,
        string Sha, IReadOnlyList<int> Members, string Outcome);

    // Republish names still-current planned heads owed one fresh admitted POST; the join itself never posts.
    internal sealed record CompletionJoin(bool Complete, IReadOnlyList<string> Republish, IReadOnlyList<string> Reasons);

    // Preparatory result and completion join only: no caller, transport, job admission or checkpoint write.
    internal sealed partial class PublicationManifest
    {
        // Only a finished POST or an unchanged current status acknowledges a head. A cancelled POST may
        // still land later on its original SHA, so it is unpublished: never a completion acknowledgement.
        internal PublicationResult Result(string sha, HeadPublication publication) =>
            new(Identity, Source.RunId, Source.Attempt, Source.Generation, sha.ToLowerInvariant(),
                publication.Judged.Select(j => j.Pr.Number).Order().ToArray(),
                publication.Cancelled ? "cancelled" : publication.MainChanged ? "main-changed"
                : publication.Judged.Count == 0 ? "moved" : publication.Problems > 0 || !publication.Drained ? "failed"
                : publication.Action switch { "posted" => "posted", "unchanged, not posted again" => "unchanged", _ => "unpublished" });

        // Completion fails closed unless every planned head has exactly one acknowledged result from this plan,
        // and this plan's generation, pending checkpoint and complete membership are all still current.
        internal CompletionJoin Join(IReadOnlyList<PublicationResult> results, string generation, JsonElement checkpoint,
            string statusPoster, IReadOnlyList<(int Number, string Head)> membership, int totalCount, string? listCut)
        {
            var reasons = new List<string>();
            (int Number, string Head)[] current = [];
            try
            {
                var (rows, digest) = Membership(membership, totalCount, listCut);
                current = rows;
                if (digest != MembershipDigest) reasons.Add("open membership changed");
            }
            catch (InvalidOperationException e) { reasons.Add(e.Message); }
            if (!string.Equals(generation, Source.Generation, StringComparison.OrdinalIgnoreCase))
                reasons.Add("main evidence generation changed");
            try
            {
                // A recurring hash after an A-to-B-to-A main change is another plan's checkpoint: match the ID.
                var (id, state) = Observed(checkpoint, Source.Generation, statusPoster);
                if (id != CheckpointId || state != "pending") reasons.Add("generation checkpoint changed");
            }
            catch (InvalidOperationException e) { reasons.Add(e.Message); }

            var mine = results.Where(r => r.Manifest == Identity && r.RunId == Source.RunId && r.Attempt == Source.Attempt
                && string.Equals(r.Generation, Source.Generation, StringComparison.OrdinalIgnoreCase)).ToList();
            if (mine.Count != results.Count) reasons.Add("a result has another plan's provenance");
            if (mine.Any(r => !Heads.Any(h => SameSha(h, r.Sha)))) reasons.Add("a result names an unplanned head");
            var republish = new List<string>();
            foreach (var head in Heads)
            {
                var found = mine.Where(r => SameSha(r.Sha, head)).ToList();
                var members = current.Where(p => p.Head == head).Select(p => p.Number).ToArray();
                // Two results for one head (a retry or a late acknowledgement) are ambiguous, not two publications.
                var outcome = found.Count switch { 0 => "missing", 1 => found[0].Outcome, _ => "ambiguous" };
                var acknowledged = outcome is "posted" or "unchanged";
                if (acknowledged && found[0].Members.Order().SequenceEqual(members)) continue;
                reasons.Add($"{MergeRule.Short(head)} {(acknowledged ? "membership changed" : outcome)}");
                // Never redirect: a moved or closed head is rediscovered by the next plan, not republished here.
                if (members.Length > 0) republish.Add(head);
            }
            return new(reasons.Count == 0, republish.AsReadOnly(), reasons.AsReadOnly());
        }
    }
}
