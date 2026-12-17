using AgentBridge.Protocol;
namespace AgentBridge.Host;
internal sealed partial class DeliveryLaneScheduler
{
    sealed record Parked(Func<Task<string?>> Resume, (DeliveryHeader Header, string Body)[] Sent, QueueDeferral Deferral);
    readonly Dictionary<string, Parked> parked = new(StringComparer.Ordinal);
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
            var reason = TargetFailure?.Invoke(session) is not null ? null : await entry.Resume();
            var delivered = reason == ReplyResult.ResumeDelivered;
            lock (sync)
            {
                // The fleet wire admits only LaneErrors' closed reasons; any other keeps the park's own.
                if (reason is not null && !delivered)
                {
                    var wire = reason is "composer-unverified" or "foreign-draft" ? reason : entry.Deferral.LaneError;
                    parked[session] = entry with { Deferral = entry.Deferral with { Reason = reason, LaneError = wire } };
                    return LaneResult.Waiting;
                }
                // #4791 item 4: the agent recorded the host's own recovery Enter, so the parked sends end delivered, not a
                // stale unconfirmed receipt that invites a duplicate resend.
                if (delivered)
                { foreach (var (header, body) in entry.Sent) { if (journal.Uncertain) { break; } journal.Write(session, header, body, DeliveryState.Delivered); } }
                if (journal.Uncertain) { uncertain = true; gate.MarkJournalUncertain(); }
                if (Head(session) is not null) { deferrals[session] = new() { Snapshot = Pending(session, entry.Deferral) }; }
                foreach (var (header, _) in entry.Sent) { fences.Remove((session, header.Id)); }
                parked.Remove(session); return LaneResult.HandedOff;
            }
        }
        finally { lock (sync) { dispatching.Remove(session); } }
    }
}
