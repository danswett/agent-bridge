namespace AgentBridge.Host.Lite;

// S5: a subscriber of LaneComposition.Notices (the dispatch pump is another). When the lane drops an item, or cannot confirm a
// handoff, it keeps one line about it, which LiteDeliver returns if the same request is offered or replayed again; the
// composition's Query and Status do not carry it. It types into no session. The record is memory for the host run, bounded, and
// holds ids and closed causes only: never the reason text and never message text. The journal keeps the drop itself.
internal sealed class LaneNoticeSink : IDisposable
{
    readonly LaneComposition? lane;
    readonly int capacity;
    readonly object sync = new();
    readonly Dictionary<Guid, string> described = [];
    readonly HashSet<(Guid, string)> seen = [];
    readonly Queue<(Guid Id, string Text)> order = new();

    public LaneNoticeSink(LaneComposition? lane, int capacity = 256)
    {
        this.lane = lane;
        this.capacity = Math.Max(1, capacity);
        if (lane is not null) { lane.Notices += Accept; }
    }

    public int Count { get { lock (sync) { return order.Count; } } }

    public string? Describe(Guid request)
    {
        lock (sync) { return described.GetValueOrDefault(request); }
    }

    internal void Accept(LaneNoticeEvent notice)
    {
        if (!Guid.TryParseExact(notice.Notice.Item.Id, "D", out var id) || Words(id, notice.Notice.Cause) is not { } text) { return; }
        lock (sync)
        {
            if (!seen.Add((id, text))) { return; }
            order.Enqueue((id, text));
            described[id] = text;
            while (order.Count > capacity)
            {
                var old = order.Dequeue();
                seen.Remove(old);
                if (described.GetValueOrDefault(old.Id) == old.Text) { described.Remove(old.Id); }
            }
        }
    }

    // Only a drop or an unconfirmed handoff is told; a demotion or a full lane is not a lost item.
    static string? Words(Guid id, DeliveryNoticeCause cause) => cause switch
    {
        DeliveryNoticeCause.Overflow => $"dropped id={id:D} reason=overflow",
        DeliveryNoticeCause.Expired => $"dropped id={id:D} reason=ttl",
        DeliveryNoticeCause.Superseded => $"dropped id={id:D} reason=superseded",
        DeliveryNoticeCause.RevokedAuthority => $"dropped id={id:D} reason=revoked authority",
        DeliveryNoticeCause.Unconfirmed => $"unconfirmed id={id:D}: may have been delivered; not retried",
        _ => null,
    };

    public void Dispose()
    {
        if (lane is not null) { lane.Notices -= Accept; }
    }
}
