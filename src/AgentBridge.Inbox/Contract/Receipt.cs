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
    // A turn its own idle settled without the prompt response (#8442): runtime-ingested, never claimed processed, and final.
    public const string IdleSettled = "idle-settled";
    public bool IsTerminal => !Next.ContainsKey(State) || this is { State: ProviderAdmitted, Reconciling: false, Reason: SteerSettled }
        or { State: RuntimeIngested, Reconciling: false, Reason: IdleSettled };
    public Receipt Move(ReceiptState to, string? reason = null) =>
        Next.TryGetValue(State, out var allowed) && allowed.Contains(to) && !(Reconciling && NoEffect.Contains(to))
            ? new(to, false, reason) : throw new InvalidOperationException($"illegal receipt transition {State} -> {to}");
    public Receipt Uncertain(string reason) => IsTerminal ? throw new InvalidOperationException($"terminal {State} cannot become uncertain")
        : State == CancelRequested ? new(CancelUnknown, true, reason) : this with { Reconciling = true, Reason = reason };
}
