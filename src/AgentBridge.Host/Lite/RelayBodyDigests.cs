using System.Collections.Concurrent;

namespace AgentBridge.Host.Lite;

// #7468: the verified body digest (envelope dataSha256, checked against the text by LiteProfile.Check) of each relay message the
// lane took, keyed by request, relay principal and target session. The lane journal binds its body only by HMAC, so without this a
// sender whose relay ack was lost gets a digest-less receipt and reads LookupMismatch. Memory only and bounded: after a restart
// or eviction the receipt carries no digest and the sender still fails closed (unknown), never on a weaker check.
internal sealed class RelayBodyDigests
{
    internal const int Capacity = 4096;
    readonly ConcurrentDictionary<(Guid, string, string), string> digests = new();
    readonly ConcurrentQueue<(Guid, string, string)> order = new();

    public void Record(Guid request, string principal, string session, string digest)
    {
        if (!digests.TryAdd((request, principal, session), digest)) { return; }
        order.Enqueue((request, principal, session));
        while (digests.Count > Capacity && order.TryDequeue(out var old)) { digests.TryRemove(old, out _); }
    }

    public string? Find(Guid request, string principal, string session) =>
        digests.TryGetValue((request, principal, session), out var digest) ? digest : null;
}
