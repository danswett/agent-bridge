using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Win32.SafeHandles;

namespace AgentBridge.Host;

// The agent's door into its own mailbox (#5919, docs/protocol/local-pipe.md "inbox.read and inbox.commit").
// A read prints the host's page, flushes stdout, and only then commits it, so a page the agent never saw stays unread.
// A --page replay commits nothing. Every outcome has its own fixed exit code; stderr carries closed words only.
// The host serves a page again until its commit lands, so before printing, each frame is durably ingested in a local
// log (#6400): a confirmed emission is dropped; an unconfirmed intent replays flagged with the same id, never loses a body.
public static class InboxReadCommand
{
    public const string Usage = "agent-bridge-host inbox read [--session-id <id>] [--through m<N> | --page <token>|last] [--profile <name>]";
    const string Empty = "No unread messages.\n\n", Held = "[ab:held=";
    // Far above any session id, page token or m<N>, and far below the 48 KiB pipe frame, so no value can overflow it.
    const int MaxValue = 256;

    public static class Exit
    {
        public const int Ok = 0, Usage = 2, Empty = 10, Expired = 11, Held = 12, Unavailable = 20, Request = 21, SessionMismatch = 22,
            AncestryUnreadable = 23, AncestryAmbiguous = 24, Through = 25, StoreDamaged = 26, PageBudget = 27, Page = 28,
            Refused = 29, Uncommitted = 30, PrintFailed = 31, AncestryForeign = 32;
    }

    static readonly Dictionary<string, int> Refusals = new(StringComparer.Ordinal)
    {
        ["unavailable"] = Exit.Unavailable, ["request"] = Exit.Request, ["session-mismatch"] = Exit.SessionMismatch,
        ["ancestry-unreadable"] = Exit.AncestryUnreadable, ["ancestry-ambiguous"] = Exit.AncestryAmbiguous, ["ancestry-foreign"] = Exit.AncestryForeign,
        ["through"] = Exit.Through, ["uncertain"] = Exit.StoreDamaged, ["pageBudget"] = Exit.PageBudget, ["page"] = Exit.Page,
    };

    sealed record Options(string? Session, string? Through, string? Page, string Profile);

    public static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        Func<LocalEndpoint, Task<LocalChannel>>? connect = null)
    {
        if (Parse(args) is not { } options) { error.WriteLine("usage: " + Usage); return Exit.Usage; }
        var connected = false;
        try
        {
            var endpoint = LocalEndpoint.For(Path.Combine(root, options.Profile));
            await using var channel = await (connect is null ? LocalClient.ConnectAsync(endpoint) : connect(endpoint));
            connected = true;
            return await ExecuteAsync(args, output, error,
                async (op, data) => op == Ops.Hello ? JsonSerializer.SerializeToElement(await channel.HelloAsync()) : await channel.CallAsync(op, data),
                Path.Combine(root, options.Profile));
        }
        // On Linux and macOS a socket path too long for the OS throws ArgumentOutOfRangeException from UnixDomainSocketEndPoint.
        catch (Exception e) when (Failure(e) || !connected && e is ArgumentException) { return Unreachable(error); }
    }

    internal static async Task<int> ExecuteAsync(IReadOnlyList<string> args, TextWriter output, TextWriter error,
        Func<string, object?, Task<JsonElement>> request, string? ingest = null)
    {
        if (Parse(args) is not { } options) { error.WriteLine("usage: " + Usage); return Exit.Usage; }
        if (options.Session is null) { return await Unnamed(args, options, output, error, request, ingest); }
        const string Unrecorded = "inbox read: could not record the page before printing it; it was not printed or committed";
        InboxIngestLog? log = null;
        // Held from before the page is requested until its commit, so reads of one session fetch, print and commit in turn.
        if (ingest is not null && options.Page is null)
        {
            try { log = new InboxIngestLog(ingest, options.Session); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { error.WriteLine(Unrecorded); return Exit.Unavailable; }
        }
        using var held = log;
        JsonElement reply;
        try
        {
            await request(Ops.Hello, null);
            reply = await request(InboxReadOps.Read, options.Page is { } replay ? new { session = options.Session, page = replay }
                : options.Through is { } through ? new { session = options.Session, through } : new { session = options.Session });
        }
        catch (Exception e) when (Failure(e)) { return Unreachable(error); }
        if (Refusal(reply) is { } refused) { return Refuse(refused, error); }
        if (Text(reply, "text") is not { } text || Text(reply, "page") is not { } page) { return Unreachable(error); }
        string[] keys = [];
        try { if (log is not null) { (text, keys) = log.Admit(text); } }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { error.WriteLine(Unrecorded); return Exit.Unavailable; }
        try { output.Write(text); output.WriteLine(); output.Flush(); }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        { error.WriteLine("inbox read: could not print the page; it was not committed"); return Exit.PrintFailed; }
        // A crash before the mark replays these frames flagged with the same ids; an unrecorded print is not committed.
        try { log?.MarkEmitted(keys); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { error.WriteLine("inbox read: the page was printed but could not be recorded; it was not committed"); return Exit.Uncommitted; }
        var code = text.StartsWith(Held, StringComparison.Ordinal) ? Exit.Held : !text.StartsWith(Empty, StringComparison.Ordinal) ? Exit.Ok
            : text.AsSpan(Empty.Length).StartsWith("expired from=", StringComparison.Ordinal) ? Exit.Expired : Exit.Empty;
        if (options.Page is not null) { return code; }
        try
        {
            var ack = await request(InboxReadOps.Commit, new { session = options.Session, page });
            if (Text(ack, "page") == page && Refusal(ack) is null) { log?.Compact(); return code; }
        }
        catch (Exception e) when (Failure(e)) { }
        error.WriteLine("inbox read: the page was printed but its commit was not confirmed; a later read serves it again if it is still unread");
        return Exit.Uncommitted;
    }

    // #6669: the compact pointer names no id. The host resolves the caller's own session from its ancestry, then the read
    // runs again by that id, so it takes the session's ingest lock first; the host serves the uncommitted page again.
    static async Task<int> Unnamed(IReadOnlyList<string> args, Options options, TextWriter output, TextWriter error,
        Func<string, object?, Task<JsonElement>> request, string? ingest)
    {
        JsonElement reply;
        try { await request(Ops.Hello, null); reply = await request(InboxReadOps.Read, options.Through is { } through ? new { through } : new { }); }
        catch (Exception e) when (Failure(e)) { return Unreachable(error); }
        if (Refusal(reply) is { } refused)
        {
            var code = Refuse(refused, error);
            error.WriteLine("inbox read: name your session: agent-bridge-host inbox read --session-id <id>");
            return code;
        }
        if (Text(reply, "session") is not { } session || string.IsNullOrWhiteSpace(session) || session.Length > MaxValue || session.StartsWith("--", StringComparison.Ordinal))
        { return Unreachable(error); }
        return await ExecuteAsync([.. args, "--session-id", session], output, error, request, ingest);
    }

    internal static StreamWriter Redirected(nint handle) => Writer(Raw(handle));

    static FileStream Raw(nint handle) =>
        new(new SafeFileHandle(handle, ownsHandle: false), FileAccess.Write, bufferSize: 0);

    // Console.Out never writes a preamble; neither may the raw writer.
    static StreamWriter Writer(Stream stream) => new(stream, new UTF8Encoding(false));

    // Console.Out treats a write to a closed pipe as success (EPIPE, ERROR_NO_DATA), so a page nobody received
    // would be committed. A redirected pipe is written through its raw handle, which reports the failure.
    // A file or terminal has no closed-reader case and keeps Console.Out. A redirected stdout with no usable handle
    // must fail the print: there Console.Out is a null writer that reports success.
    public static TextWriter Stdout() => Stdout(Console.IsOutputRedirected, OperatingSystem.IsWindows() ? GetStdHandle(-11) : 1);

    internal static TextWriter Stdout(bool redirected, nint handle)
    {
        if (!redirected) { return Console.Out; }
        if (handle is 0 or -1) { return new NoOutput(); }
        try
        {
            var stream = Raw(handle);
            if (!stream.CanSeek) { return Writer(stream); }
            stream.Dispose();
            return Console.Out;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return new NoOutput(); }
    }

    sealed class NoOutput : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(char value) => throw new IOException("stdout is not usable");
    }

    [DllImport("kernel32.dll")] static extern nint GetStdHandle(int which);

    static Options? Parse(IReadOnlyList<string> args)
    {
        if (args.Count < 2 || args[0] != "inbox" || args[1] != "read") { return null; }
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 2; i < args.Count; i += 2)
        {
            if (args[i] is not ("--session-id" or "--through" or "--page" or "--profile") || i + 1 >= args.Count
                || args[i + 1].StartsWith("--", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(args[i + 1])
                || args[i + 1].Length > MaxValue || !values.TryAdd(args[i], args[i + 1])) { return null; }
        }
        var profile = values.GetValueOrDefault("--profile", "default");
        // A --page token is its session's, so a replay names it.
        var session = values.GetValueOrDefault("--session-id");
        if (!Identity.IsValidProfile(profile) || values.ContainsKey("--through") && values.ContainsKey("--page")
            || session is null && values.ContainsKey("--page")) { return null; }
        return new(session, values.GetValueOrDefault("--through"), values.GetValueOrDefault("--page"), profile);
    }

    // An oversized request throws MessageTooLargeException, which the shared list omits; it must not crash the CLI.
    static bool Failure(Exception e) => SessionsFindCommands.Failure(e) || e is MessageTooLargeException;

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
