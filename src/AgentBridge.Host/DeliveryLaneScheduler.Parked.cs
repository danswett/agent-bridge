using AgentBridge.Protocol;
namespace AgentBridge.Host;
internal sealed partial class DeliveryLaneScheduler
{
    // Pending: the ids whose senders were told recovery is pending, so are told again however the park lets go (#8537 review).
    // Why: the dispatch's own reason, kept so a send taken back out and offered again still says what stopped it (#8504).
    sealed record Parked(Func<Task<string?>> Resume, (DeliveryHeader Header, string Body)[] Sent, QueueDeferral Deferral) { public string? Why { get; init; } public string[] Pending { get; init; } = []; }
    readonly Dictionary<string, Parked> parked = new(StringComparer.Ordinal);
    // #6110: released parks whose words the agent may still record, observed at each later pass with no key and no hold on the lane,
    // for as long as the host's own late watch (Program's LateWatch): an idle session is not kept in the pump's work set for good.
    static readonly TimeSpan WatchFor = TimeSpan.FromMinutes(5);
    // #6858: past WatchFor a watch no longer keeps the lane's passes going, but any later pass for its session still looks, keyless,
    // for a day, so an agent that submits ours after a long turn still upgrades the record; the oldest go past MaxLingering.
    static readonly TimeSpan LingerFor = TimeSpan.FromHours(24);
    const int MaxLingering = 256;
    readonly List<(string Session, Parked Entry, DateTimeOffset Until)> watched = [];
    bool Watching(string session) { var now = time.GetUtcNow(); return watched.Exists(w => w.Session == session && w.Until > now); }
    // #6858: a lingering watch is not pending work; the pump looks for it, keyless and with no console refresh, when its session changes.
    internal bool Lingering(string session) { lock (sync) { return watched.Exists(w => w.Session == session); } }
    internal Task ObserveLingeringAsync(string session) => ObserveAsync(session);
    // Chief S54: a Submitted ring inside its proof window is not pending work either, but a session change looks for its sighting the
    // same way (its transcript only, no key and no console refresh), so a prompt the agent took at once does not park the lane.
    internal bool Sighting(string session) => Mailbox?.AwaitingSighting(session) == true;
    internal void ObserveSighting(string session)
    {
        if (Mailbox is not { } mail) { return; }
        try { mail.Sight(session); }
        finally { lock (sync) { LatchJournalUncertainty(); } }
    }
    internal bool CanResume(string session) { lock (sync) { return parked.ContainsKey(session); } }
    const string TypedUnconfirmed = "typed-unconfirmed";
    // #7798: the journal reason of a reserved send whose handoff typed nothing and that the lane offered again under a fresh id.
    const string NothingTyped = "nothing-typed-offered-again";
    // #8504: the journal reason of a typed send (cut off, or typed whole but never submitted) whose words the host took back out, offered again under the fresh id it names.
    const string TakenBackAgain = "taken-back-offered-again";
    // Audit item 3: a typed send with no resume of its own waits for a positive empty composer read that began after the
    // park. Get answers only snapshots at most MaxAge old, so once more than MaxAge has passed since the park any answer was
    // read after it (Program wires the scheduler and LaneScreens to the same clock). It never types.
    // #6858: with the dispatch's read-only `recorded`, the agent's own later submit of what it queued (a busy session takes the keys
    // and clears its box) delivers the parked sends, and an empty box with nothing recorded yet is watched rather than let go.
    Func<Task<string?>> Settled(string session, long at, Func<bool?>? recorded = null)
    {
        var released = false;
        var never = false;
        return () =>
        {
            bool? seen = false;
            // A "never" is final: the box still decides when the lane goes on, but no later read delivers these sends.
            if (!never)
            {
                try { seen = recorded?.Invoke(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { seen = false; }
                never = recorded is not null && seen == false;
            }
            if (seen == true) { return Task.FromResult<string?>(ReplyResult.ResumeDelivered); }
            if (!released)
            {
                lock (sync)
                {
                    if (time.GetElapsedTime(at) <= Lite.LaneScreens.MaxAge || screen(session) is not { Empty: true })
                    { return Task.FromResult<string?>(TypedUnconfirmed); }
                }
                released = true;
            }
            return Task.FromResult<string?>(recorded is not null && seen is null ? ReplyResult.ResumeWatching : null);
        };
    }
    // #6258: the deferral reason of a watch on a send the agent queued natively and has not taken yet.
    const string QueuedUntaken = "queued-untaken";
    // #6258: a native-queued send's watch: delivered on the take of its own request id, watching until then, ended by a false or a failed read.
    static Func<Task<string?>> Taking(Func<bool?> taken) => () =>
    {
        bool? seen;
        try { seen = taken(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { seen = false; }
        return Task.FromResult<string?>(seen switch { true => ReplyResult.ResumeDelivered, null => ReplyResult.ResumeWatching, false => null });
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
            // Owner (A), Dec 12: the host took its own never-submitted text back out, so each parked send is offered again under a
            // fresh request id with the authority it was admitted under; the original stays unconfirmed, never delivered.
            var again = reason == ReplyResult.ResumeCleared;
            List<(Authority Authority, DeliveryHeader Header, string Body, bool Durable)> redeliver = [];
            lock (sync)
            {
                // The fleet wire admits only LaneErrors' closed reasons; any other keeps the park's own.
                if (reason is not null && !delivered && !again && reason != ReplyResult.ResumeWatching)
                {
                    var wire = reason is "composer-unverified" or "foreign-draft" ? reason : entry.Deferral.LaneError;
                    parked[session] = entry with { Deferral = entry.Deferral with { Reason = reason, LaneError = wire } };
                    WatchBox(session, screen(session), reason);
                    return LaneResult.Waiting;
                }
                // #4791 item 4: the agent recorded the host's own recovery Enter, so the parked sends end delivered, not a
                // stale unconfirmed receipt that invites a duplicate resend.
                Deliver(session, delivered ? entry.Sent : []);
                if (reason == ReplyResult.ResumeWatching)
                {
                    watched.Add((session, entry, time.GetUtcNow() + WatchFor));
                    if (watched.Count > MaxLingering) { watched.RemoveAt(0); }
                }
                if (Head(session) is not null) { deferrals[session] = new() { Snapshot = Pending(session, entry.Deferral), Parked = true }; }
                foreach (var (header, body) in entry.Sent)
                {
                    if (again && fences.TryGetValue((session, header.Id), out var authority))
                    { redeliver.Add((authority, header, body, recoverable.Contains(Guid.Parse(header.Id)))); }
                    fences.Remove((session, header.Id));
                }
                parked.Remove(session);
                boxHeld.Remove(session); // the park got through, so the box let it go: a draft from now on starts its own stretch (#7294 review)
            }
            var offered = Reoffer(session, redeliver);
            // #8504: the original's journal reason and notice still said "not retried"; each now names the fresh id it went out
            // under, so its sender neither resends it nor reads it as lost.
            // #8899 review: a fresh id that was offered is durable, so its sender hears it even when the annotation cannot be
            // journaled; the journal's uncertainty still latches the lane below.
            List<LaneNotice> told = [];
            lock (sync)
            {
                foreach (var (_, header, body, _) in redeliver)
                {
                    if (!offered.TryGetValue(header.Id, out var fresh)) { continue; }
                    var why = entry.Why is { Length: > 0 } w ? $"{TakenBackAgain} as {fresh:D}; {w}" : $"{TakenBackAgain} as {fresh:D}";
                    if (!journal.Uncertain)
                    {
                        try { journal.Write(session, header, body, DeliveryState.Unconfirmed, reason: why); }
                        catch (InvalidOperationException) { }
                    }
                    told.Add(new(session, header, $"Target {session}: never submitted; taken back out of the box; offered again as {fresh:D}.",
                        DeliveryNoticeCause.Reoffered) { Again = fresh });
                }
                if (journal.Uncertain) { uncertain = true; gate.MarkJournalUncertain(); }
            }
            // Let go without being offered again: a sender told recovery was pending now hears it stays unconfirmed.
            if (!delivered)
            {
                foreach (var (header, _) in entry.Sent.Where(s => entry.Pending.Contains(s.Header.Id) && !told.Any(n => n.Item.Id == s.Header.Id)))
                { told.Add(new(session, header, $"Target {session}: handoff unconfirmed; no retry.", DeliveryNoticeCause.Unconfirmed)); }
            }
            foreach (var n in told) { notice(n); }
            return LaneResult.HandedOff;
        }
        finally { lock (sync) { dispatching.Remove(session); } }
    }

    // #7798: how many times in a row each fresh id's send was offered again after a handoff that typed nothing; bounded, so an
    // injector that never starts ends the send unconfirmed rather than looping. Memory only: a restart starts the count again.
    // An id that leaves the lane another way (mailboxed, dropped, delivered) leaves its count behind; only those are pruned, and a
    // full map of live counts offers nothing again (the send stays unconfirmed) rather than lose a count and loop.
    readonly Dictionary<Guid, int> reoffers = [];
    readonly HashSet<Guid> offering = []; // counted fresh ids whose Offer has not returned yet
    const int MaxReoffers = 3;
    internal int MaxCounted = 1024;

    // Under sync: true when the fresh id's count is recorded.
    bool CountReoffer(Guid fresh, int generation)
    {
        if (reoffers.Count >= MaxCounted)
        {
            HashSet<Guid> live = [.. offering];
            foreach (var (_, id) in inFlight) { if (Guid.TryParse(id, out var g)) { live.Add(g); } }
            foreach (var lanes in sessions.Values)
            {
                foreach (var item in lanes.Urgent.Concat(lanes.Queueable)) { if (Guid.TryParse(item.Header.Id, out var g)) { live.Add(g); } }
            }
            foreach (var dead in reoffers.Keys.Where(k => !live.Contains(k)).ToArray()) { reoffers.Remove(dead); }
            if (reoffers.Count >= MaxCounted) { return false; }
        }
        reoffers[fresh] = generation; offering.Add(fresh);
        return true;
    }

    // Outside the lock: Offer takes it, and refuses (and records) a send whose authority has lapsed meanwhile. Its durable
    // payload is rebound to the fresh id, so the replacement survives a restart and takes the normal mailbox route. An FYI
    // stays FYI; a topic is not carried, so a late replacement never supersedes (drops) a newer update, and a granted urgent
    // goes normal (a fresh id would spend another grant). Returns each original id offered again, with the fresh id it went out under.
    Dictionary<string, Guid> Reoffer(string session, List<(Authority Authority, DeliveryHeader Header, string Body, bool Durable)> redeliver, int generation = 0)
    {
        Dictionary<string, Guid> offered = new(StringComparer.Ordinal);
        foreach (var (authority, header, body, durable) in redeliver)
        {
            var fresh = Guid.NewGuid();
            try
            {
                var saved = durable ? QueueStore?.TryLoad(Guid.Parse(header.Id)) : null;
                // A durable send whose payload cannot be read now is never downgraded to a memory-only offer: it stays unconfirmed.
                if (durable && saved is null) { continue; }
                // #6850: an owner's normal reply stays normal, so its replacement still waits for the turn the owner chose to wait for.
                var priority = header.Priority == "fyi" ? new DeliveryPriorityRequest("fyi")
                    : authority.Sender.Owner && header.Priority == "normal" ? new DeliveryPriorityRequest() : null;
                if (generation > 0) { lock (sync) { if (!CountReoffer(fresh, generation)) { continue; } } }
                try
                {
                    var status = Offer(fresh, session, authority.Sender, body, authority.Current, authority.Revoked, priority,
                        durable: saved is null ? null : saved with { Request = fresh }, dispatch: authority.Dispatch, verifiedPrincipal: authority.Principal);
                    if (status.State != DeliveryOfferState.Refused) { offered[header.Id] = fresh; }
                    else if (generation > 0) { lock (sync) { reoffers.Remove(fresh); } }
                }
                finally { if (generation > 0) { lock (sync) { offering.Remove(fresh); } } }
            }
            catch (InvalidOperationException) { break; } // an uncertain journal saves no offer; the originals stay unconfirmed
        }
        return offered;
    }

    void Deliver(string session, (DeliveryHeader Header, string Body)[] sent)
    {
        foreach (var (header, body) in sent)
        {
            if (journal.Uncertain) { break; }
            var written = journal.Write(session, header, body, DeliveryState.Delivered);
            Log?.Invoke(Outcome(session, header, written, null));
            if (written == DeliveryState.Delivered) { Collect(header.Id); }
        }
        if (journal.Uncertain) { uncertain = true; gate.MarkJournalUncertain(); }
    }

    // Read-only: a watch's resume only reads the transcript once its keys were released, and the lane goes on meanwhile.
    async Task ObserveAsync(string session)
    {
        (string Session, Parked Entry, DateTimeOffset Until)[] mine;
        lock (sync)
        {
            // An expired watch ends with its sends left unconfirmed, as before #6110; #6858 keeps it a day past WatchFor.
            var now = time.GetUtcNow(); watched.RemoveAll(w => w.Until + LingerFor <= now);
            mine = uncertain ? [] : [.. watched.Where(w => w.Session == session)];
        }
        foreach (var watch in mine)
        {
            var seen = TargetFailure?.Invoke(session) is not null ? null : await watch.Entry.Resume();
            lock (sync) { if (seen != ReplyResult.ResumeWatching && watched.Remove(watch) && seen == ReplyResult.ResumeDelivered && !uncertain) { Deliver(session, watch.Entry.Sent); } }
        }
    }
}
