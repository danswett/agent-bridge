using System.Text;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal sealed partial class DeliveryLaneScheduler
{
    internal bool BatchDispatch { private get; init; }

    bool ItemCurrent(string session, Item item) =>
        fences.TryGetValue((session, item.Header.Id), out var authority) &&
        !authority.Revoked() && authority.Current() && !GrantLapsed(session, item, authority.Sender);

    IEnumerable<Item> OrderedLane(string session, Item head) => head.Header.Priority == "urgent"
        ? sessions[session].Urgent.OrderBy(i => (int)i.Sender) : sessions[session].Queueable;

    bool PrefixCurrent(string session, Item[] batch) =>
        ReferenceEquals(Head(session), batch[0]) && OrderedLane(session, batch[0]).Take(batch.Length).SequenceEqual(batch);

    static int FrameBytes(Item item) => Encoding.UTF8.GetByteCount(DeliveryEnvelope.Format(
        item.Header with { Seq = "q9223372036854775807" }, item.Body)) + 2;

    Item[] BatchFor(string session, Item head, IEnumerable<Item>? candidates = null,
        int limit = Limits.ReplyText, bool checkAuthority = true)
    {
        if (!BatchDispatch) { return [head]; }
        List<Item> batch = [];
        var bytes = 0;
        foreach (var item in candidates ?? OrderedLane(session, head))
        {
            // Reserve room for the longest sequence stamp, not only today's counter.
            var size = FrameBytes(item) - (batch.Count == 0 ? 2 : 0);
            if (batch.Count > 0 && bytes + size > limit || checkAuthority && (!ItemCurrent(session, item) ||
                item.Sender == DeliveryClass.Agent && !TypingRate.Allows(session))) { break; }
            batch.Add(item); bytes += size;
        }
        return [.. batch];
    }
}
