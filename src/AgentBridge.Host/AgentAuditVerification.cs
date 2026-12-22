using System.Security.Cryptography;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// Full verification stays out of every action (Eng audit-cost slice B). The full verify (each stream from its first byte, with
// the device key's coverage and rotation checks, its head and markers) runs when the host starts, every VerifyEvery and after
// a retention, compaction or rotation, on a pool thread and a snapshot, so it holds no lock while it parses. Its verdict is
// kept per stream and key. An action needs that verdict Intact and then runs the same full verify from the key-bound memo:
// each day's proven prefix is hashed again and only the bytes after it are parsed and checked with the key, so the answer is
// exactly a cold full verify's and a changed earlier byte is always seen. With no verdict yet an action runs the full verify
// itself, once; a failed verdict refuses every action until a later full verify passes.
public sealed partial class AgentAuditLog
{
    internal static readonly TimeSpan VerifyEvery = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan VerifyRetry = TimeSpan.FromMinutes(1);
    readonly Dictionary<(bool Launch, string Key), (bool Intact, bool LegacyPrefix)> verdicts = [];
    ITimer? verifier;
    int verifyRequests;

    static string KeyId(P256KeyPair? key) => key is null ? "none" : Convert.ToHexStringLower(SHA256.HashData(key.Public));

    // Host start: a full verify now, on the pool, then every VerifyEvery until stop.
    internal void StartVerification(CancellationToken stop, TimeProvider? clock = null)
    {
        // Published before it is armed, so a first run that fails always finds the timer to schedule its retry on.
        var timer = (clock ?? time).CreateTimer(_ => VerifyInBackground(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Volatile.Write(ref verifier, timer);
        stop.Register(() => { Volatile.Write(ref verifier, null); timer.Dispose(); });
        try { timer.Change(TimeSpan.Zero, VerifyEvery); }
        catch (ObjectDisposedException) { }
    }

    // One run at a time; a request during a run makes one more run after it. Nothing escapes a pool callback.
    internal void VerifyInBackground()
    {
        if (Interlocked.Increment(ref verifyRequests) != 1) { return; }
        try
        {
            do
            {
                Volatile.Write(ref verifyRequests, 1);
                var intact = false;
                try { intact = Streams.Select(launch => VerifyFull(launch)).ToArray().All(v => v is { Intact: true }); }
                catch (Exception e) { log($"agent audit full verification failed to run: {e.GetType().Name}"); }
                try { Volatile.Read(ref verifier)?.Change(intact ? VerifyEvery : VerifyRetry, VerifyEvery); }
                catch (ObjectDisposedException) { }
            }
            while (Interlocked.Decrement(ref verifyRequests) != 0);
        }
        catch (Exception e) { Volatile.Write(ref verifyRequests, 0); log($"agent audit full verification stopped: {e.GetType().Name}"); }
    }

    // Under the writer's gate and lock: the run waits on the pool for the lock this writer still holds.
    void Rewritten()
    {
        if (Volatile.Read(ref verifier) is not null) { ThreadPool.QueueUserWorkItem(_ => VerifyInBackground()); }
    }

    // Null when no snapshot could be taken: the verdict stands and the next run tries again.
    internal (bool Intact, bool LegacyPrefix)? VerifyFull(bool launch, P256KeyPair? key = null)
    {
        key ??= DeviceKey;
        try
        {
            long since;
            lock (verdicts) { since = failures.GetValueOrDefault((launch, KeyId(key))); }
            using var snapshot = Snapshot(AuditFolder());
            var verdict = Within(snapshot, () => VerifyProfile(profile, launch, log, key: key));
            BeforeFullRecord?.Invoke();
            return Record(launch, key, verdict, since: since);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { log($"agent audit full verification could not read the audit: {e.GetType().Name}"); return null; }
    }

    // What an action requires in place of a full verify. A caller's snapshot is verified as it is, so its rows and this
    // verdict are one state.
    internal (bool Intact, bool LegacyPrefix) VerifyForAction(bool launch, P256KeyPair? key = null, AuditSnapshot? snapshot = null)
    {
        key ??= DeviceKey;
        try
        {
            // As a read-only verify: an action's caller has already set the folder up, and a reader never changes it.
            using var owned = snapshot is null ? Snapshot(Path.Combine(profile, FolderName)) : null;
            var seen = snapshot ?? owned!;
            bool known;
            (bool Intact, bool LegacyPrefix) verdict;
            lock (verdicts) { known = verdicts.TryGetValue((launch, KeyId(key)), out verdict); }
            if (!known) { return Checked(Within(seen, () => VerifyProfile(profile, launch, log, key: key))); }
            return verdict.Intact ? Checked(Within(seen, () => VerifyProfile(profile, launch, log, key: key, memo: true))) : verdict;
            // A full verify may have failed while this one ran on its own snapshot: an action's pass never clears that failure.
            (bool Intact, bool LegacyPrefix) Checked((bool Intact, bool LegacyPrefix) seenVerdict)
            { BeforeActionRecord?.Invoke(); return Record(launch, key, seenVerdict, clears: false); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { log($"agent audit chain could not be verified: {e.GetType().Name}"); return (false, false); }
    }

    internal bool ActionVerified() => VerifyForAction(false).Intact && VerifyForAction(true).Intact;

    internal (bool Intact, bool LegacyPrefix)? Verdict(bool launch, P256KeyPair? key = null)
    {
        lock (verdicts) { return verdicts.TryGetValue((launch, KeyId(key ?? DeviceKey)), out var verdict) ? verdict : null; }
    }

    // Test seam: runs after an action's own verify and before it records, where a full verify can land between them.
    internal Action? BeforeActionRecord;
    // Test seam: runs after a full verify's own snapshot check and before it records.
    internal Action? BeforeFullRecord;

    // Only a full verify clears a failure; an action's check can latch one but never lift it. A full verify clears only a
    // failure recorded before its snapshot was taken: a newer one was seen on a newer state.
    readonly Dictionary<(bool, string), long> failures = new();

    (bool Intact, bool LegacyPrefix) Record(bool launch, P256KeyPair? key, (bool Intact, bool LegacyPrefix) verdict, bool clears = true, long? since = null)
    {
        bool? before;
        lock (verdicts)
        {
            before = verdicts.TryGetValue((launch, KeyId(key)), out var held) ? held.Intact : null;
            if (verdict.Intact && before == false && (!clears || since is { } g && failures.GetValueOrDefault((launch, KeyId(key))) != g)) { return held; }
            if (!verdict.Intact) { failures[(launch, KeyId(key))] = failures.GetValueOrDefault((launch, KeyId(key))) + 1; }
            verdicts[(launch, KeyId(key))] = verdict;
        }
        var stream = launch ? "launch" : "agent";
        if (!verdict.Intact && before != false) { log($"agent audit full verification failed for the {stream} stream; audited actions refuse until it passes"); }
        if (verdict.Intact && before == false) { log($"agent audit full verification passes again for the {stream} stream"); }
        return verdict;
    }

    static AuditSnapshot Snapshot(string folder)
    {
        // A folder no writer has locked yet has no lock file to share: take the writer's, as briefly.
        return AuditSnapshot.Capture(folder, shared: File.Exists(folder + ".lock"));
    }
}
