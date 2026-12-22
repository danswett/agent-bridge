using System.Text;
using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host.Fleet;

// review-records.md S4b-2: `agent-bridge-host review verdict`, a reader's own verdict. The CLI only carries its session's own agent
// credential (AGENT_BRIDGE_TOKEN) to the host. The host takes the session from that credential, and the record key and the family from
// the reading ReviewReaders handed that session, then writes review-verdict to the relay as that reader. SessionService.ReviewReaders
// is set only with review.consumer and review.workspace (S4b-3); otherwise the op answers unavailable.
public static class ReviewVerdict
{
    public const string Op = "review.verdict";
    public const string Usage = "agent-bridge-host review verdict --repository <owner/name> --pr <n> --head <40-hex> --verdict CLEAN|\"NOT CLEAN\" [--summary-file <file>] [--profile <name>]";
    // As the relay's record: at most 4 KB of plain text, no control characters other than line breaks and tabs.
    public const int MaxSummary = 4096;
    static readonly string[] Fields = ["repository", "pr", "head", "verdict", "summary"];

    public static class Exit { public const int Written = 0, Usage = 2, NotAnAgent = 4, Refused = 5, Unavailable = 6, Unconfirmed = 7; }

    internal sealed record Request(string Repository, int Pr, string Head, string Verdict, string? Summary);

    // Only a live session credential (Of checks its root process); the session is the credential's, never a name the caller supplies.
    // LocalApi serves the pipe only, so a relay channel never reaches this.
    internal static async Task<object> HandleAsync(AgentCredentials? credentials, ReviewReaders? readers, IProtocolChannel channel, JsonElement data,
        Action<string>? log = null, CancellationToken ct = default)
    {
        if (credentials?.Of(channel) is not { Kind: "session" } caller) { return Result("not-allowed"); }
        if (readers is null) { return Result("unavailable"); }
        if (Read(data) is not { } request) { return Result("bad-request"); }
        var error = await readers.VerdictAsync(caller.Session, request.Repository, request.Pr, request.Head, request.Verdict, request.Summary, ct);
        // The outcome is settled; a log that cannot be written must not turn it into a pipe error.
        try { log?.Invoke($"review verdict: {request.Repository}#{request.Pr} from session {caller.Session[..Math.Min(8, caller.Session.Length)]}: {error ?? "written"}"); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
        return Result(error);
    }

    static object Result(string? error) => new { written = error is null, error };

    internal static Request? Read(JsonElement data)
    {
        try
        {
            if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() > 1)
                || data.EnumerateObject().Any(p => !Fields.Contains(p.Name))) { return null; }
            string? Text(string name) => data.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            if (data.TryGetProperty("summary", out var s) && s.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)
                || !data.TryGetProperty("pr", out var p) || p.ValueKind != JsonValueKind.Number || !p.TryGetInt32(out var pr)) { return null; }
            return Valid(Text("repository"), pr, Text("head"), Text("verdict"), Text("summary"));
        }
        // A name or value escaping an unpaired surrogate cannot be decoded.
        catch (InvalidOperationException) { return null; }
    }

    static Request? Valid(string? repository, int pr, string? head, string? verdict, string? summary) =>
        repository is not null && ReviewReaders.Repository().IsMatch(repository) && pr > 0 && head is not null && ReviewReaders.Head().IsMatch(head)
        && verdict is "CLEAN" or "NOT CLEAN" && (summary is null || Encoding.UTF8.GetByteCount(summary) <= MaxSummary
            && summary.All(c => !char.IsControl(c) || c is '\n' or '\r' or '\t'))
            ? new(repository, pr, head, verdict, string.IsNullOrEmpty(summary) ? null : summary) : null;

    public static Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error) =>
        RunAsync(args, root, output, error, Environment.GetEnvironmentVariable("AGENT_BRIDGE_TOKEN"), null);

    internal static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error, string? token,
        Func<string, object?, Task<JsonElement>>? exchange)
    {
        if (Parse(args) is not ({ } request, var profile)) { error.WriteLine("usage: " + Usage); return Exit.Usage; }
        if (string.IsNullOrWhiteSpace(token)) { error.WriteLine("review verdict: refused not-an-agent (run it from the reader's own session)"); return Exit.NotAnAgent; }
        var stage = "connect";
        JsonElement reply;
        try
        {
            await using var channel = exchange is null ? await LocalClient.ConnectAsync(LocalEndpoint.For(Path.Combine(root, profile))) : null;
            exchange ??= async (op, data) => op == Ops.Hello
                ? JsonSerializer.SerializeToElement(await channel!.HelloAsync(), ProtocolJson.Options) : await channel!.CallAsync(op, data);
            stage = Ops.Hello;
            await exchange(Ops.Hello, null);
            stage = AgentProtocol.Hello;
            await exchange(AgentProtocol.Hello, new AgentHelloRequest { Token = token });
            stage = Op;
            reply = await exchange(Op, request);
        }
        catch (Exception e) when (SessionsFindCommands.Failure(e) || e is UnauthorizedAccessException or ArgumentException)
        {
            if (stage == AgentProtocol.Hello && e is HostErrorException or LocalRefusedException)
            { error.WriteLine("review verdict: refused not-an-agent (the host did not accept this session's credential)"); return Exit.NotAnAgent; }
            // Sent, and no well-formed answer: the verdict may have been written, so this is unconfirmed, never refused. A pipe error
            // cannot prove otherwise (the client also raises one for a malformed reply), so it counts the same.
            if (stage == Op) { error.WriteLine(Unconfirmed); return Exit.Unconfirmed; }
            error.WriteLine($"review verdict: refused unavailable (the host could not take it at {stage})");
            return Exit.Unavailable;
        }
        // Written only when the host says written with no error; a refusal only when it says not written with a code it can decode.
        // Anything else, including the relay's own uncertain commit, may have been written: unconfirmed, never refused.
        var (written, why) = Answer(reply);
        if (written == true && why is null) { output.WriteLine($"review verdict: written ({request.Verdict}) for {request.Repository}#{request.Pr} at {request.Head}"); return Exit.Written; }
        // Refused only with a code from the closed set, which is all that is ever echoed; any other code may have been written.
        if (written != false || why is null || !ReviewReaders.Refusals.Contains(why)) { error.WriteLine(Unconfirmed); return Exit.Unconfirmed; }
        error.WriteLine($"review verdict: refused {why}");
        return why is "unavailable" or "busy" ? Exit.Unavailable : Exit.Refused;
    }

    static (bool? Written, string? Error) Answer(JsonElement reply)
    {
        try
        {
            if (reply.ValueKind != JsonValueKind.Object || !reply.TryGetProperty("written", out var w) || w.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            { return (null, null); }
            if (!reply.TryGetProperty("error", out var e) || e.ValueKind == JsonValueKind.Null) { return (w.ValueKind == JsonValueKind.True, null); }
            return e.ValueKind == JsonValueKind.String ? (w.ValueKind == JsonValueKind.True, e.GetString()) : (null, null);
        }
        catch (InvalidOperationException) { return (null, null); }
    }

    const string Unconfirmed = "review verdict: unconfirmed (it may have been written; run it once more: final means it was, not-reading that this session no longer holds the claim)";

    static (Request? Request, string Profile) Parse(IReadOnlyList<string> args)
    {
        if (args.Count < 2 || args[0] != "review" || args[1] != "verdict") { return (null, ""); }
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 2; i < args.Count; i += 2)
        {
            if (args[i] is not ("--repository" or "--pr" or "--head" or "--verdict" or "--summary-file" or "--profile") || i + 1 >= args.Count
                || string.IsNullOrWhiteSpace(args[i + 1]) || !values.TryAdd(args[i], args[i + 1])) { return (null, ""); }
        }
        var profile = values.GetValueOrDefault("--profile", "default");
        if (!Identity.IsValidProfile(profile) || !int.TryParse(values.GetValueOrDefault("--pr"), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var pr)) { return (null, ""); }
        string? summary = null;
        if (values.TryGetValue("--summary-file", out var file))
        {
            // Bounded and strict: more than 4 KB, or anything that is not UTF-8, is a usage error rather than a cut summary.
            try
            {
                using var stream = File.OpenRead(file);
                var bytes = new byte[MaxSummary + 1];
                var count = 0;
                for (int n; count < bytes.Length && (n = stream.Read(bytes, count, bytes.Length - count)) > 0;) { count += n; }
                if (count > MaxSummary) { return (null, ""); }
                summary = new UTF8Encoding(false, true).GetString(bytes, 0, count).TrimStart('\uFEFF');
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or DecoderFallbackException)
            { return (null, ""); }
        }
        return (Valid(values.GetValueOrDefault("--repository"), pr, values.GetValueOrDefault("--head"), values.GetValueOrDefault("--verdict"), summary), profile);
    }
}
