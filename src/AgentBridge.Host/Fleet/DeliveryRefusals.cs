using System.Collections.Concurrent;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

public sealed record DeliveryRefusal(string Code, DateTimeOffset Since, int? ProcessId = null);

// Which sessions this host last refused a relay message for, because of their input box or a held queue slot (#4791). Written
// only from the host's own delivery path, timed by the host's clock, and in memory only: a restart forgets it until the next
// refusal. An agent cannot write it, but can cause it (words left in its own box).
public sealed class DeliveryRefusals(TimeProvider? time = null)
{
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly ConcurrentDictionary<string, DeliveryRefusal> held = new(StringComparer.Ordinal);

    // Since stays the first of the unbroken run in one process; the code is the latest.
    public void Refused(string session, string code, int? processId = null)
    {
        var known = DeliveryRefusedCodes.IsKnown(code) ? code : DeliveryRefusedCodes.Unknown;
        held.AddOrUpdate(session, _ => new(known, clock.GetUtcNow(), processId),
            (_, first) => first.ProcessId == processId ? first with { Code = known } : new(known, clock.GetUtcNow(), processId));
    }

    // A delivery, or a later read that found the box ready.
    public void Clear(string session) => held.TryRemove(session, out _);

    public DeliveryRefusal? Get(string session) => held.GetValueOrDefault(session);

    // Drops what is no longer true of the list: a session gone, or in another process. Not for a held discovery pass, which
    // may not list a live one.
    public void Prune(Func<string, DeliveryRefusal, bool> stillTrue)
    {
        foreach (var (session, refusal) in held) { if (!stillTrue(session, refusal)) { held.TryRemove(session, out _); } }
    }
}
