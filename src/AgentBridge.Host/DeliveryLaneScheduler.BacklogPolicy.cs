using System.Text;
using AgentBridge.AgentEnvelope;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// #6158: typed-route backlog policy. Only queueable agent items expire or merge; owner, system and granted urgent words never do.
// #6415: reliable (normal) accepted work never expires; only an explicit fyi notice does, and a sender's own topic offer coalesces.
internal sealed partial class DeliveryLaneScheduler
{
    internal const int MaxSummary = 96;
    // Per target and sender (full header From, never the label two senders may share): drops since its last summary.
    readonly Dictionary<(string Session, string From), (int Ttl, int Replaced)> drops = [];

    // Runs every dispatch pass, before admission, so a busy target's stale backlog still leaves.
    void Expire(string session, List<LaneNotice> notices)
    {
        if (dispatching.Contains(session) || !sessions.TryGetValue(session, out var lanes)) { return; }
        var now = time.GetUtcNow();
        foreach (var item in lanes.Queueable.Where(i => MessageRetention.Ttl(i.Sender, i.Header.Priority) is { } ttl && now - i.Header.At >= ttl).ToArray())
        { Drop(session, item, "ttl", DeliveryNoticeCause.Expired, notices); }
    }

    // Under sync: when Expire next has a queued item to drop. Null: nothing queued expires.
    DateTimeOffset? NextExpiry(string session) => sessions.TryGetValue(session, out var lanes)
        ? lanes.Queueable.Select(i => MessageRetention.Ttl(i.Sender, i.Header.Priority) is { } ttl ? i.Header.At + ttl : (DateTimeOffset?)null).Min() : null;

    // The newest offer on a sender's topic takes the first unsent one's place in the queue; every unsent older one drops.
    void Supersede(string session, string id, string topic, DeliverySender sender, AgentPrincipal? principal, List<LaneNotice> notices)
    {
        var lane = sessions[session].Queueable;
        if (lane.Count == 0 || lane[^1].Header.Id != id) { return; }
        var olds = lane.Where(i => i.Topic == topic && i.Header.Id != id && !inFlight.Contains((session, i.Header.Id)) &&
            fences.TryGetValue((session, i.Header.Id), out var a) && a.Sender == sender && Equals(a.Principal, principal)).ToArray();
        if (olds.Length == 0) { return; }
        var at = lane.IndexOf(olds[0]);
        lane.Insert(at, lane[^1]);
        lane.RemoveAt(lane.Count - 1);
        foreach (var old in olds) { Drop(session, old, "superseded", DeliveryNoticeCause.Superseded, notices); }
    }

    // An item an in-flight dispatch held but did not type: a newer queued offer on its sender's topic takes its place.
    void Reconcile(string session, string id, List<LaneNotice> notices)
    {
        if (!sessions.TryGetValue(session, out var lanes)) { return; } var lane = lanes.Queueable;
        var at = lane.FindIndex(i => i.Header.Id == id);
        if (at < 0 || lane[at] is not { Sender: DeliveryClass.Agent, Topic: { } topic } old || !fences.TryGetValue((session, id), out var a) || a.Sender.Owner)
        { return; }
        var newer = lane.FindLastIndex(i => i.Topic == topic && i.Header.Id != id && !inFlight.Contains((session, i.Header.Id)) &&
            fences.TryGetValue((session, i.Header.Id), out var b) && b.Sender == a.Sender && Equals(b.Principal, a.Principal));
        if (newer <= at) { return; }
        lane.Insert(at, lane[newer]); lane.RemoveAt(newer + 1);
        Drop(session, old, "superseded", DeliveryNoticeCause.Superseded, notices);
    }

    internal const string Discarded = "discarded";

    // #4891: the person discards one message still waiting in a lane. One being handed off now, or gone, is not discarded;
    // its sender reads Dropped with code "discarded" and a notice, never the person's reason, which stays in the audit.
    internal QueueActionResult Discard(string session, string request)
    {
        List<LaneNotice> notices = [];
        try
        {
            lock (sync)
            {
                if (uncertain) { return new(QueueActionOutcome.Refused, "the delivery journal is uncertain; check at the machine"); }
                var id = Guid.TryParseExact(request, "D", out var uuid) ? uuid.ToString("D") : request;
                if (!sessions.TryGetValue(session, out var lanes) || lanes.Urgent.Concat(lanes.Queueable).FirstOrDefault(i => i.Header.Id == id) is not { } item)
                { return new(QueueActionOutcome.Gone, "the message is no longer waiting"); }
                if (inFlight.Contains((session, id))) { return new(QueueActionOutcome.Refused, "the message is being delivered now"); }
                using var fence = BeginFence?.Invoke();
                try { Drop(session, item, Discarded, DeliveryNoticeCause.Discarded, notices); }
                // Damaged mailbox history refuses this route without latching the journal uncertain (#10090 review).
                catch (MailboxDamagedException) { return new(QueueActionOutcome.Refused, "damaged mailbox history refuses this message; check at the machine"); }
                catch (Exception) { return new(QueueActionOutcome.Failed, "the host could not record the discard"); }
                return new(QueueActionOutcome.Done);
            }
        }
        finally { foreach (var n in notices) { notice(n); } }
    }

    // #4891: the person moves one waiting message to the urgent lane, typed next at the next safe point. Durable: a restart
    // keeps it urgent, and no grant check demotes it. One being handed off now, or gone, is not moved; one already urgent is done.
    // Deliver now (`through`) moves the named message and every waiting one queued before it, in lane order; later arrivals wait.
    internal QueueActionResult Promote(string session, string request, bool through = false)
    {
        lock (sync)
        {
            if (uncertain) { return new(QueueActionOutcome.Refused, "the delivery journal is uncertain; check at the machine"); }
            var id = Guid.TryParseExact(request, "D", out var uuid) ? uuid.ToString("D") : request;
            if (!sessions.TryGetValue(session, out var lanes) || lanes.Urgent.Concat(lanes.Queueable).FirstOrDefault(i => i.Header.Id == id) is not { } item)
            { return new(QueueActionOutcome.Gone, "the message is no longer waiting"); }
            if (inFlight.Contains((session, id))) { return new(QueueActionOutcome.Refused, "the message is being delivered now"); }
            if (lanes.Urgent.Contains(item)) { return new(QueueActionOutcome.Done); }
            var batch = through ? lanes.Queueable.TakeWhile(i => i != item).Append(item).Where(i => !inFlight.Contains((session, i.Header.Id))).ToArray() : [item];
            foreach (var each in batch)
            {
                var moved = each with { Header = each.Header with { Priority = "urgent" }, PersonUrgent = true };
                try { Record(session, moved.Header, moved.Body, DeliveryState.Promoted, through ? DeliveredNow : Promoted); }
                catch (Exception x) when (x is not MailboxDamagedException) { return new(QueueActionOutcome.Failed, "the host could not record the promotion"); }
                lanes.Queueable.Remove(each);
                lanes.Urgent.Add(moved);
            }
            return new(QueueActionOutcome.Done);
        }
    }

    internal const string Promoted = "promoted by the person";
    internal const string DeliveredNow = "delivered now by the person";

    void Drop(string session, Item item, string reason, DeliveryNoticeCause cause, List<LaneNotice> notices)
    {
        Record(session, item.Header, item.Body, DeliveryState.Dropped, reason);
        RemoveItem(session, item.Header.Id); fences.Remove((session, item.Header.Id));
        if (Guid.TryParse(item.Header.Id, out var uuid)) { recoverable.Remove(uuid); RemovePayload(uuid); }
        // The person's own discard is no news for the target, so its typed summary does not count it.
        var key = (session, item.Header.From);
        var (ttl, replaced) = drops.GetValueOrDefault(key);
        if (cause != DeliveryNoticeCause.Discarded) { drops[key] = cause == DeliveryNoticeCause.Expired ? (ttl + 1, replaced) : (ttl, replaced + 1); }
        notices.Add(new(session, item.Header, $"Target {session}: dropped id={item.Header.Id} reason={reason}.", cause));
    }

    // "agent:<id> (Display)" names the sender by its display, else the last segment of its id; only a safe short word survives.
    static string Label(string from)
    {
        var open = from.IndexOf(" (", StringComparison.Ordinal);
        var name = open >= 0 && from.EndsWith(')') ? from[(open + 2)..^1] : Uri.UnescapeDataString(from[(from.IndexOf(':') + 1)..]);
        name = new string(name[(name.LastIndexOf('/') + 1)..].Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-').Take(24).ToArray());
        return name.Length > 0 ? name : "agent";
    }

    // One line for the next typed handoff after a drop: how many still wait, and per sender what waits, expired or was replaced.
    // It rides only if read geometry proves the frame still fits with it; its counts retire only once keys may have gone (Retire).
    (string Text, KeyValuePair<(string Session, string From), (int Ttl, int Replaced)>[] Counted)? Summary(
        string session, AgentPrincipal principal, Item head, IEnumerable<Item> batch, Func<string, bool>? fits)
    {
        var dropped = drops.Where(d => d.Key.Session == session).ToDictionary(d => d.Key.From, d => d.Value, StringComparer.Ordinal);
        if (dropped.Count == 0 || fits is null) { return null; }
        var waiting = sessions.TryGetValue(session, out var lanes) ? lanes.Urgent.Concat(lanes.Queueable).ToArray() : [];
        var agents = waiting.Where(i => i.Sender == DeliveryClass.Agent).ToArray();
        var froms = agents.Select(i => i.Header.From).Concat(dropped.Keys).Distinct(StringComparer.Ordinal).ToArray();
        var labels = froms.ToDictionary(f => f, f => froms.Count(o => Label(o) == Label(f)) > 1
            ? $"{Label(f)}-{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(f)))[..4]}" : Label(f));
        var parts = froms.ToDictionary(f => f, f =>
        {
            var (ttl, replaced) = dropped.GetValueOrDefault(f);
            return $"{labels[f]} {agents.Count(i => i.Header.From == f)}" + (ttl > 0 ? $" expired {ttl}" : "") + (replaced > 0 ? $" replaced {replaced}" : "");
        });
        // Only whole parts ride, senders with drops first, so the first one always does; the counts of any left out stay owed.
        string Line(IEnumerable<string> kept) => $"q={waiting.Length} " + string.Join(", ", kept.OrderBy(f => labels[f], StringComparer.Ordinal).Select(f => parts[f]));
        List<string> kept = [];
        foreach (var from in froms.OrderBy(f => !dropped.ContainsKey(f)).ThenBy(f => labels[f], StringComparer.Ordinal))
        { if (kept.Count == 0 || Encoding.UTF8.GetByteCount(Line([.. kept, from])) <= MaxSummary) { kept.Add(from); } }
        var summary = Limits.KeepStart(Line(kept), MaxSummary) ?? "";
        var counted = drops.Where(d => d.Key.Session == session && kept.Contains(d.Key.From)).ToArray();
        // The widest frame this batch can get (stale and send-time markers included), with this exact summary.
        var text = Lite.LiteDeliver.Frame(principal, head.Header.Id, string.Join("  ", batch.Select(i => i.Body)), 0, true, summary);
        return Encoding.UTF8.GetByteCount(text) <= Limits.ReplyText && fits(text) ? (summary, counted) : null;
    }

    // Subtracts only what a summary reported, so drops counted since it was built still show next time.
    void Retire(KeyValuePair<(string Session, string From), (int Ttl, int Replaced)>[] counted)
    {
        foreach (var (key, (ttl, replaced)) in counted)
        {
            var (t, r) = drops.GetValueOrDefault(key);
            if (t <= ttl && r <= replaced) { drops.Remove(key); } else { drops[key] = (Math.Max(t - ttl, 0), Math.Max(r - replaced, 0)); }
        }
    }
}
