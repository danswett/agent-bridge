using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

// B2 (#7697): what one host's launch.options last answered, one per connection, so a page opened again draws at once from it. Fresh only
// while the host announces its changes (LaunchProtocol.Notice), the answer is the one its last notice named, and the link has not dropped
// since (the host may have changed, or restarted, meanwhile). Nothing here asks the host or keeps a timer: the Launch page asks when it is
// not fresh, and a notice says so (Changed).
public sealed class LaunchOptionsCache
{
    readonly Lock gate = new();
    LaunchOptions? options;
    int? answered;
    int? announced;
    bool stale = true;
    // Turned over by each drop and each gap in the host's events: a read asked before one is drawn, never trusted as fresh.
    int generation;

    // A notice that made what is held stale; raised on the thread the notice was handed to (the UI thread, by HostConnection).
    public event Action? Changed;

    public LaunchOptions? Options { get { lock (gate) { return options; } } }

    public bool Fresh(bool announces) { lock (gate) { return announces && options is not null && !stale; } }

    // What a read takes before it asks, and hands back to Offer.
    public int Generation { get { lock (gate) { return generation; } } }

    // An answer read now (asked at that generation): fresh unless a notice since named another version (a read already on its way when
    // the change came), or the link dropped or the events gapped after it was asked.
    public void Offer(LaunchOptions got, int asked)
    {
        lock (gate)
        {
            options = got;
            answered = got.Version;
            stale = asked != generation || announced is { } version && got.Version != version;
        }
    }

    // A read failed: what is held may be what the host no longer offers, so the page opened again asks rather than drawing it.
    public void Failed() { lock (gate) { stale = true; } }

    public void Notice(int version)
    {
        bool changed;
        lock (gate)
        {
            announced = version;
            changed = options is null || answered != version;
            if (changed) { stale = true; }
        }
        if (changed) { Changed?.Invoke(); }
    }

    // The link dropped: what is held is still drawn, but asked for again before it is trusted.
    public void Lost() { lock (gate) { stale = true; announced = null; generation++; } }

    // The host's events gapped (HostConnection resubscribes), so a notice may have been lost: asked for again, at once if it is shown.
    public void Gap()
    {
        // What the last notice named may be older than what was dropped: only notices after the gap are compared again.
        lock (gate) { stale = true; announced = null; generation++; }
        Changed?.Invoke();
    }
}
