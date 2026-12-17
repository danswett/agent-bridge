using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Quality;

static partial class MergeRuleCommand
{
    internal sealed record ManifestSource(string Repository, string Base, string EvaluatorCommit,
        string ConfigDigest, string MainCommit, string Generation, long RunId, int Attempt, string Mode);

    // Preparatory identity only: no caller, job admission, checkpoint write or completion acknowledgement.
    internal sealed partial class PublicationManifest
    {
        public string Json { get; }
        public string Identity { get; }
        public string MembershipDigest { get; }
        public IReadOnlyList<string> Heads { get; }
        public ManifestSource Source { get; }
        public long CheckpointId { get; }

        PublicationManifest(string json, string membershipDigest, string[] heads, ManifestSource source, long checkpointId)
        {
            Json = json;
            Identity = Digest(json);
            MembershipDigest = membershipDigest;
            Heads = Array.AsReadOnly(heads);
            Source = source;
            CheckpointId = checkpointId;
        }

        // The planner must supply GitHub's observed status from main, not RecordCheckpoint's synthetic entry.
        internal static PublicationManifest Create(ManifestSource source, JsonElement checkpoint, string statusPoster,
            IReadOnlyList<(int Number, string Head)> membership, int totalCount, string? listCut)
        {
            Require(!string.IsNullOrWhiteSpace(source.Repository) && !string.IsNullOrWhiteSpace(source.Base),
                "repository/base identity is missing");
            Require(source.RunId > 0 && source.Attempt > 0, "run/attempt identity is invalid");
            Require(source.Mode is "pr" or "sha" or "sweep" or "promoted" or "off", "mode is invalid");
            source = source with
            {
                EvaluatorCommit = Hex(source.EvaluatorCommit, 40),
                ConfigDigest = Hex(source.ConfigDigest, 64),
                MainCommit = Hex(source.MainCommit, 40),
                Generation = Hex(source.Generation, 64),
            };
            var (rows, digest) = Membership(membership, totalCount, listCut);
            var (statusId, state) = Observed(checkpoint, source.Generation, statusPoster);
            var heads = rows.Select(p => p.Head).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var json = JsonSerializer.Serialize(new
            {
                Version = 1,
                Source = source,
                Checkpoint = new { Id = statusId, State = state },
                MembershipDigest = digest,
                Heads = heads,
            });
            return new(json, digest, heads, source, statusId);
        }

        static ((int Number, string Head)[] Rows, string Digest) Membership(
            IReadOnlyList<(int Number, string Head)> membership, int totalCount, string? listCut)
        {
            Require(listCut is null && membership.Count == totalCount, "open membership is incomplete");
            var rows = membership.Select(p => (p.Number, Head: Hex(p.Head, 40))).OrderBy(p => p.Number).ToArray();
            Require(rows.All(p => p.Number > 0) && rows.Select(p => p.Number).Distinct().Count() == rows.Length,
                "open membership has invalid or duplicate PR numbers");
            return (rows, Digest(JsonSerializer.Serialize(rows.Select(p => new { p.Number, p.Head }))));
        }

        static (long Id, string State) Observed(JsonElement checkpoint, string generation, string statusPoster)
        {
            var state = Text(checkpoint, "state");
            Require(state is "pending" or "success", "checkpoint state is not pending/success");
            Require(Text(checkpoint, "context") == "merge-rule-generation"
                && Text(checkpoint, "description") == generation, "checkpoint does not match the generation");
            Require(!string.IsNullOrWhiteSpace(statusPoster)
                && checkpoint.TryGetProperty("creator", out var creator) && Text(creator, "login") is not null
                && Login(creator) == statusPoster, "checkpoint poster is unauthorized");
            // A successful POST's synthetic cache entry deliberately has no durable ID.
            Require(checkpoint.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
                && id.TryGetInt64(out var statusId) && statusId > 0, "checkpoint has no durable status ID");
            return (id.GetInt64(), state!);
        }

        static string? Text(JsonElement value, string name) =>
            value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property)
                && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

        static string Hex(string value, int length)
        {
            Require(value is not null && value.Length == length && value.All(char.IsAsciiHexDigit),
                "identity requires a full hexadecimal digest");
            return value!.ToLowerInvariant();
        }

        static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

        static void Require(bool condition, string reason)
        {
            if (!condition) throw new InvalidOperationException("Publication manifest: " + reason + ".");
        }
    }
}
