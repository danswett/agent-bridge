using System.Text;
using AgentBridge.AgentEnvelope;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// #6158: typed-route backlog policy. Only queueable agent items expire or merge; owner, system and granted urgent words never do.
internal sealed partial class DeliveryLaneScheduler
{
    internal const int MaxSummary = 96;
    static readonly TimeSpan FyiTtl = TimeSpan.FromMinutes(30), NormalTtl = TimeSpan.FromHours(4);
    // Per target and sender label: items dropped since that target last saw a summary.
    readonly Dictionary<(string Session, string Label), (int Ttl, int Replaced)> drops = [];

    // Runs every dispatch pass, before admission, so a busy target's stale backlog still leaves.
    void Expire(string session, List<LaneNotice> notices)
    {
        if (dispatching.Contains(session) || !sessions.TryGetValue(session, out var lanes)) { return; }
        var now = time.GetUtcNow();
        foreach (var item in lanes.Queueable.Where(i => now - i.Header.At >= (i.Header.Priority == "fyi" ? FyiTtl : NormalTtl)).ToArray())
        { Drop(session, item, "ttl", DeliveryNoticeCause.Expired, notices); }
    }

    // The newest offer on a sender's topic takes the unsent one's place in the queue.
    void Supersede(string session, string id, string topic, DeliverySender sender, AgentPrincipal? principal, List<LaneNotice> notices)
    {
        var lane = sessions[session].Queueable;
        if (lane.Count == 0 || lane[^1].Header.Id != id) { return; }
        var at = lane.FindIndex(i => i.Topic == topic && i.Header.Id != id && !inFlight.Contains((session, i.Header.Id)) &&
            fences.TryGetValue((session, i.Header.Id), out var a) && a.Sender == sender && Equals(a.Principal, principal));
        if (at < 0) { return; }
        var old = lane[at];
        lane.Insert(at, lane[^1]);
        lane.RemoveAt(lane.Count - 1);
        Drop(session, old, "superseded", DeliveryNoticeCause.Superseded, notices);
    }

    void Drop(string session, Item item, string reason, DeliveryNoticeCause cause, List<LaneNotice> notices)
    {
        Record(session, item.Header, item.Body, DeliveryState.Dropped, reason);
        RemoveItem(session, item.Header.Id); fences.Remove((session, item.Header.Id));
        if (Guid.TryParse(item.Header.Id, out var uuid)) { recoverable.Remove(uuid); RemovePayload(uuid); }
        var key = (session, Label(item.Header));
        var (ttl, replaced) = drops.GetValueOrDefault(key);
        drops[key] = cause == DeliveryNoticeCause.Expired ? (ttl + 1, replaced) : (ttl, replaced + 1);
        notices.Add(new(session, item.Header, $"Target {session}: dropped id={item.Header.Id} reason={reason}.", cause));
    }

    // "agent:<id> (Display)" names the sender by its display, else the last segment of its id; only a safe short word survives.
    static string Label(DeliveryHeader header)
    {
        var from = header.From;
        var open = from.IndexOf(" (", StringComparison.Ordinal);
        var name = open >= 0 && from.EndsWith(')') ? from[(open + 2)..^1] : Uri.UnescapeDataString(from[(from.IndexOf(':') + 1)..]);
        name = new string(name[(name.LastIndexOf('/') + 1)..].Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-').Take(24).ToArray());
        return name.Length > 0 ? name : "agent";
    }

    // One line for the next typed handoff after a drop: how many still wait, and per sender what waits, expired or was replaced.
    // It rides only if read geometry proves the frame still fits with it; its counts retire only once keys may have gone (Retire).
    (string Text, KeyValuePair<(string Session, string Label), (int Ttl, int Replaced)>[] Counted)? Summary(
        string session, AgentPrincipal principal, Item head, IEnumerable<Item> batch, Func<string, bool>? fits)
    {
        var dropped = drops.Where(d => d.Key.Session == session).ToArray();
        if (dropped.Length == 0 || fits is null) { return null; }
        var waiting = sessions.TryGetValue(session, out var lanes) ? lanes.Urgent.Concat(lanes.Queueable).ToArray() : [];
        var parts = waiting.Where(i => i.Sender == DeliveryClass.Agent).Select(i => Label(i.Header)).Concat(dropped.Select(d => d.Key.Label))
            .Distinct().ToDictionary(label => label, label =>
            {
                var (ttl, replaced) = dropped.FirstOrDefault(d => d.Key.Label == label).Value;
                return $"{label} {waiting.Count(i => i.Sender == DeliveryClass.Agent && Label(i.Header) == label)}" +
                    (ttl > 0 ? $" expired {ttl}" : "") + (replaced > 0 ? $" replaced {replaced}" : "");
            });
        // Only whole parts ride, senders with drops first, so the first one always does; the counts of any left out stay owed.
        string Line(IEnumerable<string> labels) => $"q={waiting.Length} " + string.Join(", ", labels.Order(StringComparer.Ordinal).Select(l => parts[l]));
        List<string> kept = [];
        foreach (var label in parts.Keys.OrderBy(l => !dropped.Any(d => d.Key.Label == l)).ThenBy(l => l, StringComparer.Ordinal))
        { if (kept.Count == 0 || Encoding.UTF8.GetByteCount(Line([.. kept, label])) <= MaxSummary) { kept.Add(label); } }
        var summary = Limits.KeepStart(Line(kept), MaxSummary) ?? "";
        var counted = dropped.Where(d => kept.Contains(d.Key.Label)).ToArray();
        // The widest frame this batch can get (stale and send-time markers included), with this exact summary.
        var text = Lite.LiteDeliver.Frame(principal, head.Header.Id, string.Join("  ", batch.Select(i => i.Body)), 0, true, summary);
        return Encoding.UTF8.GetByteCount(text) <= Limits.ReplyText && fits(text) ? (summary, counted) : null;
    }

    // Subtracts only what a summary reported, so drops counted since it was built still show next time.
    void Retire(KeyValuePair<(string Session, string Label), (int Ttl, int Replaced)>[] counted)
    {
        foreach (var (key, (ttl, replaced)) in counted)
        {
            var (t, r) = drops.GetValueOrDefault(key);
            if (t <= ttl && r <= replaced) { drops.Remove(key); } else { drops[key] = (Math.Max(t - ttl, 0), Math.Max(r - replaced, 0)); }
        }
    }
}
