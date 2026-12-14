using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Host.Fleet;

// The host side of review-head hints (review-records.md S3; Chief and Eng, Dec 14), dark. A hint names a repository, pull request
// and head; it is untrusted. The consumer re-reads the pull request once (one GraphQL query) and acts only when the hint's head is
// the current head and the pull request is not a draft; a stale or unreadable hint is dropped. Acting is the claim step, given by
// the caller (Claim): launching readers stays with reader launch (S4). The same head is acted on at most once per Recent window.
public sealed class ReviewHeadConsumer(Func<string, int, CancellationToken, Task<ReviewHeadConsumer.Head?>> read,
    Func<string, int, string, CancellationToken, Task<bool>> claim, TimeProvider? time = null, Action<string>? log = null)
{
    public sealed record Head(string Oid, bool Draft);
    public static readonly TimeSpan Recent = TimeSpan.FromMinutes(10);
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly ConcurrentDictionary<string, DateTimeOffset> acted = new(StringComparer.Ordinal);

    // Whether the hint was acted on and settled (claim says so); false for any drop. A drop or an unsettled claim (no chief seat,
    // the relay unavailable) is forgotten so a later hint retries it. Never throws for a bad hint or a failed read.
    public async Task<bool> HandleAsync(JsonElement frame, CancellationToken ct = default)
    {
        if (frame.ValueKind != JsonValueKind.Object || !frame.TryGetProperty("repository", out var r) || r.ValueKind != JsonValueKind.String
            || !frame.TryGetProperty("pr", out var p) || p.ValueKind != JsonValueKind.Number || !p.TryGetInt32(out var pr) || pr < 1
            || !frame.TryGetProperty("head", out var h) || h.ValueKind != JsonValueKind.String || h.GetString() is not { Length: 40 } head || !head.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f')
            || r.GetString() is not { } repository || repository.Split('/') is not [{ Length: > 0 }, { Length: > 0 }]) { return false; }
        var now = clock.GetUtcNow();
        foreach (var old in acted.Where(a => now - a.Value >= Recent).Select(a => a.Key).ToList()) { acted.TryRemove(old, out _); }
        var key = $"{repository.ToLowerInvariant()}#{pr}@{head}";
        if (!acted.TryAdd(key, now)) { return false; }
        Head? current;
        try { current = await read(repository, pr, ct); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or JsonException or InvalidOperationException) { current = null; }
        if (current is null || current.Draft || current.Oid != head)
        {
            log?.Invoke($"review hint: dropped ({(current is null ? "unreadable" : current.Draft ? "draft" : "stale head")})");
            acted.TryRemove(key, out _);
            return false;
        }
        var settled = false;
        try { settled = await claim(repository, pr, head, ct); }
        finally { if (!settled) { acted.TryRemove(key, out _); } }
        return settled;
    }
}

// One GraphQL read of a pull request's current head and draft state, with a person-provided token read at use and never logged.
public sealed class GitHubHeadReader(HttpMessageHandler handler, Func<string?> token)
{
    static readonly Uri Endpoint = new("https://api.github.com/graphql");
    const string Query = "query($owner:String!,$name:String!,$number:Int!){repository(owner:$owner,name:$name){pullRequest(number:$number){headRefOid isDraft}}}";
    readonly HttpClient client = new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(15) };

    public async Task<ReviewHeadConsumer.Head?> ReadAsync(string repository, int pr, CancellationToken ct)
    {
        if (token() is not { Length: > 0 } secret || repository.Split('/') is not [var owner, var name]) { return null; }
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { query = Query, variables = new { owner, name, number = pr } }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        request.Headers.UserAgent.ParseAdd("agent-bridge");
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) { return null; }
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
        return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("repository", out var repo) && repo.ValueKind == JsonValueKind.Object
            && repo.TryGetProperty("pullRequest", out var pull) && pull.ValueKind == JsonValueKind.Object
            && pull.TryGetProperty("headRefOid", out var oid) && oid.GetString() is { Length: 40 } head
            && pull.TryGetProperty("isDraft", out var draft) && draft.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? new(head.ToLowerInvariant(), draft.GetBoolean()) : null;
    }
}
