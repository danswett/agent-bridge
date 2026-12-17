using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AgentBridge.App.Core;

// U2 of #6636 (no-restart-update-architecture.md §5 step 2, "Commit", and step 7, "Recovery"): the switch transaction
// record update-txn.json. Written under the package lock before the pointer, first published by a no-overwrite rename
// and afterwards only replaced from the record the writer last read. Its identity and inherited deadline never change;
// phases only move forward (an abort is never overwritten, recovery never returns to pending health), except that a
// failed recovery is retried (#7824): it returns to recovering, its steps kept, under a strictly later recovery deadline.
// No caller yet.
public sealed class UpdateTransaction(string root, TimeProvider? time = null)
{
    public enum Phase { PendingHealth, Aborting, Recovering, FailedRecovery }

    public sealed record Pair(int HostPid, long HostStarted, int LauncherPid, long LauncherStarted);

    // Previous is null for a first switch from the legacy layout (absent pointer, root\current). RecoveryDeadline, when
    // set, replaces the update deadline for recovery's steps: a recovery begun after the update deadline had already
    // passed (sleep, power loss, a reboot) or retried after failing. Interrupted marks a recovery begun that late without
    // evidence that the candidate failed: the switch was cut off, not judged, so the failure is not charged to the release.
    public sealed record Record(string Transaction, long Generation, Phase Phase, string Release,
        SlotPointer.Target Next, SlotPointer.Target? Previous, Pair OldPair, DateTimeOffset UpdateDeadline,
        long? RecoveryGeneration = null, string? Reason = null, int RecoverySteps = 0,
        DateTimeOffset? RecoveryDeadline = null, bool Interrupted = false);

    // The deadline recovery's steps must finish by.
    public static DateTimeOffset Deadline(Record record) => record.RecoveryDeadline ?? record.UpdateDeadline;

    // Recovery's steps, in order (section 5 step 7). The record counts those completed, so after a crash recovery
    // resumes at the next one: stop (no-op if ended), publish (no-op if the pointer has the rollback generation), start
    // (no-op if the recorded pair serves), then account once.
    public enum RecoveryStep { FailedPairStopped = 1, RollbackPublished, PreviousPairStarted, FailureAccounted }

    public static bool Done(Record record, RecoveryStep step) => record.RecoverySteps >= (int)step;

    readonly string root = Path.GetFullPath(root);
    readonly TimeProvider time = time ?? TimeProvider.System;
    string TransactionFile => Path.Combine(root, "update-txn.json");
    static readonly JsonSerializerOptions Json = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        Converters = { new PhaseNames() },
    };

    // First publication: only the writer the durable intent admitted, for that transaction and generation, before the
    // update deadline it inherits, and only where no record exists (a newer or aborted one is never replaced).
    public void Publish(WriterIntent.PackageLock held, WriterIntent.Record intent, Record record)
    {
        Held(held);
        Check(record);
        if (record.Phase != Phase.PendingHealth || record.RecoveryGeneration is not null)
        { throw new InvalidDataException("A transaction is first published pending health."); }
        if (record.Transaction != intent.Transaction || record.Generation != intent.Generation || record.UpdateDeadline != intent.UpdateDeadline)
        { throw new InvalidOperationException("writer-intent-mismatch"); }
        if (time.GetUtcNow() >= record.UpdateDeadline) { throw new InvalidOperationException("update-deadline-passed"); }
        Write(record, replace: false);
    }

    // Moves the record on from exactly the one the writer last read; any other record (newer, changed, cleared) wins.
    public void Advance(WriterIntent.PackageLock held, Record expected, Record next)
    {
        Held(held);
        Check(next);
        if (next with { Phase = expected.Phase, RecoveryGeneration = expected.RecoveryGeneration, Reason = expected.Reason,
                RecoverySteps = expected.RecoverySteps, RecoveryDeadline = expected.RecoveryDeadline, Interrupted = expected.Interrupted } != expected)
        { throw new InvalidDataException("A transaction's identity and deadline never change."); }
        var same = next.RecoveryGeneration == expected.RecoveryGeneration && next.RecoveryDeadline == expected.RecoveryDeadline
            && next.Interrupted == expected.Interrupted;
        var allowed = (expected.Phase, next.Phase) switch
        {
            (Phase.PendingHealth, Phase.Aborting or Phase.Recovering) => next.RecoverySteps == 0,
            (Phase.Recovering, Phase.FailedRecovery) => same && next.RecoverySteps == expected.RecoverySteps,
            // One completed step at a time, never back.
            (Phase.Recovering, Phase.Recovering) => same && next.Reason is null && next.RecoverySteps == expected.RecoverySteps + 1,
            // A retry resumes at the same step and rollback generation, never with less time than the failed pass had.
            (Phase.FailedRecovery, Phase.Recovering) => next.RecoveryGeneration == expected.RecoveryGeneration
                && next.Interrupted == expected.Interrupted && next.RecoverySteps == expected.RecoverySteps
                && next.RecoveryDeadline > Deadline(expected),
            _ => false,
        };
        if (!allowed) { throw new InvalidOperationException($"transaction-phase-refused {expected.Phase}->{next.Phase}"); }
        if (Read() != expected) { throw new InvalidOperationException("transaction-changed"); }
        Write(next, replace: true);
    }

    // After phase-matching health, an acknowledged unpublished abort or completed healthy recovery: removes only the
    // record expected. A failed recovery is kept until a retry completes it. Otherwise why not, and nothing changes.
    public string? Clear(WriterIntent.PackageLock held, Record expected)
    {
        Held(held);
        if (Refusal(expected) is { } refused) { return refused; }
        Record? record;
        try { record = Read(); }
        catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        { return "transaction-unreadable"; }
        if (record is null) { return "no-transaction"; }
        if (record != expected) { return "transaction-changed"; }
        File.Delete(TransactionFile);
        return null;
    }

    // Why a record in this phase may not be cleared, or null.
    public static string? Refusal(Record expected) =>
        expected.Phase == Phase.FailedRecovery ? "transaction-failed-recovery"
        // The journal is recovery's resume point: it stays until every step is done.
        : expected.Phase == Phase.Recovering && !Done(expected, RecoveryStep.FailureAccounted) ? "recovery-incomplete"
        : null;

    public Record? Read()
    {
        SlotPointer.NoLinks(TransactionFile);
        byte[] bytes;
        try
        {
            // Readers take no lock; sharing delete lets the writer still replace or clear the record.
            using var file = new FileStream(TransactionFile, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is <= 0 or > 8192) { throw new InvalidDataException("Invalid transaction record size."); }
            bytes = new byte[file.Length];
            file.ReadExactly(bytes);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        var record = JsonSerializer.Deserialize<Record>(bytes, Json) ?? throw new InvalidDataException("Empty transaction record.");
        Check(record);
        return record;
    }

    void Write(Record record, bool replace)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, Json);
        if (bytes.Length > 8192) { throw new InvalidDataException("Transaction record exceeds its limit."); }
        var staging = Path.Combine(root, ".update-txn-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { file.Write(bytes); file.Flush(flushToDisk: true); }
            SlotPointer.NoLinks(TransactionFile);
            // ReplaceFileW never replaces an absent destination; the first rename never overwrites a winner.
            if (replace) { File.Replace(staging, TransactionFile, null); }
            else { File.Move(staging, TransactionFile, overwrite: false); }
        }
        finally { File.Delete(staging); }
    }

    // Exactly the four names: the stock enum converter would also take numbers and comma-joined names.
    sealed class PhaseNames : JsonConverter<Phase>
    {
        static readonly string[] Names = ["pending-health", "aborting", "recovering", "failed-recovery"];
        public override Phase Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String && Array.IndexOf(Names, reader.GetString()) is >= 0 and var index
                ? (Phase)index : throw new JsonException("Invalid transaction phase.");
        public override void Write(Utf8JsonWriter writer, Phase value, JsonSerializerOptions options) => writer.WriteStringValue(Names[(int)value]);
    }

    void Held(WriterIntent.PackageLock held)
    {
        if (held.Owner != Thread.CurrentThread || !string.Equals(held.Root, root, StringComparison.OrdinalIgnoreCase))
        { throw new InvalidOperationException("package-lock-not-held"); }
    }

    static void Check(Record record)
    {
        if (record.Transaction is null || !Regex.IsMatch(record.Transaction, @"\A[0-9a-f]{32}\z") || record.Generation <= 0
            || !Enum.IsDefined(record.Phase) || record.Next is null || record.Release != record.Next.Slot?.Version
            || record.OldPair is not { HostPid: > 0, HostStarted: > 0, LauncherPid: > 0, LauncherStarted: > 0 }
            || record.UpdateDeadline.Offset != TimeSpan.Zero
            || (record.Phase is Phase.Recovering or Phase.FailedRecovery) != record.RecoveryGeneration is not null
            || record.RecoveryGeneration <= record.Generation
            || (record.Phase == Phase.FailedRecovery) != record.Reason is not null
            || record.Reason is { Length: 0 or > 512 }
            || record.RecoverySteps is < 0 or > (int)RecoveryStep.FailureAccounted
            || (record.Phase is not (Phase.Recovering or Phase.FailedRecovery)
                && (record.RecoverySteps != 0 || record.RecoveryDeadline is not null || record.Interrupted))
            || record.RecoveryDeadline is { } deadline && (deadline.Offset != TimeSpan.Zero || deadline <= record.UpdateDeadline))
        { throw new InvalidDataException("Invalid transaction record."); }
        SlotPointer.CheckReference(record.Next);
        if (record.Previous is not null) { SlotPointer.CheckReference(record.Previous); }
    }
}
