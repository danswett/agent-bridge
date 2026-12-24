using AgentBridge.Host.Core.Restore;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Core.Watch;

// Session watch slice 3 (#6584, docs/design/session-watch.md "R3"): who owns a session and whether its vanish is explained. The owner is
// the durable record for the exact process discovery last bound (session, pid, start); a session with no trusted start has no owner, never
// the last one seen. A vanish is explained only by a host stop of that very process or the agent's own clean exit; anything else is R3.
public sealed class WatchOwners(Func<string, SessionProcess?> processOf, Func<string, DateTimeOffset, string?> ownerOf, ISessionEnds ends,
    Action<string, DateTimeOffset, DateTimeOffset> noteEnded, Func<DateTimeOffset> now)
{
    // Past SessionWatch's 24 hour forget, so a session it still tracks always has its binding.
    static readonly TimeSpan Keep = TimeSpan.FromHours(25);
    sealed record Bound(AgentKind Agent, int Pid, DateTimeOffset Started, DateTimeOffset? GoneSince);
    readonly object gate = new();
    readonly Dictionary<string, Bound> bound = [];
    readonly Dictionary<string, (int Pid, DateTimeOffset Started)> stopped = [];

    public void Observe(IReadOnlyList<Session> sessions, bool held)
    {
        if (held) { return; }
        var at = now();
        lock (gate)
        {
            var live = new HashSet<string>();
            foreach (var s in sessions)
            {
                live.Add(s.Id);
                if (processOf(s.Id) is { StartedAt: { } started } p) { bound[s.Id] = new(s.Agent, p.Id, started, null); }
                else { bound.Remove(s.Id); }
            }
            foreach (var (id, b) in bound.ToList())
            {
                if (live.Contains(id)) { continue; }
                if (b.GoneSince is null) { bound[id] = b with { GoneSince = at }; }
                else if (at - b.GoneSince > Keep) { bound.Remove(id); stopped.Remove(id); }
            }
        }
    }

    public string? OwnerOf(string id)
    {
        Bound? b;
        lock (gate) { b = bound.GetValueOrDefault(id); }
        return b is null ? null : ownerOf(id, b.Started);
    }

    // The host's own end of a session (StopService), any path: person, Home Assistant, fleet stop or end-when-idle.
    public void Stopped(string id, int pid, DateTimeOffset started)
    {
        lock (gate) { stopped[id] = (pid, started); }
    }

    public bool Ended(string id)
    {
        Bound? b;
        bool byHost;
        lock (gate)
        {
            b = bound.GetValueOrDefault(id);
            byHost = b is not null && stopped.TryGetValue(id, out var s) && s.Pid == b.Pid && s.Started == b.Started;
        }
        if (b is null) { return false; }
        if (!byHost && ends.Ended(b.Agent, id) != true) { return false; }
        noteEnded(id, b.Started, now());
        return true;
    }
}
