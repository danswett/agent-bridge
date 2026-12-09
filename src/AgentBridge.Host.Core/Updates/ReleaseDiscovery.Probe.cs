using System.Net;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Host.Core.Updates;

// What a probe of the relay found (#6366): Changed when its list differs from the one the last check here read
// (told once per new list), else CurrentAsOf, as of when the relay's copy says that list was still current.
public readonly record struct ReleaseProbe(bool Changed, DateTimeOffset? CurrentAsOf);

public sealed partial class ReleaseDiscovery
{
    // The relay's ETag and its list as last read, the new list last told, and the list the last check read (memory's).
    string? probeTag, probeList, seen, served;
    State? probed;

    // Between checks, the relay alone is asked (conditionally, with its ETag) whether the release list has moved,
    // so a new release is known within about a minute of the relay's copy, not at the next half-hourly check.
    // Never GitHub, and the relay's list is never adopted here: a change only ends the kept copy's freshness, so
    // the next check reads the relay (and validates it as ever); its rate is bounded by the relay's own changes.
    // Null when nothing can be said (no relay, no list read yet, the relay out of reach or its answer unusable).
    public async Task<ReleaseProbe?> ProbeAsync(CancellationToken cancellationToken)
    {
        if (!cdn) { return null; }
        await turn.WaitAsync(cancellationToken);
        try
        {
            if (!ReferenceEquals(memory, probed)) { served = memory.Url == GitHubList ? Listed(memory.Body) : null; }
            probed = memory;
            if (served is null) { return null; }
            using var request = new HttpRequestMessage(HttpMethod.Get, CdnList);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            if (probeTag is not null && probeList is not null) { request.Headers.TryAddWithoutValidation("If-None-Match", probeTag); }
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bounded.CancelAfter(CdnWait);
            using var response = await cdnHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, bounded.Token);
            if (response.RequestMessage?.RequestUri?.AbsoluteUri is { } answered && answered != CdnList) { return null; }
            string? relay;
            if (response.StatusCode == HttpStatusCode.NotModified && probeList is not null) { relay = probeList; }
            else if (response.StatusCode == HttpStatusCode.OK)
            {
                if (response.Content.Headers.ContentLength > CdnLargest) { return null; }
                await using var stream = await response.Content.ReadAsStreamAsync(bounded.Token);
                using var bytes = new MemoryStream();
                var buffer = new byte[81920];
                int read;
                while ((read = await stream.ReadAsync(buffer, bounded.Token)) > 0)
                {
                    if (bytes.Length + read > CdnLargest) { return null; }
                    bytes.Write(buffer, 0, read);
                }
                if ((relay = Listed(Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length))) is null) { return null; }
                (probeTag, probeList) = (response.Headers.ETag?.Tag, relay);
            }
            else { return null; }
            var now = time.GetUtcNow();
            var changed = relay != served && relay != seen;
            seen = relay;
            if (changed)
            {
                try
                {
                    using var held = await LockAsync(cancellationToken);
                    var state = Read();
                    if (state.Url == GitHubList && Listed(state.Body) != relay && state.FreshUntil > now) { Write(state with { FreshUntil = now }); }
                }
                catch (ReleaseDiscoveryException) { }
            }
            return new(changed, !changed && relay == served && response.Headers.Age is { } age && age <= CdnFreshFor ? now - age : null);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidOperationException || e is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally { turn.Release(); }
    }

    // What of a list says which releases there are and what each offers, one line per release: not its download
    // counts, which change the relay's copy (and its ETag) all the time. Null for a body that is no list.
    static string? Listed(string? body)
    {
        if (body is null || !IsList(body)) { return null; }
        using var doc = JsonDocument.Parse(body);
        var text = new StringBuilder();
        foreach (var release in doc.RootElement.EnumerateArray())
        {
            text.Append(Field(release, "tag_name")).Append('|').Append(Field(release, "id")).Append('|').Append(Field(release, "prerelease")).Append('|');
            if (release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray()) { text.Append(Field(asset, "name")).Append(':').Append(Field(asset, "id")).Append(','); }
            }
            text.Append('\n');
        }
        return text.ToString();
    }

    static string Field(JsonElement o, string name) => o.TryGetProperty(name, out var v) ? v.GetRawText() : "";
}
