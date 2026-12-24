using System.Text.Json;

namespace AgentBridge.Host;

// #6894 P2: what the sweeper may do once a review claim is released, and the durable record of it.
internal interface IReviewClaimActions
{
    Task<string?> HeadAsync(ReviewClaimSweeper.Claim claim, CancellationToken ct);
    Task<string?> RelaunchAsync(ReviewClaimSweeper.Claim claim, string prompt, CancellationToken ct);
    Task<bool> EscalateAsync(ReviewClaimSweeper.Claim claim, string text, CancellationToken ct);
    // Relaunch is not set up (P2b: no agents.reviewClaims.relaunchWorkspace): a release then reads and records nothing more.
    bool RelaunchOff => false;
}

internal sealed record ReviewRelaunch(DateTimeOffset RelaunchedAt, DateTimeOffset? EscalatedAt);

internal sealed class ReviewRelaunchLedger(string path, TimeProvider time)
{
    public const string FileName = "review-relaunches.json";
    static readonly TimeSpan Kept = TimeSpan.FromDays(7);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    readonly object gate = new();

    // Read false when the file exists but cannot be read or parsed: the caller then relaunches and escalates nothing.
    public (bool Read, ReviewRelaunch? Entry) Get(string key)
    {
        lock (gate) { return Load() is { } all ? (true, all.Claims!.GetValueOrDefault(key)) : (false, null); }
    }

    // #9810: whether this launch record's release was logged before, so a restart does not log it again; false when unreadable.
    public bool WasReleased(string id)
    {
        lock (gate) { return Load()?.Released?.ContainsKey(id) == true; }
    }

    public bool Released(string id) => Change(all => all.Released![id] = time.GetUtcNow());

    // Written before the relaunch is attempted, so a crash can cost a relaunch but never double one.
    public bool Relaunched(string key) => Change(all => all.Claims![key] = new(time.GetUtcNow(), null));
    public bool Escalated(string key) => Change(all => all.Claims![key] = (all.Claims.GetValueOrDefault(key) ?? new(time.GetUtcNow(), null)) with { EscalatedAt = time.GetUtcNow() });

    bool Change(Action<Document> change)
    {
        lock (gate)
        {
            if (Load() is not { } all) { return false; }
            change(all);
            var cutoff = time.GetUtcNow() - Kept;
            var (kept, released) = (all.Claims!, all.Released!);
            foreach (var old in kept.Where(p => p.Value.RelaunchedAt < cutoff).Select(p => p.Key).ToList()) { kept.Remove(old); }
            foreach (var old in released.Where(p => p.Value < cutoff).Select(p => p.Key).ToList()) { released.Remove(old); }
            try
            {
                var temp = path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(all, Json));
                File.Move(temp, path, true);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    Document? Load()
    {
        try
        {
            if (!File.Exists(path)) { return new(1, new(StringComparer.Ordinal), new(StringComparer.Ordinal)); }
            var doc = JsonSerializer.Deserialize<Document>(File.ReadAllText(path), Json);
            return doc is { Version: 1, Claims: { } claims }
                ? new(1, new(claims, StringComparer.Ordinal), new(doc.Released ?? new Dictionary<string, DateTimeOffset>(), StringComparer.Ordinal)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    // Released (#9810): the launch records whose release was logged; a file without it has none.
    sealed record Document(int Version, Dictionary<string, ReviewRelaunch>? Claims, Dictionary<string, DateTimeOffset>? Released = null);
}
