using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// S5c-1 (review-records.md S5, Engineering's ruling A, dark): `review own`, run by the session that owns a pull request, binds the PR to
// that very session on the relay (review-owner), renews it, or with --release lets it go (review-owner-release). The session is the
// caller's own live session credential, never an argument, so nothing infers or names another session's ownership. The relay judges
// admission, publication, the kill and first-bind-wins in its fenced attempt; this only carries the request and the caller's own answer.
public static partial class ReviewOwnCommands
{
    public const string Op = "review.own";
    public const string Usage = "agent-bridge-host review own --repo <owner/name> --pr <number> [--release] [--json] [--profile <name>]";

    internal sealed record Request(string Repository, int Pr, bool Release);

    [GeneratedRegex(@"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})/[A-Za-z0-9._-]{1,100}\z")]
    private static partial Regex RepositoryName();

    // The pipe op's own strict reading: exactly these fields, a GitHub owner/name and a positive PR number.
    internal static Request? Read(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || ProtocolJson.ByteCount(data) > 1024
            || data.EnumerateObject().Any(p => p.Name is not ("version" or "repository" or "pr" or "release"))
            || data.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() > 1)) { return null; }
        if (!data.TryGetProperty("version", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var version) || version != 1) { return null; }
        if (!data.TryGetProperty("repository", out var r) || r.ValueKind != JsonValueKind.String || r.GetString() is not { } repository
            || !RepositoryName().IsMatch(repository)) { return null; }
        if (!data.TryGetProperty("pr", out var n) || n.ValueKind != JsonValueKind.Number || !n.TryGetInt32(out var pr) || pr < 1) { return null; }
        var release = false;
        if (data.TryGetProperty("release", out var x))
        {
            if (x.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) { return null; }
            release = x.GetBoolean();
        }
        return new(repository, pr, release);
    }

    // The host side: the caller's own session, the relay's answer as the caller's own view (error, generation, expiry, bound).
    internal static async Task<object> HandleAsync(string session, JsonElement data, Func<Func<long, object>, CancellationToken, Task<JsonElement?>>? send,
        CancellationToken ct = default)
    {
        if (Read(data) is not { } request) { return Answer("bad-request"); }
        if (send is null) { return Answer("unavailable"); }
        var t = request.Release ? "review-owner-release" : "review-owner";
        var reply = await send(id => new { t, id, repository = request.Repository, pr = request.Pr, readerSession = session }, ct);
        if (reply is not { ValueKind: JsonValueKind.Object } r) { return Answer("unavailable"); }
        var error = r.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        if (error is not null) { return Answer(error.Length <= 40 && error.All(c => c is >= 'a' and <= 'z' or '-') ? error : "unavailable"); }
        if (!r.TryGetProperty("owner", out var o) || o.ValueKind != JsonValueKind.Object
            || !o.TryGetProperty("generation", out var g) || g.ValueKind != JsonValueKind.Number || !g.TryGetInt64(out var generation)
            || !o.TryGetProperty("bound", out var b) || b.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) { return Answer("unavailable"); }
        DateTimeOffset? expires = o.TryGetProperty("expiresAt", out var x) && x.ValueKind == JsonValueKind.String && x.TryGetDateTimeOffset(out var at) ? at : null;
        return new { error = (string?)null, repository = request.Repository, pr = request.Pr, bound = b.GetBoolean(), generation, expiresAt = expires };
    }

    static object Answer(string error) => new { error };

    // The audit's outcome word: refused (the relay's or this host's refusal), or done.
    internal static string Outcome(object answer) =>
        JsonSerializer.SerializeToElement(answer, ProtocolJson.Options) is var e && e.TryGetProperty("error", out var x) && x.ValueKind == JsonValueKind.String
            ? "refused" : "done";

    public static Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        Func<LocalEndpoint, Task<LocalChannel>>? connect = null) =>
        RunAsync(args, root, output, error, connect, Environment.GetEnvironmentVariable("AGENT_BRIDGE_TOKEN"));

    internal static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        Func<LocalEndpoint, Task<LocalChannel>>? connect, string? token)
    {
        if (Parse(args) is not { } parsed) { error.WriteLine("usage: " + Usage); return 2; }
        if (string.IsNullOrWhiteSpace(token)) { error.WriteLine("review own: refused: no session credential in AGENT_BRIDGE_TOKEN"); return 3; }
        JsonElement reply;
        try
        {
            await using var channel = await (connect is null ? LocalClient.ConnectAsync(LocalEndpoint.For(Path.Combine(root, parsed.Profile))) : connect(LocalEndpoint.For(Path.Combine(root, parsed.Profile))));
            await channel.HelloAsync();
            await channel.CallAsync(AgentProtocol.Hello, new AgentHelloRequest { Token = token });
            reply = await channel.CallAsync(Op, new { version = 1, repository = parsed.Request.Repository, pr = parsed.Request.Pr, release = parsed.Request.Release });
        }
        catch (Exception e) when (SessionsFindCommands.Failure(e))
        { return SessionsFindCommands.Report("connect", e, parsed.Json, output, error, "review own"); }
        if (parsed.Json) { output.WriteLine(reply.GetRawText()); }
        var failed = reply.TryGetProperty("error", out var why) && why.ValueKind == JsonValueKind.String;
        if (failed) { if (!parsed.Json) { error.WriteLine($"review own: refused: {why.GetString()}"); } return 1; }
        if (!parsed.Json)
        {
            var bound = reply.TryGetProperty("bound", out var b) && b.ValueKind == JsonValueKind.True;
            output.WriteLine(bound
                ? $"{parsed.Request.Repository}#{parsed.Request.Pr}: owned by this session (generation {(reply.TryGetProperty("generation", out var g) ? g.GetRawText() : "unknown")}, until {(reply.TryGetProperty("expiresAt", out var x) ? x.GetString() : "unknown")})"
                : $"{parsed.Request.Repository}#{parsed.Request.Pr}: released");
        }
        return 0;
    }

    internal sealed record Parsed(Request Request, string Profile, bool Json);

    internal static Parsed? Parse(IReadOnlyList<string> args)
    {
        if (args.Count < 2 || args[0] != "review" || args[1] != "own") { return null; }
        string? repository = null, profile = null;
        int? pr = null;
        bool release = false, json = false;
        for (var i = 2; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--repo" when repository is null && i + 1 < args.Count: repository = args[++i]; break;
                case "--pr" when pr is null && i + 1 < args.Count && int.TryParse(args[i + 1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0:
                    pr = n; i++; break;
                case "--profile" when profile is null && i + 1 < args.Count: profile = args[++i]; break;
                case "--release" when !release: release = true; break;
                case "--json" when !json: json = true; break;
                default: return null;
            }
        }
        profile ??= "default";
        return repository is not null && RepositoryName().IsMatch(repository) && pr is { } p && Identity.IsValidProfile(profile)
            ? new(new(repository, p, release), profile, json) : null;
    }
}
