using AgentBridge.Inbox.Contract;

namespace AgentBridge.Inbox.Store;

public enum KeeperState { Submitting, Admitted, NotSubmitted }

// One row per operation, updated in place: Result is null while submitting, and a not-submitted result is a proven no-effect one.
// Written (#8397, the `hold` column) is this attempt's word on its prompt's bytes: false while the prompt is claimed and held with none
// written (`hold` = the attempt), true once its write was marked (`hold` = minus the attempt), and null when the keeper that began the
// attempt never said (`hold` NULL or another attempt's: an older keeper, an adapter that does not report its write, an answer or a cancel).
public sealed record KeeperSubmission(long Attempt, KeeperState State, AdapterResult? Result, bool? Written = null);

// f1 keeper journal rows (§7.4, `keeper_submissions`). One row per operation, so a retry never grows the store; its bytes are in MetaPerOp.
public sealed partial class InboxStore
{
    public KeeperSubmission? Submission(Guid operationId) => Rows("SELECT attempt, state, outcome, native, reason, hold FROM keeper_submissions WHERE op = $0",
        r => new KeeperSubmission(r.GetInt64(0), (KeeperState)r.GetInt32(1), r.IsDBNull(2) ? null : new AdapterResult((Contract.Outcome)r.GetInt32(2),
            r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), (KeeperState)r.GetInt32(1) == KeeperState.NotSubmitted),
            r.IsDBNull(5) ? null : r.GetInt64(5) == r.GetInt64(0) ? false : r.GetInt64(5) == -r.GetInt64(0) ? true : null), operationId)
        .SingleOrDefault();

    // Commits `submitting` before a runtime call: the first attempt, or the next one after a proven not-submitted attempt (compare-and-set).
    // Only while the operation's receipt is still the dispatcher's live claim, in the same transaction, so a late call never lands after the
    // claim was marked, reconciled to no effect, or settled. held (#8397): the attempt's adapter writes nothing before MarkWritten, so the
    // row starts as held with nothing written; otherwise `hold` is NULL, as an older keeper leaves it. The mark names its attempt because an
    // older keeper's retry of the row does not touch the column: a mark left by an earlier attempt then says nothing about the new one.
    public string? BeginSubmit(Guid operationId, long attempt, string claim, bool held = false) => Progress(() =>
    {
        using var t = Begin();
        if (Scalar<long>("SELECT count(*) FROM receipts WHERE op = $0 AND reconciling = 1 AND reason = $1", operationId, claim) == 0) { return "not-claimed"; }
        var changed = attempt == 1 ? Exec("INSERT INTO keeper_submissions(op, attempt, state, hold) VALUES($0, 1, 0, $1) ON CONFLICT DO NOTHING", operationId, held ? 1 : null)
            : Exec("UPDATE keeper_submissions SET attempt = $1, state = 0, outcome = NULL, native = NULL, reason = NULL, hold = $2 WHERE op = $0 AND attempt = $1 - 1 AND state = 2",
                operationId, attempt, held ? attempt : null);
        if (changed != 1) { return "stale-submission"; }
        Commit();
        return (string?)null;
    });

    // #8397: the written mark, committed before the first byte of a held attempt's prompt goes to the runtime (WAL with synchronous=FULL:
    // the commit is flushed to disk before this returns). Null only when this attempt was still submitting and held; the caller writes
    // nothing otherwise, so a prompt is never written without its mark. A crash after the mark and before the write reads as written.
    public string? MarkWritten(Guid operationId, long attempt) => Held(operationId, attempt, "hold = -$1");

    // #8397: a successor's proof for an attempt its dead keeper still held: no byte left, so it is not-submitted and may be attempted again.
    // The same compare-and-set as the mark, so one row is never both marked written and released as unsent.
    public string? Unsent(Guid operationId, long attempt, string reason) =>
        Held(operationId, attempt, "state = 2, outcome = $2, reason = $3, hold = NULL", (int)Contract.Outcome.Refused, reason);

    string? Held(Guid operationId, long attempt, string set, params object?[] values) => Progress(() =>
    {
        using var t = Begin();
        if (Exec($"UPDATE keeper_submissions SET {set} WHERE op = $0 AND attempt = $1 AND state = 0 AND hold = $1", [operationId, attempt, .. values]) != 1) { return "stale-submission"; }
        Commit();
        return (string?)null;
    });

    // How many times this operation was put back for a held, unwritten attempt: its receipt's history keeps each one's reason.
    public long Resends(Guid operationId, string reason) =>
        Rows("SELECT count(*) FROM receipt_history WHERE op = $0 AND substr(reason, 1, length($1)) = $1", r => r.GetInt64(0), operationId, reason).Single();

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
            if (Exec("UPDATE keeper_submissions SET state = $2, outcome = $3, native = $4, reason = $5 WHERE op = $0 AND attempt = $1 AND state = 0",
                operationId, attempt, (int)state.Value, (int)result.Outcome, result.NativeId, result.Reason) != 1) { return "stale-submission"; }
            Commit();
            return (string?)null;
        });
    }
}
