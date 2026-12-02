using System.Text;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Observation only, for the dispatch pump and status: neither takes work, writes a record or changes a lane.
internal sealed partial class DeliveryLaneScheduler
{
    internal SessionQueue ReadQueue(string session)
    {
        lock (sync)
        {
            if (!sessions.TryGetValue(session, out var lanes)) { return new(true, 0, []); }
            var count = lanes.Urgent.Count + lanes.Queueable.Count;
            var messages = new List<PendingMessage>();
            var now = time.GetUtcNow();
            foreach (var item in lanes.Urgent.OrderBy(i => (int)i.Sender).Concat(lanes.Queueable).Take(20))
            {
                var h = item.Header;
                messages.Add(new(h.Id, Limits.KeepStart(h.From, 192)!, h.At,
                    Math.Max(0, (long)(now - h.At).TotalSeconds), h.Priority, Encoding.UTF8.GetByteCount(item.Body), item.Preview));
                // Escaped JSON can cost more than the per-field UTF-8 limits.
                if (ProtocolJson.ByteCount(new SessionQueue(true, count, messages, true)) > 8 * 1024)
                { messages.RemoveAt(messages.Count - 1); break; }
            }
            return new(true, count, messages.ToArray(), messages.Count < count);
        }
    }

    internal bool HasPending(string session)
    {
        lock (sync) { return Head(session) is not null; }
    }

    // True once a journal write failed or a handoff is unconfirmed: nothing more is admitted or dispatched.
    internal bool Uncertain
    {
        get { lock (sync) { return uncertain; } }
    }
}
