using System.Collections.Concurrent;

namespace AgentBridge.Host.Delivery;

// What every delivery into a live session shares, answers and replies alike, so their keys
// can never interleave: one delivery per session at a time (a second is busy), and one
// worker typing at a time across all sessions. A host makes one and hands it to each
// service that types.
public sealed class DeliveryGate
{
    readonly Lock state = new();
    readonly ConcurrentDictionary<string, Guid> sessions = new(StringComparer.Ordinal);
    readonly SemaphoreSlim typing = new(1, 1);
    readonly TimeProvider time;
    int deliveries;
    bool isTyping;
    bool uncertain;
    bool unknownWorker;
    // The end of each injector worker that failed by exception, which may still be sending keys.
    readonly List<Task> failedWorkers = [];
    Exclusion? exclusion;
    StopLease? stopping;
    // Set by a supervisor's hand-over (#8403) and never cleared: the host is leaving, so nothing new is admitted even after
    // its stop's wait for the fence has timed out and handed the fence back.
    bool closedForGood;

    public DeliveryGate(TimeProvider? time = null) => this.time = time ?? TimeProvider.System;

    public enum Blocker { Typing, DeliveryInFlight, LifecycleInProgress, JournalUncertain }

    public void MarkJournalUncertain() { lock (state) { uncertain = true; } }

    // An uncommitted quiet lease (one beginning its commit included) is revoked too, so it can no longer clear or commit
    // a departure after the hand-over (Copilot on #8507), and its expiry cleanup runs as Expire's does, outside the lock.
    public void CloseForGood()
    {
        Exclusion? revoked = null;
        lock (state)
        {
            closedForGood = true;
            if (exclusion is { Committed: false } held) { exclusion = null; revoked = held; }
        }
        if (revoked is not null) { _ = Task.Run(revoked.NotifyExpired); }
    }

    // An injector that threw may have left its worker typing. exited completes once the worker is
    // proven gone (InjectorWorkerException); null, or a faulted task, means nobody can tell, and
    // no planned stop is granted after it: a stopped or restarted host could otherwise leave the
    // old worker sending keys into a question asked after it.
    public void MarkWorkerUncertain(Task? exited)
    {
        lock (state)
        {
            if (exited is null) { unknownWorker = true; }
            else { failedWorkers.Add(exited); }
            WorkerUncertain();
        }
    }

    bool WorkerUncertain()
    {
        failedWorkers.RemoveAll(worker =>
        {
            if (!worker.IsCompleted) { return false; }
            if (!worker.IsCompletedSuccessfully) { unknownWorker = true; _ = worker.Exception; }
            return true;
        });
        return unknownWorker || failedWorkers.Count != 0;
    }

    bool IsUncertain => WorkerUncertain() || uncertain;

    public bool HasUncertainWorker { get { lock (state) { return WorkerUncertain(); } } }
    public bool Uncertain { get { lock (state) { return IsUncertain; } } } // any lane's journal doubt, or a worker that may still type

    // Null once every injector worker that failed is proven gone; otherwise completes when they
    // are, or faults if one never can be. Unknown proof must never let a stop kill or say ended.
    internal Task? WorkerProof()
    {
        lock (state)
        {
            if (!WorkerUncertain()) { return null; }
            return unknownWorker ? Task.FromException(new InvalidOperationException("an injector worker's end cannot be proven"))
                : Task.WhenAll(failedWorkers);
        }
    }

    // A stop may pass a provisional exclusion only: a committing or committed departure stays
    // fenced, or the host could exit before the newly accepted stop settles.
    bool Excludes(bool allowExclusion) =>
        exclusion is not null && (!allowExclusion || exclusion.Committed || exclusion.Committing);

    // Admission must precede OutcomeMemory's Task.Run, not just the later session claim.
    public IDisposable? TryEnterDelivery() => TryEnterDelivery(false);

    internal IDisposable? TryEnterDelivery(bool allowExclusion)
    {
        lock (state)
        {
            Expire();
            if (Excludes(allowExclusion) || stopping is not null || closedForGood) { return null; }
            deliveries++;
            return new Delivery(this);
        }
    }

    sealed class Delivery(DeliveryGate owner) : IDisposable
    {
        int disposed;
        internal void Complete<T>(TaskCompletionSource<T> outcome, T result, Exception? error)
        {
            lock (owner.state)
            {
                if (error is null) { outcome.SetResult(result); }
                else { outcome.TrySetException(error); }
                Dispose();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) { return; }
            lock (owner.state)
            {
                owner.deliveries--;
                if (owner.deliveries == 0) { owner.stopping?.Quiet.TrySetResult(); }
            }
            owner.AdmissionReleased?.Invoke();
        }
    }

    // Test hook: runs right after a delivery's admission is released, so a test can assert
    // the outcome had already completed (a quiet grant could otherwise overtake it).
    internal Action? AdmissionReleased;
    // Tests distinguish an actual queued wait from an earlier screen read.
    internal TaskCompletionSource? TypingQueued;

    internal void Complete<T>(IDisposable admission, TaskCompletionSource<T> outcome, T result, Exception? error = null) =>
        ((Delivery)admission).Complete(outcome, result, error);

    // Blocks new deliveries immediately, but leaves admitted deliveries free to finish their
    // typing and confirmation. A timeout refuses the stop; it must not abandon an injector.
    // A latched journal uncertainty does not refuse it once nothing is in flight or typing and
    // every injector worker that failed is proven gone; one whose end cannot be proven refuses it.
    public async Task<IDisposable?> PrepareStopAsync(TimeSpan timeout, CancellationToken cancellation = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(timeout);
        StopLease? mine = null;
        try
        {
            while (mine is null)
            {
                Task? released;
                lock (state)
                {
                    released = stopping?.Released.Task;
                    if (released is null)
                    {
                        stopping = mine = new StopLease(this);
                        if (deliveries == 0) { mine.Quiet.SetResult(); }
                    }
                }
                if (released is not null) { await released.WaitAsync(limit.Token); }
            }
            await mine.Quiet.Task.WaitAsync(limit.Token);
            Task[] workers;
            lock (state)
            {
                WorkerUncertain();
                if (unknownWorker) { return null; }
                workers = [.. failedWorkers];
            }
            try { await Task.WhenAll(workers).WaitAsync(limit.Token); }
            catch (Exception e) when (e is not OperationCanceledException) { return null; }
            lock (state)
            {
                // Uncertainty forbids a graceful departure, not a recovery stop: with new deliveries
                // blocked, none in flight and every failed worker gone, nothing can type again.
                if (!isTyping && !WorkerUncertain())
                {
                    var lease = mine;
                    mine = null;
                    return lease;
                }
            }
            return null;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return null;
        }
        finally { mine?.Dispose(); }
    }

    sealed class StopLease(DeliveryGate owner) : IDisposable
    {
        internal TaskCompletionSource Quiet { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Dispose()
        {
            lock (owner.state)
            {
                if (!ReferenceEquals(owner.stopping, this)) { return; }
                owner.stopping = null;
                Released.TrySetResult();
            }
        }
    }

    internal Exclusion? TryExclude(TimeSpan lifetime, out Blocker blocker)
    {
        if (lifetime <= TimeSpan.Zero || lifetime > TimeSpan.FromSeconds(30)) { throw new ArgumentOutOfRangeException(nameof(lifetime)); }
        lock (state)
        {
            Expire();
            blocker = IsUncertain ? Blocker.JournalUncertain : isTyping ? Blocker.Typing
                : deliveries > 0 || !sessions.IsEmpty ? Blocker.DeliveryInFlight : Blocker.LifecycleInProgress;
            if (IsUncertain || isTyping || deliveries > 0 || !sessions.IsEmpty || exclusion is not null || stopping is not null || closedForGood) { return null; }
            return exclusion = new Exclusion(this, lifetime);
        }
    }

    void Expire()
    {
        if (exclusion is { Committed: false, Committing: false } held && time.GetElapsedTime(held.Started) >= held.Lifetime)
        {
            exclusion = null;
            // Never call a host/transport callback while holding the delivery lock.
            _ = Task.Run(held.NotifyExpired);
        }
    }

    internal sealed class Exclusion : IDisposable
    {
        readonly DeliveryGate owner;
        readonly ITimer timer;
        internal long Started { get; }
        internal TimeSpan Lifetime { get; }
        internal bool Committed { get; private set; }
        internal bool Committing { get; private set; }
        // Monotonic and lock-free: Started and Lifetime never change.
        internal bool LifetimeElapsed => owner.time.GetElapsedTime(Started) >= Lifetime;
        internal event Action? Expired;
        internal void NotifyExpired() => Expired?.Invoke();

        internal Exclusion(DeliveryGate owner, TimeSpan lifetime)
        {
            this.owner = owner;
            Started = owner.time.GetTimestamp();
            Lifetime = lifetime;
            timer = owner.time.CreateTimer(_ => { lock (owner.state) { owner.Expire(); } }, null, lifetime, Timeout.InfiniteTimeSpan);
        }

        internal bool IsCurrent
        {
            get { lock (owner.state) { owner.Expire(); return ReferenceEquals(owner.exclusion, this); } }
        }

        // TryBeginCommit's checks without beginning a commit (D3c, a slot install's last look): whether this exclusion
        // still holds, unexpired and uncommitted, and what is typed, delivered or uncertain now.
        internal bool StillHeld(out Blocker? blocker)
        {
            lock (owner.state)
            {
                owner.Expire();
                blocker = owner.IsUncertain ? Blocker.JournalUncertain : owner.isTyping ? Blocker.Typing
                    : owner.deliveries > 0 || !owner.sessions.IsEmpty ? Blocker.DeliveryInFlight : null;
                return ReferenceEquals(owner.exclusion, this) && !Committed && !Committing && owner.time.GetElapsedTime(Started) < Lifetime;
            }
        }

        internal bool TryBeginCommit(out Blocker? blocker)
        {
            lock (owner.state)
            {
                owner.Expire();
                blocker = owner.IsUncertain ? Blocker.JournalUncertain : owner.isTyping ? Blocker.Typing
                    : owner.deliveries > 0 || !owner.sessions.IsEmpty ? Blocker.DeliveryInFlight : null;
                if (!ReferenceEquals(owner.exclusion, this) || Committed || Committing) { return false; }
                Committing = true;
                return true;
            }
        }

        internal bool TryCommit(DepartureConnection connection, long generation, bool negotiated, long revision, out bool connectionChanged)
        {
            lock (owner.state)
            {
                connectionChanged = false;
                if (!ReferenceEquals(owner.exclusion, this) || !Committing || Committed
                    || owner.IsUncertain || owner.isTyping || owner.deliveries > 0 || !owner.sessions.IsEmpty
                    || owner.time.GetElapsedTime(Started) >= Lifetime) { return false; }
                lock (connection.Sync)
                {
                    if (!connection.Matches(generation, negotiated, revision)) { connectionChanged = true; return false; }
                    Committed = true;
                    Committing = false;
                    return true;
                }
            }
        }

        internal void Dispose()
        {
            lock (owner.state)
            {
                if (Committed) { return; }
                if (ReferenceEquals(owner.exclusion, this)) { owner.exclusion = null; }
            }
            timer.Dispose();
        }

        void IDisposable.Dispose() => Dispose();
    }

    // Takes the session for this request, or false while another request holds it.
    public bool TryClaim(string sessionId, Guid request) => TryClaim(sessionId, request, false);

    internal bool TryClaim(string sessionId, Guid request, bool allowExclusion)
    {
        lock (state)
        {
            Expire();
            // Copilot on #10794: closed for good too, or a keeper refresh (which claims with no delivery admission) could end a keeper.
            return !Excludes(allowExclusion) && !closedForGood && sessions.TryAdd(sessionId, request);
        }
    }

    // Owner priority (m125): an agent's delivery yields the session to a person. It takes no session a person's reply waits
    // for, and a person's reply that finds one typing waits for it to let go instead of being refused as busy.
    readonly Dictionary<string, int> personsWaiting = new(StringComparer.Ordinal);
    readonly HashSet<Guid> yielding = [];
    TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool TryClaimYielding(string sessionId, Guid request)
    {
        lock (state)
        {
            Expire();
            if (Excludes(false) || personsWaiting.ContainsKey(sessionId) || !sessions.TryAdd(sessionId, request)) { return false; }
            yielding.Add(request);
            return true;
        }
    }

    // Takes the session for a person's reply, waiting up to patience while a yielding delivery holds it; false (busy) at once
    // when anything else holds it (another person's reply, an answer, a lane's own recovery) or a departure is preparing.
    public async Task<bool> ClaimForPersonAsync(string sessionId, Guid request, TimeSpan patience, CancellationToken cancellationToken = default)
    {
        Task wake;
        lock (state)
        {
            Expire();
            if (Excludes(false)) { return false; }
            if (sessions.TryAdd(sessionId, request)) { return true; }
            if (!sessions.TryGetValue(sessionId, out var holder) || !yielding.Contains(holder)) { return false; }
            personsWaiting[sessionId] = personsWaiting.GetValueOrDefault(sessionId) + 1;
            wake = released.Task;
        }
        var started = time.GetTimestamp();
        try
        {
            while (true)
            {
                var left = patience - time.GetElapsedTime(started);
                if (left <= TimeSpan.Zero) { return false; }
                try { await wake.WaitAsync(left, time, cancellationToken); }
                catch (TimeoutException) { return false; }
                catch (OperationCanceledException) { return false; }
                lock (state)
                {
                    Expire();
                    if (Excludes(false)) { return false; }
                    if (sessions.TryAdd(sessionId, request)) { return true; }
                    if (!sessions.TryGetValue(sessionId, out var holder) || !yielding.Contains(holder)) { return false; }
                    wake = released.Task;
                }
            }
        }
        finally
        {
            lock (state)
            {
                if (--personsWaiting[sessionId] == 0) { personsWaiting.Remove(sessionId); }
            }
        }
    }

    public void Release(string sessionId, Guid request)
    {
        TaskCompletionSource wake;
        lock (state)
        {
            if (!sessions.TryRemove(new KeyValuePair<string, Guid>(sessionId, request))) { return; }
            yielding.Remove(request);
            (wake, released) = (released, new(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        wake.TrySetResult();
    }

    // The one typing slot. Whoever holds it makes its last checks, types, and lets go.
    public Task WaitToTypeAsync() => WaitToTypeAsync(CancellationToken.None);

    public async Task WaitToTypeAsync(CancellationToken cancellationToken)
    {
        // #8982: a free slot is taken at once; the caller's budget bounds only a queued wait, so a spent token never refuses a free slot.
        var wait = typing.Wait(0) ? Task.CompletedTask : typing.WaitAsync(cancellationToken);
        if (!wait.IsCompleted) { TypingQueued?.TrySetResult(); }
        await wait;
        lock (state)
        {
            Expire();
            if (exclusion is not null)
            {
                typing.Release();
                throw new InvalidOperationException("the host is preparing a departure");
            }
            isTyping = true;
        }
    }

    public void DoneTyping()
    {
        lock (state) { isTyping = false; }
        typing.Release();
    }

    // #5968: the doorbell's non-blocking take of the one typing slot; false while anyone types, a departure is preparing,
    // or a stop is preparing or holds its lease (a doorbell may run outside delivery admission, so the stop must fence it here).
    // #5979: also false while a failed injector's worker may still be sending keys, or the journal is uncertain.
    public bool TryTypeNow()
    {
        if (!typing.Wait(0)) { return false; }
        lock (state)
        {
            Expire();
            if (exclusion is not null || stopping is not null || IsUncertain || closedForGood) { typing.Release(); return false; }
            isTyping = true;
        }
        return true;
    }
}

// Each request's outcome, by its UUID: a resend gets the first request's outcome (still
// pending, or settled) and starts nothing. Settled outcomes are forgotten after RememberFor;
// the contract promises at least 10 minutes.
internal sealed class OutcomeMemory<T>(TimeProvider time, TimeSpan rememberFor, DeliveryGate? deliveryGate = null, Func<T>? blocked = null,
    Func<Guid, (bool Known, T Value)>? remembered = null, Func<Guid, T, object?, T>? remember = null, bool allowExclusion = false)
{
    readonly Lock gate = new();
    readonly Dictionary<(Guid Key, string? Scope), Entry> requests = [];

    sealed class Entry(DeliveryTimeline? timeline)
    {
        public TaskCompletionSource<T> Outcome { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DeliveryTimeline? Timeline { get; } = timeline;
        public DateTimeOffset? Settled;
        // What a read-only recheck has made of the settled outcome since (#467): the latest one,
        // finished or still reading, which a repeat then gets.
        public Task<T>? Rechecked;
        // Who admitted it, and for what (an answer's sender, session and question): a lookup by
        // the request's UUID is a repeat only when it says the same, decided under the lock.
        public object? Owner;
    }

    // Whether the request is remembered now, pending or settled. Reads only: nothing is started.
    public bool Knows(Guid key, string? scope = null)
    {
        lock (gate)
        {
            Forget();
            return requests.ContainsKey((key, scope));
        }
    }

    // Forgets a settled outcome its owner's next Once must not be answered with (stale says so), so that Once runs again; a request
    // still running, or another owner's, is kept.
    public void Retire(Guid key, object owner, Func<T, bool> stale)
    {
        lock (gate)
        {
            if (requests.TryGetValue((key, null), out var entry) && entry.Settled is not null && Equals(entry.Owner, owner)
                && entry.Outcome.Task.IsCompletedSuccessfully && stale(entry.Outcome.Task.Result)) { requests.Remove((key, null)); }
        }
    }

    // For a request with no stages to report (a stop, a launch).
    public Task<T> Once(Guid key, Func<Task<T>> deliver, Action<T> settled, object? owner = null,
        Func<Task<T>>? foreign = null, Func<T, T>? repeated = null) =>
        Run(key, null, null, _ => deliver(), settled, owner: owner, foreign: foreign, repeated: repeated);

    public Task<T>? Read(Guid key, object owner)
    {
        lock (gate)
        {
            Forget();
            return requests.TryGetValue((key, null), out var entry) && Equals(entry.Owner, owner)
                ? entry.Rechecked ?? entry.Outcome.Task : null;
        }
    }

    // The known outcome for a repeat; otherwise runs deliver once, off the caller's channel:
    // a channel that closes mid-delivery must not cut it short, and a resend on the next
    // channel gets the outcome. Either way the watch follows the one delivery's stages.
    // recheck, given a settled outcome, may say what it has come to since (an unconfirmed answer
    // the session recorded late, #467); it must never act, only read, and what it says is kept as
    // the request's outcome from then on. It may take a bounded moment, and a repeat meanwhile
    // gets that same recheck's outcome.
    // owner: what the request was admitted for. A UUID already remembered for another owner is
    // not a repeat: nothing of its outcome is given, no watch is attached, and foreign (which
    // must start a request of its own under another UUID) answers instead.
    // repeated: how a repeat's outcome is said, applied to every call that is not the one
    // admission, decided under the same lock as the admission.
    // historical: read identity-bound history atomically on a cache miss, before delivery admission.
    // A receipt bypasses delivery; Cache=false returns a refusal or lookup failure without retaining it.
    public Task<T> Once(Guid key, DeliveryWatch? watch, Func<DeliveryTimeline> timeline, Func<DeliveryTimeline, Task<T>> deliver, Action<T> settled,
        Func<T, Task<T?>>? recheck = null, object? owner = null, Func<Task<T>>? foreign = null, Func<T, T>? repeated = null, string? scope = null, Func<(T Value, bool Cache)?>? historical = null) =>
        Run(key, watch, timeline, t => deliver(t!), settled, recheck, owner, foreign, repeated, scope, historical);

    Task<T> Run(Guid key, DeliveryWatch? watch, Func<DeliveryTimeline>? timeline, Func<DeliveryTimeline?, Task<T>> deliver, Action<T> settled,
        Func<T, Task<T?>>? recheck = null, object? owner = null, Func<Task<T>>? foreign = null, Func<T, T>? repeated = null, string? scope = null, Func<(T Value, bool Cache)?>? historical = null)
    {
        if (scope is not null && (remembered is not null || remember is not null))
            throw new InvalidOperationException("Scoped outcome memory cannot use an unscoped persistence callback.");
        var identity = (key, scope);
        Entry entry = null!;
        bool repeat = false;
        bool divert = false;
        IDisposable? delivery = null;
        Task<T>? rechecked = null;
        // An outcome remembered from before a restart (remembered), with nothing in memory for it.
        (bool Known, T Value) prior = default;
        (T Value, bool Cache)? history = null;
        // A recheck started by this repeat waits for its watch: one that reads the late record
        // and confirms at once would otherwise confirm before the repeat's arrival is taken, and
        // its timings say confirmed 0 (#510 review).
        TaskCompletionSource? watching = null;
        lock (gate)
        {
            Forget();
            repeat = requests.TryGetValue(identity, out var known);
            if (repeat && foreign is not null && !Equals(known!.Owner, owner)) { divert = true; }
            else
            {
                if (!repeat && remembered is not null) { prior = remembered(key); }
                if (!prior.Known)
                {
                    if (!repeat) { history = historical?.Invoke(); }
                    if (history is { Cache: false } rejected) { return Task.FromResult(rejected.Value); }
                    if (!repeat && history is null && deliveryGate is not null && (delivery = deliveryGate.TryEnterDelivery(allowExclusion)) is null)
                    {
                        // Never remembered: nothing was admitted or typed, and a receipt would refuse the
                        // same request for RememberFor even after a stop that did not happen.
                        return Task.FromResult(blocked is null ? throw new InvalidOperationException("no departure refusal was supplied") : blocked());
                    }
                    try { entry = known ?? (requests[identity] = new Entry(timeline?.Invoke()) { Owner = owner }); }
                    catch { delivery?.Dispose(); throw; }
                    if (repeat && recheck is not null && entry.Settled is not null)
                    {
                        var latest = entry.Rechecked ?? entry.Outcome.Task;
                        // One still reading is the answer to this repeat too; a finished one is read again.
                        if (latest.IsCompletedSuccessfully)
                        {
                            watching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                            rechecked = entry.Rechecked = Recheck(recheck, latest.Result, watching.Task);
                        }
                        else { rechecked = entry.Rechecked = latest; }
                    }
                }
            }
        }
        if (divert) { return foreign!(); }
        // Remembered from before a restart: read again what an unconfirmed one has come to since, as
        // a repeat in memory is (#1159 slice 0), outside the lock, typing nothing.
        if (prior.Known) { return recheck is null ? Task.FromResult(prior.Value) : Recheck(recheck, prior.Value, Task.CompletedTask); }
        // Outside the lock: a repeat's watch may hear a stage already reached, at once.
        entry.Timeline?.Watch(watch, first: !repeat);
        watching?.SetResult();
        if (repeat)
        {
            var said = rechecked ?? entry.Rechecked ?? entry.Outcome.Task;
            return repeated is null ? said : Said(said, repeated);
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var result = history is { } receipt ? receipt.Value : await deliver(entry.Timeline);
                if (remember is not null) { result = remember(key, result, entry.Owner); }
                lock (gate) { entry.Settled = time.GetUtcNow(); }
                settled(result);
                entry.Timeline?.Settled();
                if (delivery is not null) { deliveryGate!.Complete(delivery, entry.Outcome, result); }
                else { entry.Outcome.SetResult(result); }
            }
            catch (Exception e)
            {
                deliveryGate?.MarkJournalUncertain();
                lock (gate) { entry.Settled = time.GetUtcNow(); }
                if (delivery is not null) { deliveryGate!.Complete(delivery, entry.Outcome, default!, e); }
                else { entry.Outcome.TrySetException(e); }
            }
            finally { delivery?.Dispose(); }
        }, CancellationToken.None);
        return entry.Outcome.Task;

        async Task<T> Recheck(Func<T, Task<T?>> read, T first, Task watched)
        {
            await watched;
            T? later;
            try { later = await read(first); }
            catch (Exception) { later = default; }
            if (later is null) { return first; }
            if (remember is not null) { later = remember(key, later, owner); }
            settled(later);
            return later;
        }
    }

    static async Task<T> Said(Task<T> outcome, Func<T, T> repeated) => repeated(await outcome);

    void Forget()
    {
        var before = time.GetUtcNow() - rememberFor;
        foreach (var (key, entry) in requests.Where(r => r.Value.Settled < before).ToList()) { requests.Remove(key); }
    }
}
