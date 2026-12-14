using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// S5c-2 (review-records.md S5, dark): `review read`, the owner view's reader. The calling session reads one head of a pull request
// through the relay's review-read as itself (its own live session credential; the request names no session), so it sees what the
// relay gives that session: the owner view's final verdicts and summaries when it is the PR's bound owner, its own records when it is
// a reader, and only each family's state otherwise. This host passes on only the fields that view has.
public static partial class ReviewReadCommands
{
    public const string Op = "review.read";
    public const string Usage = "agent-bridge-host review read --repo <owner/name> --pr <number> --head <40-hex sha> [--json] [--profile <name>]";

    internal sealed record Request(string Repository, int Pr, string Head);

    [GeneratedRegex(@"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})/[A-Za-z0-9._-]{1,100}\z")]
    private static partial Regex RepositoryName();

    [GeneratedRegex(@"\A[0-9a-f]{40}\z")]
    private static partial Regex HeadSha();

    static readonly string[] RecordFields = ["family", "state", "verdict", "summary", "writtenAt"];

    internal static Request? Read(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || ProtocolJson.ByteCount(data) > 1024
            || data.EnumerateObject().Any(p => p.Name is not ("version" or "repository" or "pr" or "head"))
            || data.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() > 1)) { return null; }
        if (!data.TryGetProperty("version", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var version) || version != 1) { return null; }
        if (!data.TryGetProperty("repository", out var r) || r.ValueKind != JsonValueKind.String || r.GetString() is not { } repository
            || !RepositoryName().IsMatch(repository)) { return null; }
        if (!data.TryGetProperty("pr", out var n) || n.ValueKind != JsonValueKind.Number || !n.TryGetInt32(out var pr) || pr < 1) { return null; }
        if (!data.TryGetProperty("head", out var h) || h.ValueKind != JsonValueKind.String || h.GetString() is not { } head || !HeadSha().IsMatch(head)) { return null; }
        return new(repository, pr, head);
    }

    internal static async Task<object> HandleAsync(string session, JsonElement data, Func<Func<long, object>, CancellationToken, Task<JsonElement?>>? send,
        CancellationToken ct = default)
    {
        if (Read(data) is not { } request) { return Answer("bad-request"); }
        if (send is null) { return Answer("unavailable"); }
        var reply = await send(id => new { t = "review-read", id, repository = request.Repository, pr = request.Pr, head = request.Head, readerSession = session }, ct);
        if (reply is not { ValueKind: JsonValueKind.Object } r) { return Answer("unavailable"); }
        if (r.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String)
        { return Answer(e.GetString() is { Length: <= 40 } code && code.All(c => c is >= 'a' and <= 'z' or '-') ? code : "unavailable"); }
        if (!r.TryGetProperty("records", out var list) || list.ValueKind != JsonValueKind.Array) { return Answer("unavailable"); }
        var records = new List<Dictionary<string, JsonElement>>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) { return Answer("unavailable"); }
            records.Add(item.EnumerateObject().Where(p => RecordFields.Contains(p.Name)).ToDictionary(p => p.Name, p => p.Value.Clone()));
        }
        return new { error = (string?)null, repository = request.Repository, pr = request.Pr, head = request.Head, records };
    }

    static object Answer(string error) => new { error };

    public static Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        Func<LocalEndpoint, Task<LocalChannel>>? connect = null) =>
        RunAsync(args, root, output, error, connect, Environment.GetEnvironmentVariable("AGENT_BRIDGE_TOKEN"));

    internal static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        Func<LocalEndpoint, Task<LocalChannel>>? connect, string? token)
    {
        if (Parse(args) is not { } parsed) { error.WriteLine("usage: " + Usage); return 2; }
        if (string.IsNullOrWhiteSpace(token)) { error.WriteLine("review read: refused: no session credential in AGENT_BRIDGE_TOKEN"); return 3; }
        JsonElement reply;
        try
        {
            var endpoint = LocalEndpoint.For(Path.Combine(root, parsed.Profile));
            await using var channel = await (connect is null ? LocalClient.ConnectAsync(endpoint) : connect(endpoint));
            await channel.HelloAsync();
            await channel.CallAsync(AgentProtocol.Hello, new AgentHelloRequest { Token = token });
            reply = await channel.CallAsync(Op, new { version = 1, repository = parsed.Request.Repository, pr = parsed.Request.Pr, head = parsed.Request.Head });
        }
        catch (Exception e) when (SessionsFindCommands.Failure(e))
        { return SessionsFindCommands.Report("connect", e, parsed.Json, output, error, "review read"); }
        if (parsed.Json) { output.WriteLine(reply.GetRawText()); }
        if (reply.TryGetProperty("error", out var why) && why.ValueKind == JsonValueKind.String)
        { if (!parsed.Json) { error.WriteLine($"review read: refused: {why.GetString()}"); } return 1; }
        if (parsed.Json) { return 0; }
        foreach (var record in reply.GetProperty("records").EnumerateArray())
        {
            string? Field(string name) => record.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            output.WriteLine($"{Field("family")}: {Field("state")}{(Field("verdict") is { } verdict ? " " + verdict : "")}");
            if (Field("summary") is { } summary) { output.WriteLine(summary); }
        }
        return 0;
    }

    internal sealed record Parsed(Request Request, string Profile, bool Json);

    internal static Parsed? Parse(IReadOnlyList<string> args)
    {
        if (args.Count < 2 || args[0] != "review" || args[1] != "read") { return null; }
        string? repository = null, head = null, profile = null;
        int? pr = null;
        var json = false;
        for (var i = 2; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--repo" when repository is null && i + 1 < args.Count: repository = args[++i]; break;
                case "--head" when head is null && i + 1 < args.Count: head = args[++i]; break;
                case "--pr" when pr is null && i + 1 < args.Count && int.TryParse(args[i + 1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0:
                    pr = n; i++; break;
                case "--profile" when profile is null && i + 1 < args.Count: profile = args[++i]; break;
                case "--json" when !json: json = true; break;
                default: return null;
            }
        }
        profile ??= "default";
        return repository is not null && RepositoryName().IsMatch(repository) && pr is { } p && head is not null && HeadSha().IsMatch(head)
            && Identity.IsValidProfile(profile) ? new(new(repository, p, head), profile, json) : null;
    }
}
