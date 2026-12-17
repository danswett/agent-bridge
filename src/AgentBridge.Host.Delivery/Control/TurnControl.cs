namespace AgentBridge.Host.Delivery.Control;

// The turn a control is aimed at: the runtime incarnation, its turn and the person's input revision
// the sender saw. A control is only valid while all three still hold (#6431, B282-04).
public sealed record TurnFence(string RuntimeEpoch, string TurnId, long OwnerRevision);

public enum ControlOutcomeKind
{
    Cancelled,                 // the runtime compared the fence at the effect and interrupted that turn
    CancelledUnfenced,         // no effect-time fence; runtime events show only the expected turn was hit
    PossiblyAffectedSuccessor, // no effect-time fence; a later turn or owner input was, or may have been, hit
    AlreadyCompleted,          // the expected turn ended first; nothing was cancelled
    Stale,                     // the epoch, owner revision or idle state moved; nothing was cancelled or sent
    Started,                   // a next-turn send began a new turn under an atomic start-if-idle
    StartedUnfenced,           // no atomic start-if-idle; runtime events show a new turn, not a steer
    SteeredSuccessor,          // no atomic start-if-idle; the send landed in the person's successor turn
    Uncertain,                 // the effect may have happened and nothing proves either way; never re-issued
    IdentityConflict,          // the control id was reused for a different request
    Unsupported,               // the runtime cannot guarantee the fence at the effect; nothing was attempted
}

// ExactFence false: no effect-time fence, so this is a best-effort check (re-check before, verify from events after), not a guarantee.
// Scope is what a cancel covers (the turn's model work); RemainingWork was already running and is reported, not undone.
public sealed record ControlOutcome(ControlOutcomeKind Kind, bool ExactFence, string? Scope = null, string? RemainingWork = null, string? AffectedTurnId = null);
public sealed record TurnSnapshot(string RuntimeEpoch, string? ActiveTurnId, long OwnerRevision, IReadOnlySet<string> EndedTurns);

// Our own view of one runtime incarnation, fed by its turn events and by owner submits. A new
// epoch (a restart or resume) starts a new ledger, so controls aimed at the old one go stale.
public sealed class TurnLedger(string runtimeEpoch)
{
    const int Remembered = 64;
    readonly object gate = new();
    readonly Queue<string> order = new();
    readonly HashSet<string> ended = [];
    string? active;
    long revision;

    public long OwnerSubmitted() { lock (gate) { return ++revision; } }
    public void TurnStarted(string turnId) { lock (gate) { active = turnId; } }

    public void TurnEnded(string turnId)
    {
        lock (gate)
        {
            if (active == turnId) { active = null; }
            if (ended.Add(turnId)) { order.Enqueue(turnId); }
            if (order.Count > Remembered) { ended.Remove(order.Dequeue()); }
        }
    }

    public TurnSnapshot Snapshot() { lock (gate) { return new(runtimeEpoch, active, revision, ended.ToHashSet()); } }
}

public enum EffectResult { Applied, FenceMismatch, NothingToDo, Unknown }
// A runtime's report of one effect: the turn interrupted, or the turn an input landed in (JoinedExistingTurn: it steered one).
public sealed record RuntimeEffect(EffectResult Result, string? TurnId = null, string? RemainingWork = null, bool JoinedExistingTurn = false);

// Today's hooks: Copilot's session abort, Claude's interrupt, Codex's turn/interrupt and turn/start. FencesAtEffect
// is true only for a runtime that itself refuses the effect when the fence no longer holds; none does today (#6431).
// It must cover both compare-and-cancel and atomic queue-only intake, not a wrapper's precheck.
public interface ITurnRuntime
{
    bool FencesAtEffect { get; }
    Task<RuntimeEffect> CancelAsync(TurnFence expected, CancellationToken cancellationToken);
    Task<RuntimeEffect> SendNextTurnAsync(string runtimeEpoch, long ownerRevision, string text, CancellationToken cancellationToken);
}

// Typed cancel-turn and next-turn send for one session. Never types Escape or Ctrl+C. Unwired:
// adapters adopt it later. Each control id has at most one effect: it is claimed atomically before
// the runtime call, and a claim without an outcome replays as Uncertain rather than trying again.
public sealed class TurnControl(ITurnRuntime runtime, TurnLedger ledger, IControlJournal journal)
{
    public bool ExactFenceSupported => runtime.FencesAtEffect;

    public Task<ControlOutcome> CancelTurnAsync(Guid controlId, TurnFence expected, CancellationToken cancellationToken = default) =>
        RunAsync(new(controlId, ControlVerb.CancelTurn, expected.RuntimeEpoch, expected.TurnId, expected.OwnerRevision, null),
            snapshot => CancelBlocked(expected, snapshot),
            () => runtime.CancelAsync(expected, cancellationToken),
            (effect, after) => CancelSettled(expected, effect, after));

    public Task<ControlOutcome> SendNextTurnAsync(Guid controlId, string runtimeEpoch, long ownerRevision, string text, CancellationToken cancellationToken = default) =>
        RunAsync(new(controlId, ControlVerb.NextTurnSend, runtimeEpoch, null, ownerRevision, InjectionResult.Fingerprint(text)),
            snapshot => snapshot.RuntimeEpoch != runtimeEpoch || snapshot.OwnerRevision != ownerRevision || snapshot.ActiveTurnId is not null ? ControlOutcomeKind.Stale : null,
            () => runtime.SendNextTurnAsync(runtimeEpoch, ownerRevision, text, cancellationToken),
            (effect, _) => SendSettled(effect));

    async Task<ControlOutcome> RunAsync(ControlRequest request, Func<TurnSnapshot, ControlOutcomeKind?> blocked, Func<Task<RuntimeEffect>> effect, Func<RuntimeEffect, TurnSnapshot, ControlOutcome> settle)
    {
        if (!journal.TryClaim(request))
        {
            // Another caller, here or in another process, owns this id: replay what it recorded.
            ControlRecord? prior;
            try { prior = journal.Find(request.ControlId); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return Labelled(ControlOutcomeKind.Uncertain); }
            return prior?.Request is { } recorded && recorded != request ? Labelled(ControlOutcomeKind.IdentityConflict) : prior?.Outcome ?? Labelled(ControlOutcomeKind.Uncertain);
        }
        // A precheck cannot protect the person's successor turn from an unfenced runtime call.
        if (blocked(ledger.Snapshot()) is { } refused) { return Settle(request, Labelled(refused)); }
        if (!runtime.FencesAtEffect) { return Settle(request, Labelled(ControlOutcomeKind.Unsupported)); }
        RuntimeEffect result;
        try { result = await effect(); }
        catch (Exception e) when (e is not OutOfMemoryException) { result = new(EffectResult.Unknown); }
        return Settle(request, settle(result, ledger.Snapshot()));
    }

    ControlOutcome Labelled(ControlOutcomeKind kind) => new(kind, runtime.FencesAtEffect);
    static ControlOutcomeKind? CancelBlocked(TurnFence expected, TurnSnapshot snapshot) =>
        snapshot.RuntimeEpoch != expected.RuntimeEpoch ? ControlOutcomeKind.Stale
        : snapshot.EndedTurns.Contains(expected.TurnId) ? ControlOutcomeKind.AlreadyCompleted
        : snapshot.OwnerRevision != expected.OwnerRevision || snapshot.ActiveTurnId != expected.TurnId ? ControlOutcomeKind.Stale
        : null;

    ControlOutcome CancelSettled(TurnFence expected, RuntimeEffect effect, TurnSnapshot after) => effect.Result switch
    {
        EffectResult.Applied when runtime.FencesAtEffect => new(ControlOutcomeKind.Cancelled, true, "turn", effect.RemainingWork, effect.TurnId ?? expected.TurnId),
        // Only our own events can tell which turn an unfenced interrupt hit; anything other
        // than exactly the expected turn with no owner input since is reported as a possible hit.
        EffectResult.Applied => new(effect.TurnId == expected.TurnId && after.OwnerRevision == expected.OwnerRevision
            ? ControlOutcomeKind.CancelledUnfenced : ControlOutcomeKind.PossiblyAffectedSuccessor, false, "turn", effect.RemainingWork, effect.TurnId),
        EffectResult.FenceMismatch or EffectResult.NothingToDo when after.EndedTurns.Contains(expected.TurnId) => Labelled(ControlOutcomeKind.AlreadyCompleted),
        EffectResult.FenceMismatch => Labelled(ControlOutcomeKind.Stale),
        _ => Labelled(ControlOutcomeKind.Uncertain),
    };

    ControlOutcome SendSettled(RuntimeEffect effect) => effect.Result switch
    {
        EffectResult.Applied when effect.JoinedExistingTurn => new(ControlOutcomeKind.SteeredSuccessor, runtime.FencesAtEffect, AffectedTurnId: effect.TurnId),
        EffectResult.Applied => new(runtime.FencesAtEffect ? ControlOutcomeKind.Started : ControlOutcomeKind.StartedUnfenced, runtime.FencesAtEffect, AffectedTurnId: effect.TurnId),
        EffectResult.FenceMismatch => Labelled(ControlOutcomeKind.Stale),
        _ => Labelled(ControlOutcomeKind.Uncertain),
    };

    // An observed effect is not a durable result until Save succeeds. Keep its scope, but do not
    // acknowledge settlement on a failed write; the claim still prevents any replayed effect.
    ControlOutcome Settle(ControlRequest request, ControlOutcome outcome)
    {
        try { journal.Save(new(request, outcome)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return outcome with { Kind = ControlOutcomeKind.Uncertain }; }
        return outcome;
    }
}