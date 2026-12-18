using System.Collections.Concurrent;

namespace AgentBridge.Relay;

// S3b (review-records.md; Eng rulings Dec 14): what the relay does with one GitHub webhook delivery. In order: a body over the
// cap is 413; a bad signature is 401 (no detail); then everything else is acknowledged (202) whatever happens, so a sender learns
// nothing: a malformed delivery ID, an event that is not a new pull-request head, a replayed delivery, an installation and
// repository not mapped to an account, or one over its rate cap are dropped. A kept hint writes an expiring review-needed marker
// (never a claim) and pushes repository, pr and head to the account's hosts that asked for review-head hints. The relay holds no
// GitHub token and calls nothing: the consuming host re-reads the head before any claim.
internal sealed class GitHubWebhookReceiver
{
    internal const int RepoPerMinute = 30, SourcePerMinute = 120;
    readonly byte[] secret;
    readonly IReadOnlyDictionary<(long Installation, string Repository), string> accounts;
    readonly TableReviewRecordStore store;
    readonly Func<string, GitHubWebhook.Hint, Task> push;
    readonly TimeProvider time;
    readonly ConcurrentDictionary<string, (long Minute, int Count)> rates = new(StringComparer.Ordinal);

    internal GitHubWebhookReceiver(string? secret, string? installations, TableReviewRecordStore store, Func<string, GitHubWebhook.Hint, Task> push, TimeProvider? time = null)
    {
        this.secret = GitHubWebhook.Secret(secret);
        accounts = Installations(installations);
        (this.store, this.push, this.time) = (store, push, time ?? TimeProvider.System);
    }

    // "installationId:owner/name=accountId" entries separated by ';' (SRE sets it). A malformed entry maps nothing.
    internal static IReadOnlyDictionary<(long, string), string> Installations(string? setting)
    {
        var map = new Dictionary<(long, string), string>();
        foreach (var entry in (setting ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (entry.Split('=', 2) is not [var source, var account] || source.Split(':', 2) is not [var id, var repository]
                || !long.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var installation)
                || account.Trim().Length == 0 || !TableReviewRecordStore.Valid(new(repository.Trim(), 1, new string('0', 40), "x"))) { continue; }
            map[(installation, repository.Trim().ToLowerInvariant())] = account.Trim();
        }
        return map;
    }

    internal async Task<int> ReceiveAsync(string? gitHubEvent, string? delivery, string? signature, byte[] body, CancellationToken ct = default)
    {
        if (body.Length > GitHubWebhook.MaxBody) { return 413; }
        if (!GitHubWebhook.Verify(secret, body, signature)) { return 401; }
        if (GitHubWebhook.Delivery(delivery) is not { } id || GitHubWebhook.Parse(gitHubEvent, body) is not { } hint) { return 202; }
        if (!accounts.TryGetValue((hint.Installation, hint.Repository.ToLowerInvariant()), out var account)) { return 202; }
        if (!Allowed("repo:" + hint.Repository.ToLowerInvariant(), RepoPerMinute) || !Allowed("source:" + hint.Installation, SourcePerMinute)) { return 202; }
        if (await store.SeenDeliveryAsync(id, ct) is not null) { return 202; }
        if ((await store.MarkNeededAsync(account, hint.Repository, hint.Pr, hint.Head, ct)) is null) { await push(account, hint); }
        // Retention: at most one pass an hour for the account, off the response path (GitHub waits on this answer).
        if (store.PruneDue(account, time.GetUtcNow().ToUnixTimeMilliseconds()))
        {
            LastPrune = Task.Run(async () =>
            {
                try { await store.PruneAsync(account); }
                catch (Exception e) when (e is not OutOfMemoryException) { }
            });
        }
        return 202;
    }

    // Test use: the latest retention pass started.
    internal Task? LastPrune { get; private set; }

    // A fixed one-minute window per key: enough to stop a flood without state beyond the current minute.
    bool Allowed(string key, int perMinute)
    {
        var minute = time.GetUtcNow().ToUnixTimeSeconds() / 60;
        var next = rates.AddOrUpdate(key, (minute, 1), (_, c) => c.Minute == minute ? (minute, c.Count + 1) : (minute, 1));
        return next.Count <= perMinute;
    }
}
