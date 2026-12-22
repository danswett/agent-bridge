using AgentBridge.AgentEnvelope;

namespace AgentBridge.Host.Lite;

// #8954 (agent-lite.md "Receipt lookup", item 4): what this host remembers of each agent send that ended unconfirmed, so agent.receipt can
// ask the target what became of it. The principal it was sealed for and the hash of what it signed, never the text; memory only.
internal sealed class LiteReceiptRecords(TimeProvider time)
{
    public const int PerCredential = 64, Total = 256, KeepSeconds = 120;

    // Reply: a reply send (replyTo), which no receipt can prove, since a receipt carries no reply marker.
    internal sealed record Entry(LiteSender From, string Request, string Peer, string Session, long IssuedAt, string DataSha256, bool Reply = false);

    readonly List<Entry> entries = []; // oldest first

    // A retry of the same request replaces its record; at capacity the credential's oldest, then the host's oldest, goes.
    public void Add(Entry entry)
    {
        lock (entries)
        {
            Prune();
            var credential = entry.From.Credential;
            entries.RemoveAll(e => Same(e, credential, entry.Request));
            if (entries.Count(e => e.From.Credential == credential) >= PerCredential) { entries.RemoveAt(entries.FindIndex(e => e.From.Credential == credential)); }
            if (entries.Count >= Total) { entries.RemoveAt(0); }
            entries.Add(entry);
        }
    }

    public Entry? Find(string credential, string request) { lock (entries) { Prune(); return entries.Find(e => Same(e, credential, request)); } }

    public int Count { get { lock (entries) { return entries.Count; } } }

    void Prune()
    {
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        entries.RemoveAll(e => now >= e.IssuedAt + KeepSeconds);
    }

    static bool Same(Entry e, string credential, string request) => e.From.Credential == credential && e.Request == request;
}
