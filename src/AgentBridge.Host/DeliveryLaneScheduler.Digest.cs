using System.Globalization;
using System.Text;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal sealed partial class DeliveryLaneScheduler
{
    const int DigestBytes = 512;

    Item? DigestFor(string session, int count, Item head)
    {
        if (!BatchDispatch || !DigestDispatch || FrameBytes(head) + DigestBytes > Limits.ReplyText) { return null; }
        var backlog = Backlog(session);
        if (backlog.Depth < 2) { return null; }
        var body = string.Create(CultureInfo.InvariantCulture,
            $"Queue digest: {backlog.Depth} queued from {backlog.DistinctSenders} senders; oldest {backlog.OldestAgeSeconds / 60:F1} min. This submission contains {count} messages; {backlog.Depth - count} remain queued.");
        var prepared = DeliveryEnvelope.Prepare(new("system", Guid.NewGuid().ToString("D"), null,
            time.GetUtcNow(), head.Header.Priority, 0), body);
        if (Encoding.UTF8.GetByteCount(DeliveryEnvelope.Format(prepared.Header with { Seq = "q9223372036854775807" }, prepared.Body)) + 2 > DigestBytes)
        { throw new InvalidOperationException("The queue digest exceeds its reserved frame budget."); }
        return new(prepared.Header, prepared.Body, DeliveryClass.System);
    }
}
