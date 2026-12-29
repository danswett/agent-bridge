using static AgentBridge.Inbox.Contract.ReceiptState;

namespace AgentBridge.Inbox.Contract;

public enum ReceiptState
{
    Queued, ProviderAdmitted, RuntimeIngested, Applied, Processed, AnswerResolved, CancelRequested, Cancelled, AlreadyCompleted,
    CancelUnknown, Expired, Superseded, RejectedStale, Withdrawn, TargetEnded, IdentityConflict, Skipped,
}

// §3. Reconciling overlays the last proven state; only evidence (a forward move) clears it, never a no-effect terminal.
public sealed record Receipt(ReceiptState State, bool Reconciling = false, string? Reason = null)
{
    static readonly Dictionary<ReceiptState, ReceiptState[]> Next = new()
    {
        [Queued] = [ProviderAdmitted, RuntimeIngested, Applied, Processed, AnswerResolved, Expired, Superseded, RejectedStale, Withdrawn, TargetEnded],
        [ProviderAdmitted] = [RuntimeIngested, Applied, Processed, AnswerResolved, TargetEnded],
        [RuntimeIngested] = [Applied, Processed, AnswerResolved, TargetEnded],
        [Applied] = [Processed, TargetEnded],
        [CancelRequested] = [Cancelled, AlreadyCompleted, CancelUnknown, RejectedStale, TargetEnded],
        [CancelUnknown] = [Cancelled, AlreadyCompleted],
    };
    static readonly ReceiptState[] NoEffect = [Expired, Superseded, RejectedStale, Withdrawn, TargetEnded];
    // Steered mail stays provider-admitted, as the runtime never shows it ingested; once its turn has ended it is final (inbox-contract §3).
    public const string SteerSettled = "steer-settled";
    // #10374 (Eng R8): a steer whose turn did not run on to its own end (cancelled, an error, an aborted idle) or had already ended when it was
    // taken. Nothing shows the model read it, so it is final but not delivered: the sender's reply says stale, and it sends again.
    public const string SteerUnconfirmed = "steer-unconfirmed";
    // A turn its own idle settled without the prompt response (#8442): runtime-ingested, never claimed processed, and final.
    public const string IdleSettled = "idle-settled";
    // #10374: a turn that ended any other way without proof its input was processed (a cancelled turn, or a failed one before or after its
    // input was ingested): provider-admitted or runtime-ingested, and final. Before, its receipt stayed live for good, and an update's hold
    // counted the session in a turn.
    public const string TurnSettled = "turn-settled";
    // #10374: a prompt a keeper's runtime admitted before that runtime ended (a keeper restart or an update): its turn ended with it.
    // Only a later runtime that provably never admitted the prompt reports this, so a live turn is never settled by it. Final as well.
    public const string RuntimeGone = "runtime-gone";
    public bool IsTerminal => !Next.ContainsKey(State) || this is { State: ProviderAdmitted, Reconciling: false, Reason: SteerSettled or SteerUnconfirmed or TurnSettled or RuntimeGone }
        or { State: RuntimeIngested, Reconciling: false, Reason: IdleSettled or TurnSettled or RuntimeGone };
    public Receipt Move(ReceiptState to, string? reason = null) =>
        Next.TryGetValue(State, out var allowed) && allowed.Contains(to) && !(Reconciling && NoEffect.Contains(to))
            ? new(to, false, reason) : throw new InvalidOperationException($"illegal receipt transition {State} -> {to}");
    public Receipt Uncertain(string reason) => IsTerminal ? throw new InvalidOperationException($"terminal {State} cannot become uncertain")
        : State == CancelRequested ? new(CancelUnknown, true, reason) : this with { Reconciling = true, Reason = reason };
}
