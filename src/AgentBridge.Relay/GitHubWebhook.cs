using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Relay;

// S3 (review-records.md): a GitHub App webhook delivery is only a hint that a pull request may have a new head to review. It is
// accepted only with a valid X-Hub-Signature-256 over the exact body (HMAC-SHA256 under the App's webhook secret, compared in
// constant time), only for pull_request opened, synchronize or ready_for_review, and only once per X-GitHub-Delivery (see
// TableReviewRecordStore.SeenDeliveryAsync). Nothing in it authorizes anything: the consumer confirms the head with its own
// GitHub read before any claim.
internal static class GitHubWebhook
{
    // Pull-request deliveries are tens of kilobytes; anything far larger is refused before it is read in full.
    internal const int MaxBody = 1 << 20;
    static readonly string[] Actions = ["opened", "synchronize", "ready_for_review"];

    internal sealed record Hint(long Installation, string Repository, int Pr, string Head, string Action, bool Draft);

    internal static bool Verify(byte[] secret, ReadOnlySpan<byte> body, string? signature)
    {
        const string Prefix = "sha256=";
        if (secret.Length == 0 || signature is not { Length: 71 } || !signature.StartsWith(Prefix, StringComparison.Ordinal)) { return false; }
        byte[] given;
        try { given = Convert.FromHexString(signature.AsSpan(Prefix.Length)); }
        catch (FormatException) { return false; }
        return CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(secret, body), given);
    }

    // A delivery ID as GitHub sends it: a GUID. Anything else is refused rather than used as a key.
    internal static string? Delivery(string? header) => Guid.TryParse(header, out var id) ? id.ToString("D") : null;

    // The hint in a verified pull_request delivery, or null when the event, action or any needed field is not what it must be.
    internal static Hint? Parse(string? gitHubEvent, ReadOnlySpan<byte> body)
    {
        if (gitHubEvent != "pull_request") { return null; }
        try
        {
            using var doc = JsonDocument.Parse(body.ToArray());
            var root = doc.RootElement;
            if (!root.TryGetProperty("action", out var a) || a.GetString() is not { } action || !Actions.Contains(action)
                || !root.TryGetProperty("installation", out var inst) || !inst.TryGetProperty("id", out var instId) || !instId.TryGetInt64(out var installation)
                || !root.TryGetProperty("repository", out var repo) || !repo.TryGetProperty("full_name", out var name) || name.GetString() is not { } repository
                || !root.TryGetProperty("pull_request", out var pr) || !pr.TryGetProperty("number", out var num) || !num.TryGetInt32(out var number)
                || !pr.TryGetProperty("head", out var head) || !head.TryGetProperty("sha", out var sha) || sha.GetString() is not { } headSha
                || !pr.TryGetProperty("draft", out var draft) || draft.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            { return null; }
            var key = new TableReviewRecordStore.Key(repository, number, headSha, "x");
            return TableReviewRecordStore.Valid(key) ? new Hint(installation, repository, number, headSha, action, draft.GetBoolean()) : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { return null; }
    }

    internal static byte[] Secret(string? configured) => string.IsNullOrEmpty(configured) ? [] : Encoding.UTF8.GetBytes(configured);
}
