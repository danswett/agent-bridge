using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal sealed partial class DeliveryLaneScheduler
{
    internal bool Discarded(Guid request, DeliverySender sender, string address, string account, Action<string> log)
    {
        lock (sync)
        {
            return !uncertain && !journal.Uncertain && QueueStore?.Find(request, log) is { } saved &&
                saved.Sender == sender && saved.Address == address && saved.Account == account &&
                journal.Find(request) is { } record && record.Session == saved.Target &&
                journal.State(saved.Target, record.Header.Id) == DeliveryState.Discarded && journal.MatchesOffer(record, saved.Body);
        }
    }

    internal QueueActionResult ActOnQueue(string session, Guid request, string action, string actor, string? reason)
    {
        lock (sync)
        {
            if (action is not ("discard" or "promote" or "deliverNow") || request == Guid.Empty ||
                string.IsNullOrWhiteSpace(actor) || actor.Length > 256 || reason?.Length > 256 ||
                action == "discard" && string.IsNullOrWhiteSpace(reason))
            { throw new ArgumentException("queue action needs a UUID, person, supported action and discard reason (at most 256 characters)"); }
            LatchJournalUncertainty();
            if (uncertain || journal.Uncertain) { return new("unavailable", "delivery journal uncertain"); }
            var state = journal.State(session, request.ToString("D"));
            if (state is DeliveryState.Delivered or DeliveryState.Acked) { return new("alreadyDelivered"); }
            if (state is DeliveryState.Handoff or DeliveryState.Typed or DeliveryState.Unconfirmed) { return new("alreadyHandedOff"); }
            if (state == DeliveryState.Discarded) { return new("discarded"); }
            if (!sessions.TryGetValue(session, out var lanes) ||
                lanes.Urgent.Concat(lanes.Queueable).FirstOrDefault(i => i.Header.Id == request.ToString("D")) is not { } item)
            { return new("missing"); }
            if (!recoverable.Contains(request)) { return new("unavailable", "message has no durable payload"); }
            var outcome = action == "discard" ? "discarded" : action == "promote" ? "promoted" : "queued";
            if (action != "discard" && item.PersonUrgent) { return new(outcome); }
            var header = action == "discard" ? item.Header : item.Header with { Priority = "urgent" };
            try { journal.Write(session, header, item.Body, action == "discard" ? DeliveryState.Discarded : DeliveryState.Promoted,
                reason: reason, queueActor: actor, queueAction: action); }
            finally { LatchJournalUncertainty(); }
            if (action != "discard" && lanes.Urgent.IndexOf(item) is var index && index >= 0)
            { lanes.Urgent[index] = item with { Header = header, PersonUrgent = true }; }
            else
            {
                RemoveItem(session, item.Header.Id);
                if (action != "discard") { lanes.Urgent.Add(item with { Header = header, PersonUrgent = true }); }
            }
            return new(outcome);
        }
    }
}
