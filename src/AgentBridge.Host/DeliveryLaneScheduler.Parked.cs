using AgentBridge.Protocol;
namespace AgentBridge.Host;
internal sealed partial class DeliveryLaneScheduler
{
    sealed record Parked(Func<Task<string?>> Resume, (DeliveryHeader Header, string Body)[] Sent, QueueDeferral Deferral);
    readonly Dictionary<string, Parked> parked = new(StringComparer.Ordinal);
    // #6110: released parks whose words the agent may still record, observed at each later pass with no key and no hold on the lane,
    // for as long as the host's own late watch (Program's LateWatch): an idle session is not kept in the pump's work set for good.
    static readonly TimeSpan WatchFor = TimeSpan.FromMinutes(5);
    readonly List<(string Session, Parked Entry, DateTimeOffset Until)> watched = [];
    bool Watching(string session) => watched.Exists(w => w.Session == session);
    internal bool CanResume(string session) { lock (sync) { return parked.ContainsKey(session); } }
    const string TypedUnconfirmed = "typed-unconfirmed";
    // Audit item 3: a typed send with no resume of its own waits for a positive empty composer read that began after the
    // park. Get answers only snapshots at most MaxAge old, so once more than MaxAge has passed since the park any answer was
    // read after it (Program wires the scheduler and LaneScreens to the same clock). It never types.
    Func<Task<string?>> Settled(string session, long at) => () =>
    {
        lock (sync)
        {
            return Task.FromResult<string?>(time.GetElapsedTime(at) > Lite.LaneScreens.MaxAge && screen(session) is { Empty: true }
                ? null : TypedUnconfirmed);
        }
    };
    async Task<LaneResult> ResumeParkedAsync(string session)
    {
        using var admission = gate.TryEnterDelivery();
        Parked entry;
        lock (sync)
        {
            if (admission is null || uncertain || !parked.TryGetValue(session, out entry!) || !dispatching.Add(session))
                return LaneResult.Waiting;
        }
        try
        {
            using var snapshot = BeginFence?.Invoke();
            var reason = TargetFailure?.Invoke(session) is not null ? null : await entry.Resume();
            var delivered = reason == ReplyResult.ResumeDelivered;
            lock (sync)
            {
                // The fleet wire admits only LaneErrors' closed reasons; any other keeps the park's own.
                if (reason is not null && !delivered && reason != ReplyResult.ResumeWatching)
                {
                    var wire = reason is "composer-unverified" or "foreign-draft" ? reason : entry.Deferral.LaneError;
                    parked[session] = entry with { Deferral = entry.Deferral with { Reason = reason, LaneError = wire } };
                    return LaneResult.Waiting;
                }
                // #4791 item 4: the agent recorded the host's own recovery Enter, so the parked sends end delivered, not a
                // stale unconfirmed receipt that invites a duplicate resend.
                Deliver(session, delivered ? entry.Sent : []);
                if (reason == ReplyResult.ResumeWatching) { watched.Add((session, entry, time.GetUtcNow() + WatchFor)); }
                if (Head(session) is not null) { deferrals[session] = new() { Snapshot = Pending(session, entry.Deferral), Parked = true }; }
                foreach (var (header, _) in entry.Sent) { fences.Remove((session, header.Id)); }
                parked.Remove(session); return LaneResult.HandedOff;
            }
        }
        finally { lock (sync) { dispatching.Remove(session); } }
    }

    void Deliver(string session, (DeliveryHeader Header, string Body)[] sent)
    {
        foreach (var (header, body) in sent)
        {
            if (journal.Uncertain) { break; }
            if (journal.Write(session, header, body, DeliveryState.Delivered) == DeliveryState.Delivered) { Collect(header.Id); }
        }
        if (journal.Uncertain) { uncertain = true; gate.MarkJournalUncertain(); }
    }

    // Read-only: a watch's resume only reads the transcript once its keys were released, and the lane goes on meanwhile.
    async Task ObserveAsync(string session)
    {
        (string Session, Parked Entry, DateTimeOffset Until)[] mine;
        lock (sync)
        {
            // An expired watch ends with its sends left unconfirmed, as before #6110.
            var now = time.GetUtcNow(); watched.RemoveAll(w => w.Until <= now);
            mine = uncertain ? [] : [.. watched.Where(w => w.Session == session)];
        }
        foreach (var watch in mine)
        {
            var seen = TargetFailure?.Invoke(session) is not null ? null : await watch.Entry.Resume();
            lock (sync) { if (seen != ReplyResult.ResumeWatching && watched.Remove(watch) && seen == ReplyResult.ResumeDelivered && !uncertain) { Deliver(session, watch.Entry.Sent); } }
        }
    }
}
