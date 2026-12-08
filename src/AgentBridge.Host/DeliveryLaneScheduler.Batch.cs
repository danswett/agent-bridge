using System.Text;
using AgentBridge.AgentEnvelope;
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

    // The text an item is typed as, sized with the longest sequence stamp.
    static string Framed(Item item) => DeliveryEnvelope.Format(item.Header with { Seq = "q9223372036854775807" }, item.Body);

    // A batch as Handoff types it: the composer holds wrapped lines, not bytes, so a fit reads the text itself (#6110).
    static string Typed(AgentPrincipal? principal, Item head, IEnumerable<Item> batch) => principal is null
        ? string.Join("  ", batch.Select(Framed)) : Lite.LiteDeliver.Framed(principal, head.Header.Id, string.Join("  ", batch.Select(i => i.Body)));

    Item[] BatchFor(string session, Item head, IEnumerable<Item>? candidates = null,
        Func<string, bool>? fits = null, bool checkAuthority = true)
    {
        if (!BatchDispatch) { return [head]; }
        var principal = fences[(session, head.Header.Id)].Principal;
        List<Item> batch = [];
        var bytes = principal is null ? 0 : Lite.LiteDeliver.FramedBytes(principal, head.Header.Id, "");
        foreach (var item in candidates ?? OrderedLane(session, head))
        {
            // Reserve room for the longest sequence stamp, not only today's counter.
            var size = Encoding.UTF8.GetByteCount(principal is null ? Framed(item) : item.Body) + (batch.Count == 0 ? 0 : 2);
            if (batch.Count > 0 && (bytes + size > Limits.ReplyText || fits?.Invoke(Typed(principal, head, [.. batch, item])) == false)
                || checkAuthority && (!ItemCurrent(session, item) ||
                fences[(session, item.Header.Id)].Principal != principal ||
                item.Sender == DeliveryClass.Agent && !TypingRate.Allows(session))) { break; }
            batch.Add(item); bytes += size;
        }
        return [.. batch];
    }
}
