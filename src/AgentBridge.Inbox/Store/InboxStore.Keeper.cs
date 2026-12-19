using AgentBridge.Inbox.Contract;

namespace AgentBridge.Inbox.Store;

// Held (#7792): a send journaled but still parked in the runtime, no byte of it written. Stored as 3, so a row from before it reads as it was.
public enum KeeperState { Submitting, Admitted, NotSubmitted, Held }

// One row per operation, updated in place: Result is null while submitting, and a not-submitted result is a proven no-effect one.
public sealed record KeeperSubmission(long Attempt, KeeperState State, AdapterResult? Result);

// f1 keeper journal rows (§7.4, `keeper_submissions`). One row per operation, so a retry never grows the store; its bytes are in MetaPerOp.
public sealed partial class InboxStore
{
    public KeeperSubmission? Submission(Guid operationId) => Rows("SELECT attempt, state, outcome, native, reason FROM keeper_submissions WHERE op = $0",
        r => new KeeperSubmission(r.GetInt64(0), (KeeperState)r.GetInt32(1), r.IsDBNull(2) ? null : new AdapterResult((Contract.Outcome)r.GetInt32(2),
            r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), (KeeperState)r.GetInt32(1) == KeeperState.NotSubmitted)), operationId)
        .SingleOrDefault();

    // Commits `submitting` before a runtime call: the first attempt, or the next one after a proven not-submitted attempt (compare-and-set).
    // Only while the operation's receipt is still the dispatcher's live claim, in the same transaction, so a late call never lands after the
    // claim was marked, reconciled to no effect, or settled. A held send commits `held` instead, until its runtime signals the write.
    public string? BeginSubmit(Guid operationId, long attempt, string claim, bool held = false) => Progress(() =>
    {
        using var t = Begin();
        if (Scalar<long>("SELECT count(*) FROM receipts WHERE op = $0 AND reconciling = 1 AND reason = $1", operationId, claim) == 0) { return "not-claimed"; }
        var state = (int)(held ? KeeperState.Held : KeeperState.Submitting);
        var changed = attempt == 1 ? Exec("INSERT INTO keeper_submissions(op, attempt, state) VALUES($0, 1, $1) ON CONFLICT DO NOTHING", operationId, state)
            : Exec("UPDATE keeper_submissions SET attempt = $1, state = $2, outcome = NULL, native = NULL, reason = NULL WHERE op = $0 AND attempt = $1 - 1 AND state = 2",
                operationId, attempt, state);
        if (changed != 1) { return "stale-submission"; }
        Commit();
        return (string?)null;
    });

    // Records the attempt's result: proven no-effect refusals as not-submitted, a provider admission (a prompt's, or an answer's written
    // response) as admitted. Anything else (unknown, an unqualified refusal, a later cut's control outcome) proves neither and is never recorded,
    // so the row stays submitting.
    public string? EndSubmit(Guid operationId, long attempt, AdapterResult result)
    {
        KeeperState? state = result is { ProvenNoEffect: true, Outcome: Contract.Outcome.Refused or Contract.Outcome.Stale or Contract.Outcome.Unsupported }
            ? KeeperState.NotSubmitted : result.Outcome is Contract.Outcome.Admitted or Contract.Outcome.Answered ? KeeperState.Admitted : null;
        if (state is null) { return "outcome-uncertain"; }
        if (!Fits(result.NativeId, MaxReasonBytes) || !Fits(result.Reason, MaxReasonBytes)) { return "field-too-long"; }
        return Progress(() =>
        {
            using var t = Begin();
            if (Exec("UPDATE keeper_submissions SET state = $2, outcome = $3, native = $4, reason = $5 WHERE op = $0 AND attempt = $1 AND state IN (0, 3)",
                operationId, attempt, (int)state.Value, (int)result.Outcome, result.NativeId, result.Reason) != 1) { return "stale-submission"; }
            Commit();
            return (string?)null;
        });
    }

    // #7792: a held attempt moves to `submitting` (compare-and-set, one transaction) strictly before its first byte is written, and only while
    // the dispatcher's claim stands. False: it must not be written.
    public bool StartWrite(Guid operationId, long attempt, string claim) => Progress(() =>
    {
        using var t = Begin();
        if (Scalar<long>("SELECT count(*) FROM receipts WHERE op = $0 AND reconciling = 1 AND reason = $1", operationId, claim) == 0
            || Exec("UPDATE keeper_submissions SET state = 0 WHERE op = $0 AND attempt = $1 AND state = 3", operationId, attempt) != 1) { return false; }
        Commit();
        return true;
    });
}
