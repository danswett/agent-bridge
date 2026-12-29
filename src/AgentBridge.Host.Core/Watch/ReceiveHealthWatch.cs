using AgentBridge.Protocol;

namespace AgentBridge.Host.Core.Watch;

public sealed record ReceiveHealthReply(DateTimeOffset At, AnswerOutcome Outcome);

public interface IReceiveHealthCounters
{
    IReadOnlyList<ReceiveHealthReply> Snapshot();
}

public sealed record ReceiveHealthNotice(TimeSpan InState, bool Final);

public sealed class ReceiveHealthWatch(IReceiveHealthCounters counters)
{
    static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    static readonly TimeSpan Repeat = TimeSpan.FromMinutes(30);
    const int MaxPerEpisode = 3;
    (DateTimeOffset Since, DateTimeOffset Last, int Count)? episode;

    // As of the last Evaluate: replies are still going unconfirmed.
    public bool Stuck => episode is not null;

    // R5 only evaluates host-local measurements; routing a notice to the person is a later slice.
    public ReceiveHealthNotice? Evaluate(DateTimeOffset now)
    {
        var unconfirmed = counters.Snapshot().Count(reply =>
            reply.Outcome == AnswerOutcome.Unconfirmed && reply.At >= now - Window && reply.At <= now);
        if (unconfirmed < 3)
        {
            episode = null;
            return null;
        }
        if (episode is not { } was)
        {
            episode = (now, now, 1);
            return new(TimeSpan.Zero, false);
        }
        if (was.Count > MaxPerEpisode || now - was.Last < Repeat) return null;
        episode = (was.Since, now, was.Count + 1);
        return new(now - was.Since, was.Count == MaxPerEpisode);
    }
}
