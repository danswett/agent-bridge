using AgentBridge.Host.Core.Load;
using AgentBridge.Host.Core.Updates;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Core.Watch;

// R5 (#6579, docs/design/session-watch.md "R5"): the host health and receive health decisions, read once per watch pass and turned into
// person-only Host notices for the ONE digest. The inputs are reads of what the host already holds; nothing here polls or sends.
public sealed class HostHealthNotices(Func<ProcessLoadReport?> sample, Func<DateTimeOffset, UpdateRelease?> pending, IReceiveHealthCounters? replies = null)
{
    readonly HostHealthWatch host = new();
    public const string Cpu = "cpu", Update = "update", Receive = "receive";
    readonly ReceiveHealthWatch? receive = replies is null ? null : new(replies);
    // The conditions still true as of the last pass, read from the push thread; quiet passes keep it current too.
    string[] holding = [];

    public IReadOnlyList<WatchNotice> Evaluate(DateTimeOffset now)
    {
        var notices = host.Evaluate(sample(), pending(now), now)
            .Select(n => Host(n.Rule == HostHealthRule.Cpu ? Cpu : Update, n.InState, n.Final, n.Text)).ToList();
        if (receive?.Evaluate(now) is { } deaf)
        {
            notices.Add(Host(Receive, deaf.InState, deaf.Final, deaf.Final
                ? "Replies to this host's sessions are not being confirmed. Still stuck; no further reminders."
                : "Replies to this host's sessions are not being confirmed."));
        }
        string[] still = [.. new[] { host.CpuHigh ? Cpu : null, host.UpdatePending ? Update : null, receive?.Stuck == true ? Receive : null }.OfType<string>()];
        Volatile.Write(ref holding, still);
        return notices;
    }

    // Whether what a queued host notice says is still true (#9712 review): a recovered host never sends a stale warning on reconnect.
    public bool StillTrue(WatchNotice notice) => notice.Condition is { } c && Volatile.Read(ref holding).Contains(c);

    static WatchNotice Host(string condition, TimeSpan inState, bool final, string text) =>
        new(WatchRule.Host, "", null, inState, final) { Text = text, Condition = condition };
}

// The host's own reply outcomes (ReplyService.Measured), kept for ReceiveHealthWatch's ten minute window and no longer, and bounded.
public sealed class ReceiveHealthCounters : IReceiveHealthCounters
{
    public const int Kept = 256;
    static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    readonly Queue<ReceiveHealthReply> replies = new();
    readonly Lock gate = new();

    public void Note(DateTimeOffset at, AnswerOutcome outcome)
    {
        lock (gate)
        {
            replies.Enqueue(new(at, outcome));
            while (replies.Count > Kept || replies.Peek().At < at - Window) { replies.Dequeue(); }
        }
    }

    public IReadOnlyList<ReceiveHealthReply> Snapshot() { lock (gate) { return replies.ToArray(); } }
}
