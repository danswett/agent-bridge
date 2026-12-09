using System.Net;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Host.Core.Updates;

// A changed relay list requests a full check; otherwise CurrentAsOf may confirm the last checked list's freshness.
public readonly record struct ReleaseProbe(bool Changed, DateTimeOffset? CurrentAsOf);

public sealed partial class ReleaseDiscovery
{
    string? probeTag, probeList;
    bool refreshRelay;

    // Probe only the relay: a changed list asks the next full check to read and validate it.
    // Never adopt data here, expire GitHub's shared answer or alter its backoff.
    public async Task<ReleaseProbe?> ProbeAsync(CancellationToken cancellationToken)
    {
        if (!cdn) { return null; }
        await turn.WaitAsync(cancellationToken);
        try
        {
            var served = memory.Url == GitHubList ? Listed(memory.Body) : null;
            if (served is null) { return null; }
            using var request = new HttpRequestMessage(HttpMethod.Get, CdnList);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            if (probeTag is not null && probeList is not null) { request.Headers.TryAddWithoutValidation("If-None-Match", probeTag); }
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bounded.CancelAfter(CdnWait);
            using var response = await cdnHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, bounded.Token);
            if (response.RequestMessage?.RequestUri?.AbsoluteUri is { } answered && answered != CdnList) { return null; }
            var received = time.GetTimestamp();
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
            var state = Sane(memory, now);
            var changed = relay != served;
            refreshRelay |= changed;
            var age = response.Headers.Age + time.GetElapsedTime(received);
            return new(changed, !changed && RelayAllowed(state, now, state.NotBefore is { } retry && now < retry, persist: false) && age is { } old && old <= CdnFreshFor ? now - old : null);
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
