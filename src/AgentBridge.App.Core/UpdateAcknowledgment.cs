using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.App.Core;

// U4 N4a of #6367 (no-restart-update-architecture.md section 5 step 2, "the root alias must acknowledge independent
// transaction observation before publication"): the root observer's acknowledgment of a published transaction record,
// bound to that record (transaction and generation) and to the observer's own pid and start, so the committer's
// UpdateCommitter.Commit can name the instance it rechecks right before the pointer moves. It travels in its own file
// (update-ack.json), written whole (a rename) and never under the package lock the committer holds meanwhile. A damaged,
// foreign or partial one acknowledges nothing. No caller yet.
public sealed class UpdateAcknowledgment(string root, TimeProvider? time = null)
{
    public const string FileName = "update-ack.json";
    public sealed record Ack(string Transaction, long Generation, int ObserverPid, long ObserverStarted);

    readonly string root = Path.GetFullPath(root);
    readonly TimeProvider time = time ?? TimeProvider.System;
    string AckFile => Path.Combine(root, FileName);
    static readonly JsonSerializerOptions Json = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false };

    // The observer says it observes this record.
    public void Acknowledge(UpdateTransaction.Record record, UpdateObserver.Identity observer)
    {
        var staging = AckFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(JsonSerializer.SerializeToUtf8Bytes(new Ack(record.Transaction, record.Generation, observer.Pid, observer.Started), Json));
                file.Flush(flushToDisk: true);
            }
            File.Move(staging, AckFile, overwrite: true);
        }
        finally { File.Delete(staging); }
    }

    // Whether this record is acknowledged already, by this observer when one is named (a replacement observer says it
    // again, so the committer rechecks the one that runs).
    public bool Acknowledged(UpdateTransaction.Record record, UpdateObserver.Identity? by = null) => Read() is { } ack
        && ack.Transaction == record.Transaction && ack.Generation == record.Generation
        && (by is null || (ack.ObserverPid == by.Pid && ack.ObserverStarted == by.Started));

    // The committer's side: the observer that acknowledged exactly this record, waited for until `until`; null when none did.
    public async Task<UpdateObserver.Identity?> WaitAsync(UpdateTransaction.Record record, DateTimeOffset until, TimeSpan poll, CancellationToken ct = default)
    {
        while (true)
        {
            if (Read() is { } ack && ack.Transaction == record.Transaction && ack.Generation == record.Generation) { return new(ack.ObserverPid, ack.ObserverStarted); }
            var left = until - time.GetUtcNow();
            if (left <= TimeSpan.Zero) { return null; }
            // Never back on the caller's context: the committer waits on this synchronously, inside its lock.
            await Task.Delay(left < poll ? left : poll, time, ct).ConfigureAwait(false);
        }
    }

    Ack? Read()
    {
        try
        {
            if (!File.Exists(AckFile)) { return null; }
            // Read so as to stand in the way of the observer's replacement as little as the platform allows; where the
            // rename still meets an open read, the observer writes it again on its next look.
            byte[] bytes;
            using (var file = new FileStream(AckFile, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (file.Length is <= 0 or > 4096) { return null; }
                bytes = new byte[file.Length];
                file.ReadExactly(bytes);
            }
            return JsonSerializer.Deserialize<Ack>(bytes, Json) is { Transaction.Length: > 0, Generation: > 0, ObserverPid: > 0, ObserverStarted: > 0 } ack ? ack : null;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }
}
