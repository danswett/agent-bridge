using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// The agent's door into its own mailbox (#5919, docs/protocol/local-pipe.md "inbox.read and inbox.commit").
// A read prints the host's page, flushes stdout, and only then commits it, so a page the agent never saw stays unread.
// A --page replay commits nothing. Every outcome has its own fixed exit code; stderr carries closed words only.
public static class InboxReadCommand
{
    public const string Usage = "agent-bridge-host inbox read --session-id <id> [--through m<N> | --page <token>|last] [--profile <name>]";
    const string Empty = "No unread messages.\n\n";

    public static class Exit
    {
        public const int Ok = 0, Usage = 2, Empty = 10, Expired = 11, Unavailable = 20, Request = 21, SessionMismatch = 22,
            AncestryUnreadable = 23, AncestryAmbiguous = 24, Through = 25, StoreDamaged = 26, PageBudget = 27, Page = 28,
            Refused = 29, Uncommitted = 30, PrintFailed = 31;
    }

    static readonly Dictionary<string, int> Refusals = new(StringComparer.Ordinal)
    {
        ["unavailable"] = Exit.Unavailable, ["request"] = Exit.Request, ["session-mismatch"] = Exit.SessionMismatch,
        ["ancestry-unreadable"] = Exit.AncestryUnreadable, ["ancestry-ambiguous"] = Exit.AncestryAmbiguous,
        ["through"] = Exit.Through, ["uncertain"] = Exit.StoreDamaged, ["pageBudget"] = Exit.PageBudget, ["page"] = Exit.Page,
    };

    sealed record Options(string Session, string? Through, string? Page, string Profile);

    public static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        Func<LocalEndpoint, Task<LocalChannel>>? connect = null)
    {
        if (Parse(args) is not { } options) { error.WriteLine("usage: " + Usage); return Exit.Usage; }
        try
        {
            var endpoint = LocalEndpoint.For(Path.Combine(root, options.Profile));
            await using var channel = await (connect is null ? LocalClient.ConnectAsync(endpoint) : connect(endpoint));
            return await ExecuteAsync(args, output, error,
                async (op, data) => op == Ops.Hello ? JsonSerializer.SerializeToElement(await channel.HelloAsync()) : await channel.CallAsync(op, data));
        }
        catch (Exception e) when (SessionsFindCommands.Failure(e)) { return Unreachable(error); }
    }

    internal static async Task<int> ExecuteAsync(IReadOnlyList<string> args, TextWriter output, TextWriter error,
        Func<string, object?, Task<JsonElement>> request)
    {
        if (Parse(args) is not { } options) { error.WriteLine("usage: " + Usage); return Exit.Usage; }
        JsonElement reply;
        try
        {
            await request(Ops.Hello, null);
            reply = await request(InboxReadOps.Read, options.Page is { } replay ? new { session = options.Session, page = replay }
                : options.Through is { } through ? new { session = options.Session, through } : new { session = options.Session });
        }
        catch (Exception e) when (SessionsFindCommands.Failure(e)) { return Unreachable(error); }
        if (Refusal(reply) is { } refused) { return Refuse(refused, error); }
        if (Text(reply, "text") is not { } text || Text(reply, "page") is not { } page) { return Unreachable(error); }
        try { output.Write(text); output.WriteLine(); output.Flush(); }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        { error.WriteLine("inbox read: could not print the page; it was not committed"); return Exit.PrintFailed; }
        var code = !text.StartsWith(Empty, StringComparison.Ordinal) ? Exit.Ok
            : text.AsSpan(Empty.Length).StartsWith("expired from=", StringComparison.Ordinal) ? Exit.Expired : Exit.Empty;
        if (options.Page is not null) { return code; }
        try
        {
            var ack = await request(InboxReadOps.Commit, new { session = options.Session, page });
            if (Text(ack, "page") == page && Refusal(ack) is null) { return code; }
        }
        catch (Exception e) when (SessionsFindCommands.Failure(e)) { }
        error.WriteLine("inbox read: the page was printed but its commit was not confirmed; a later read serves it again if it is still unread");
        return Exit.Uncommitted;
    }

    static Options? Parse(IReadOnlyList<string> args)
    {
        if (args.Count < 2 || args[0] != "inbox" || args[1] != "read") { return null; }
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 2; i < args.Count; i += 2)
        {
            if (args[i] is not ("--session-id" or "--through" or "--page" or "--profile") || i + 1 >= args.Count
                || args[i + 1].StartsWith("--", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(args[i + 1])
                || !values.TryAdd(args[i], args[i + 1])) { return null; }
        }
        var profile = values.GetValueOrDefault("--profile", "default");
        if (!values.TryGetValue("--session-id", out var session) || !Identity.IsValidProfile(profile)
            || values.ContainsKey("--through") && values.ContainsKey("--page")) { return null; }
        return new(session, values.GetValueOrDefault("--through"), values.GetValueOrDefault("--page"), profile);
    }

    static string? Text(JsonElement reply, string name) =>
        reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static string? Refusal(JsonElement reply) =>
        reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty("refused", out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() : "" : null;

    static int Refuse(string reason, TextWriter error)
    {
        if (Refusals.TryGetValue(reason, out var code)) { error.WriteLine($"inbox read: refused {reason}"); return code; }
        error.WriteLine("inbox read: refused (unknown reason)");
        return Exit.Refused;
    }

    static int Unreachable(TextWriter error)
    {
        error.WriteLine("inbox read: refused unavailable (the host could not be reached or did not answer as expected)");
        return Exit.Unavailable;
    }
}
