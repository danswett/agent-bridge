using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// docs/design/doorbell-mailbox-delivery.md section 3: the host-pipe ops the inbox doors (CLI #5919, MCP #5920) call.
// MailboxReader is the only read path and binds the named session to the caller's ancestry; only inbox.commit acks.
public sealed class InboxReadOps
{
    public const string Read = "inbox.read", Commit = "inbox.commit";
    readonly Func<MailboxReader?> reader;

    internal InboxReadOps(MailboxReader reader) : this(() => reader) { }
    // #5865: the host's reader opens with the lane's journal, after the pipe is up; until then reads are unavailable.
    internal InboxReadOps(Func<MailboxReader?> reader) => this.reader = reader;
    // A successful read proves the session's reader (InboxReaderAdverts).
    internal Action<string>? ReadBy { get; init; }

    // ops is null when the mailbox is not wired on this host; a relay channel has no ancestry.
    internal static InboxReply Handle(InboxReadOps? ops, IProtocolChannel channel, string op, JsonElement data, Action<string>? log)
    {
        if (ops?.reader() is not { } reader || channel is not LocalChannel local) { return Refuse("unavailable", op, log); }
        string? session, through, page;
        try
        {
            if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() > 1)
                || data.EnumerateObject().Any(p => p.Name is not ("session" or "through" or "page") || p.Value.ValueKind != JsonValueKind.String))
            { return Refuse("request", op, log); }
            string? Field(string name) => data.TryGetProperty(name, out var v) ? v.GetString() : null;
            (session, through, page) = (Field("session"), Field("through"), Field("page"));
        }
        // A name or value escaping an unpaired surrogate cannot be decoded.
        catch (InvalidOperationException) { return Refuse("request", op, log); }
        var caller = local.Peer?.Ancestry ?? ProcessAncestry.Unknown;
        if (op == Commit) { return through is null && page is not null ? reader.Commit(session, caller, page) : Refuse("request", op, log); }
        if (page is not null) { return through is null ? reader.Replay(session, caller, page) : Refuse("request", op, log); }
        var reply = reader.Read(session, caller, through);
        if (reply.Refused is null && session is not null) { ops.ReadBy?.Invoke(session); }
        return reply;
    }

    // A closed reason and the op only: never the caller's text, a body or a sender.
    static InboxReply Refuse(string reason, string op, Action<string>? log)
    {
        log?.Invoke($"inbox read refused: reason={reason} op={op}");
        return new(Refused: reason);
    }
}
