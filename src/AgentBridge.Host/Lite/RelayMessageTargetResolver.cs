using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Staging;

namespace AgentBridge.Host.Lite;

// S13 (#5675, as Engineering ruled): positive evidence that a relay message's exact target session has ended. The host remembers each
// session's exact process (pid and start) as discovery sees it, and when a pass that is not held removes a session it had seen with its
// process, writes a durable record keyed by session and that incarnation. Ended then needs that record, a stable pass since this host
// started, and the session not live now (a newer incarnation is live, so not ended). Offline, unknown, busy, a session never seen here,
// or a restart before a stable pass never read as ended.
internal sealed class RelayMessageTargetResolver(string folder, Action<string> log, TimeProvider? time = null)
{
    // At least as long as a late outcome report may still need it (the ruling: the longer of 7 days and relay receipt retention, which
    // is not visible to the host and unset by default, so 7 days).
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    sealed record EndedRecord(string Session, int Pid, DateTimeOffset StartedAt, DateTimeOffset EndedAt);
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly string root = PrivateFolder.Ensure(Path.Combine(folder, "ended-sessions"), "the ended-sessions record", "no relay message reads its target as ended");
    readonly Dictionary<string, SessionProcess> seen = [];
    // Removals published before their pass completed: settled by the next stable pass, unless the session is back by then.
    readonly Dictionary<string, SessionProcess> removed = [];
    readonly Lock gate = new();

    internal void Seen(string session, SessionProcess process)
    {
        if (process is { Id: > 0, StartedAt: not null }) { lock (gate) { seen[session] = process; } }
    }

    // Removed by a discovery pass; stable is false while discovery is held or no complete pass has run.
    internal void Removed(string session, bool stable)
    {
        SessionProcess? known;
        lock (gate)
        {
            if (!seen.Remove(session, out known)) { return; }
            if (!stable) { removed[session] = known; return; }
        }
        Write(session, known);
    }

    // On a stable pass, the removals it now confirms: sessions still gone. Read against that one pass; if it moves, they wait.
    internal void Settle(ISessionSource source)
    {
        if (source.Held is not null || source.StopSafetyGeneration is not { } generation) { return; }
        var revision = source.Revision;
        KeyValuePair<string, SessionProcess>[] pending;
        lock (gate) { pending = [.. removed]; }
        var gone = pending.Where(p => source.ProcessOf(p.Key) is null && source.Get(p.Key) is null).ToArray();
        if (source.Held is not null || source.StopSafetyGeneration != generation || source.Revision != revision) { return; }
        lock (gate) { foreach (var (session, _) in pending) { removed.Remove(session); } }
        foreach (var (session, known) in gone) { Write(session, known); }
    }

    void Write(string session, SessionProcess known)
    {
        if (known is not { StartedAt: { } started }) { return; }
        try
        {
            DeviceMacFile.Write(FileOf(session), JsonSerializer.SerializeToUtf8Bytes(new EndedRecord(session, known.Id, started, clock.GetUtcNow())), log);
            Prune();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log($"ended session record not written ({e.GetType().Name})"); }
    }

    // Exact-session evidence only; the caller still needs proof that nothing was sent for the request (no journal record).
    // Read against one completed pass: a pass that moves or is held while this is read (one holding a resumed incarnation) is no evidence.
    internal bool Ended(ISessionSource source, string session)
    {
        if (source.Held is not null || source.StopSafetyGeneration is not { } generation) { return false; }
        var revision = source.Revision;
        Settle(source);
        var ended = source.ProcessOf(session) is null && source.Get(session) is null && Recorded(session);
        return ended && source.Held is null && source.StopSafetyGeneration == generation && source.Revision == revision;
    }

    internal bool Recorded(string session)
    {
        try
        {
            return File.Exists(FileOf(session)) && JsonSerializer.Deserialize<EndedRecord>(File.ReadAllBytes(FileOf(session))) is { } record
                && record.Session == session && clock.GetUtcNow() - record.EndedAt < Retention;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    internal static RelayMessageTargetResolver Observe(RelayMessageTargetResolver resolver, ISessionSource source)
    {
        source.Changed += (_, change) =>
        {
            var stable = source.Held is null && source.StopSafetyGeneration is not null;
            if (change.Kind == SessionChangeKind.Upserted && source.ProcessOf(change.Id) is { } process) { resolver.Seen(change.Id, process); }
            else if (change.Kind == SessionChangeKind.Removed) { resolver.Removed(change.Id, stable); }
            resolver.Settle(source);
        };
        // Subscribed first, then seeded, so a session discovered before this is known too (a repeat is harmless).
        foreach (var session in source.Snapshot()) { if (source.ProcessOf(session.Id) is { } process) { resolver.Seen(session.Id, process); } }
        return resolver;
    }

    void Prune()
    {
        foreach (var path in Directory.EnumerateFiles(root, "*.json"))
        {
            try
            {
                if (JsonSerializer.Deserialize<EndedRecord>(File.ReadAllBytes(path)) is not { } record || clock.GetUtcNow() - record.EndedAt >= Retention)
                { File.Delete(path); }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { File.Delete(path); }
        }
    }

    string FileOf(string session) =>
        Path.Combine(root, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(session)))[..32] + ".json");
}
