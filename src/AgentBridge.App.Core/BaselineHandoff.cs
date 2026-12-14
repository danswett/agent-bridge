using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AgentBridge.App.Core;

// U2 of #6636 (no-restart-update-architecture.md section 5 step 1, "Serialize before admission" and "Abort handoff"):
// baseline-handoff.json. Under the package lock the matching live helper persists it with the writer intent's SAME
// transaction, generation and deadlines and the old pointer and pair identities, before fencing effects or quiescing
// writes. It only moves forward: a failed acknowledgment or no publication makes it aborting, which is never
// overwritten and needs the old pointer unchanged. It is cleared only as the record expected, once the transaction
// record for it has taken over or, when aborting, after the old host acknowledged restoration. No caller yet.
public sealed class BaselineHandoff(string root, TimeProvider? time = null)
{
    public enum Phase { Handoff, Aborting }

    public sealed record Record(string Transaction, long Generation, Phase Phase, int HelperPid, long HelperStarted,
        DateTimeOffset UpdateDeadline, DateTimeOffset WriterDeadline, long? OldPointerGeneration, UpdateTransaction.Pair OldPair);

    readonly string root = Path.GetFullPath(root);
    readonly TimeProvider time = time ?? TimeProvider.System;
    string HandoffFile => Path.Combine(root, "baseline-handoff.json");
    static readonly JsonSerializerOptions Json = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true, Converters = { new PhaseNames() },
    };

    // Only the helper the intent names, before its writer deadline, where no handoff or transaction exists yet.
    public Record Persist(WriterIntent.PackageLock held, WriterIntent.Record intent, int helperPid, long helperStarted,
        UpdateTransaction.Pair oldPair)
    {
        Held(held);
        if (helperPid != intent.Pid || helperStarted != intent.Started) { throw new InvalidOperationException("writer-intent-mismatch"); }
        if (new WriterIntent(root, time).Read() != intent) { throw new InvalidOperationException("writer-intent-changed"); }
        if (time.GetUtcNow() >= intent.WriterDeadline) { throw new InvalidOperationException("writer-deadline-passed"); }
        if (Read() is not null) { throw new InvalidOperationException("handoff-exists"); }
        if (new UpdateTransaction(root, time).Read() is not null) { throw new InvalidOperationException("transaction-pending"); }
        var record = new Record(intent.Transaction, intent.Generation, Phase.Handoff, helperPid, helperStarted,
            intent.UpdateDeadline, intent.WriterDeadline, new SlotPointer(root).Generation(), oldPair);
        Check(record);
        Write(record, replace: false);
        return record;
    }

    // Abort intent, from exactly the record expected and only while the old pointer still stands (a published switch
    // is recovery, not abort). Never overwrites an abort.
    public Record Abort(WriterIntent.PackageLock held, Record expected)
    {
        Held(held);
        if (expected.Phase != Phase.Handoff) { throw new InvalidOperationException("handoff-already-aborting"); }
        if (Read() != expected) { throw new InvalidOperationException("handoff-changed"); }
        if (new SlotPointer(root).Generation() != expected.OldPointerGeneration) { throw new InvalidOperationException("pointer-changed"); }
        var aborting = expected with { Phase = Phase.Aborting };
        Write(aborting, replace: true);
        return aborting;
    }

    // A handoff goes once its transaction record (same transaction and generation) has taken over; an aborting one
    // only after the old host acknowledged restoring writes and safe effects for it. Otherwise why not.
    public string? Clear(WriterIntent.PackageLock held, Record expected, bool abortAcknowledged = false)
    {
        Held(held);
        Record? record;
        try { record = Read(); }
        catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        { return "handoff-unreadable"; }
        if (record is null) { return "no-handoff"; }
        if (record != expected) { return "handoff-changed"; }
        if (record.Phase == Phase.Aborting)
        {
            if (!abortAcknowledged) { return "abort-not-acknowledged"; }
            // A pointer that moved since is recovery's custody, not a finished abort.
            try { if (new SlotPointer(root).Generation() != record.OldPointerGeneration) { return "pointer-changed"; } }
            catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
            { return "pointer-unreadable"; }
        }
        else
        {
            UpdateTransaction.Record? transaction;
            try { transaction = new UpdateTransaction(root, time).Read(); }
            catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
            { return "transaction-unreadable"; }
            if (transaction is null || transaction.Transaction != record.Transaction || transaction.Generation != record.Generation
                || transaction.OldPair != record.OldPair || transaction.UpdateDeadline != record.UpdateDeadline)
            { return "no-takeover"; }
        }
        File.Delete(HandoffFile);
        return null;
    }

    // A committed switch's handoff left behind (its clearing failed at the commit, U5): no transaction record, and the pointer
    // published at its own generation, which only that switch's commit leaves (recovery publishes another generation, an
    // abort none). It goes then; anything else (an abort, a pointer elsewhere, a record standing) is not this. Null when it
    // went; otherwise why not.
    public string? ClearCommitted(WriterIntent.PackageLock held)
    {
        Held(held);
        Record? record;
        long? pointer;
        try
        {
            record = Read();
            if (record is null) { return "no-handoff"; }
            if (new UpdateTransaction(root, time).Read() is not null) { return "transaction-pending"; }
            pointer = new SlotPointer(root).Generation();
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        { return "unreadable"; }
        if (record.Phase != Phase.Handoff || pointer != record.Generation) { return "not-committed"; }
        // Still held open by something: tried again on a later look.
        try { File.Delete(HandoffFile); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "handoff-held"; }
        return null;
    }

    public Record? Read()
    {
        SlotPointer.NoLinks(HandoffFile);
        byte[] bytes;
        try
        {
            using var file = new FileStream(HandoffFile, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is <= 0 or > 4096) { throw new InvalidDataException("Invalid baseline handoff size."); }
            bytes = new byte[file.Length];
            file.ReadExactly(bytes);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        var record = JsonSerializer.Deserialize<Record>(bytes, Json) ?? throw new InvalidDataException("Empty baseline handoff.");
        Check(record);
        return record;
    }

    void Write(Record record, bool replace)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, Json);
        var staging = Path.Combine(root, ".baseline-handoff-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { file.Write(bytes); file.Flush(flushToDisk: true); }
            SlotPointer.NoLinks(HandoffFile);
            if (replace) { File.Replace(staging, HandoffFile, null); }
            else { File.Move(staging, HandoffFile, overwrite: false); }
        }
        finally { File.Delete(staging); }
    }

    void Held(WriterIntent.PackageLock held)
    {
        if (held.Owner != Thread.CurrentThread || !string.Equals(held.Root, root, StringComparison.OrdinalIgnoreCase))
        { throw new InvalidOperationException("package-lock-not-held"); }
    }

    static void Check(Record record)
    {
        if (record.Transaction is null || !Regex.IsMatch(record.Transaction, @"\A[0-9a-f]{32}\z") || record.Generation <= 0
            || record.HelperPid <= 0 || record.HelperStarted <= 0
            || record.UpdateDeadline.Offset != TimeSpan.Zero || record.WriterDeadline.Offset != TimeSpan.Zero
            || record.WriterDeadline > record.UpdateDeadline || record.OldPointerGeneration <= 0
            || record.OldPointerGeneration >= record.Generation
            || record.OldPair is not { HostPid: > 0, HostStarted: > 0, LauncherPid: > 0, LauncherStarted: > 0 })
        { throw new InvalidDataException("Invalid baseline handoff."); }
    }

    sealed class PhaseNames : JsonConverter<Phase>
    {
        static readonly string[] Names = ["handoff", "aborting"];
        public override Phase Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String && Array.IndexOf(Names, reader.GetString()) is >= 0 and var index
                ? (Phase)index : throw new JsonException("Invalid baseline handoff phase.");
        public override void Write(Utf8JsonWriter writer, Phase value, JsonSerializerOptions options) => writer.WriteStringValue(Names[(int)value]);
    }
}
