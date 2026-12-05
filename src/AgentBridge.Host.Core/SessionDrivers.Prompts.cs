using AgentBridge.Host.Core.Transcripts;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Core;

internal sealed record PromptPrefix(long Count, string Hash);
internal sealed record DriverPrompt(string Turn, string Text, UserMessageFrom? From, TranscriptRecord? Record, PromptPrefix? Prefix = null);

public sealed class PromptAttributionCapacityException() : InvalidOperationException("Too many pending agent prompt attributions");

public sealed partial class SessionDriver
{
    // Exact-word attribution outlives the short driver arm, but never becomes indefinite
    // authority for a future identical owner prompt. It is presentation only, not a driver arm.
    static readonly TimeSpan PromptRetention = TimeSpan.FromHours(24);
    sealed record ExpectedPrompt(long Generation, DateTimeOffset At, string? Words, string? Label, TranscriptRecord? After, PromptPrefix? Prefix, bool IsAgent);
    readonly List<ExpectedPrompt> expectedPrompts = [];
    readonly HashSet<string> seenPrompts = new(StringComparer.Ordinal);
    readonly Queue<string> seenPromptOrder = new();
    readonly Dictionary<string, (bool IsAgent, string? Label)> promptAttributions = new(StringComparer.Ordinal);
    long completedReply;
    TranscriptRecord? lastPromptRecord;
    PromptPrefix? lastPromptPrefix;

    void ExpectPrompt(long nextGeneration, DateTimeOffset now, string? words, string? label, bool isAgent)
    {
        expectedPrompts.RemoveAll(p => now - p.At >= PromptRetention);
        expectedPrompts.RemoveAll(p => p.Generation == nextGeneration || (words is null && p.Words is null && p.IsAgent == isAgent));
        if (expectedPrompts.Count >= HistoryLimits.Kept)
        {
            if (isAgent) { throw new PromptAttributionCapacityException(); }
            // A person can always take back the driver; lost competing evidence cannot name an agent.
            expectedPrompts.Clear();
        }
        expectedPrompts.Add(new(nextGeneration, now, words, label, lastPromptRecord, lastPromptPrefix, isAgent));
    }

    internal (bool IsAgent, string? Label)? AttributionFor(string turn)
    {
        lock (gate) { return promptAttributions.TryGetValue(turn, out var from) ? from : null; }
    }

    public void CompleteReply(long generation, DateTimeOffset? pending)
    {
        lock (gate)
        {
            if (pending is null) { expectedPrompts.RemoveAll(p => p.Generation == generation); }
            if (this.generation == generation && pendingAt is not null && (pending is null || completedReply != generation))
            {
                pendingAt = pending;
                completedReply = generation;
            }
        }
    }

    internal IReadOnlyList<(string Turn, string? Label)> AttributePrompts(IReadOnlyList<DriverPrompt> prompts, DateTimeOffset now, bool discarded = false)
    {
        lock (gate)
        {
            expectedPrompts.RemoveAll(p => now - p.At >= PromptRetention);
            // Lost evidence may have consumed a send, even without a later readable prompt.
            if (discarded)
            {
                expectedPrompts.Clear();
                lastPromptRecord = null;
                lastPromptPrefix = null;
            }
            var fresh = prompts.DistinctBy(p => p.Turn).Where(p => !seenPrompts.Contains(p.Turn)).ToArray();
            var attributed = new List<(string, string?)>();
            var prefixes = prompts.Where(p => p.Record is not null && p.Prefix is not null)
                .Select(p => (p.Record!.ReadEpoch, p.Prefix!)).ToHashSet();
            bool AfterSend(ExpectedPrompt send, DriverPrompt prompt)
            {
                if (prompt.Record is not { } record) { return false; }
                if (record.Kind == TranscriptReadKind.Append)
                {
                    return send.After is null || record.ReadEpoch != send.After.ReadEpoch || record.Start >= send.After.End;
                }
                // A replay must reproduce the entire observed prompt prefix before the send.
                // A forgotten turn or a transcript clock alone cannot establish new arrival.
                return send.Prefix is { } prefix && prompt.Prefix is { } current && current.Count > prefix.Count
                    && prefixes.Contains((record.ReadEpoch, prefix));
            }
            if (discarded || (expected is not null && openingPrompt is null))
            {
                // Complete raw text overrides the legacy budgeted-display match, including a mismatch.
                foreach (var prompt in prompts) { promptAttributions.TryAdd(prompt.Turn, (false, null)); }
            }
            var groups = expectedPrompts.Where(p => p.Words is not null).GroupBy(p => p.Words!).ToArray();
            foreach (var group in groups)
            {
                var matches = fresh.Where(p => group.Any(send => AfterSend(send, p)) && Matches(group.Key, p.Text, truncated: false)).ToArray();
                if (matches.Length == 0) { continue; }
                // Identical agent/owner words in one read cannot be assigned safely.
                // Consume ambiguous expectations too, so they cannot claim a later owner prompt.
                foreach (var match in matches) { promptAttributions[match.Turn] = (false, null); }
                if (matches.Length == 1 && group.Count() == 1 && group.First().IsAgent
                    && groups.Count(g => Matches(g.Key, matches[0].Text, truncated: false)) == 1
                    && !expectedPrompts.Any(p => !p.IsAgent && p.Words is null && AfterSend(p, matches[0])))
                {
                    var match = matches[0];
                    if (match.From is null or UserMessageFrom.Agent)
                    {
                        var label = group.First().Label;
                        attributed.Add((match.Turn, label));
                        promptAttributions[match.Turn] = (true, label);
                    }
                }
                foreach (var expected in group) { expectedPrompts.Remove(expected); }
            }
            foreach (var prompt in fresh)
            {
                seenPrompts.Add(prompt.Turn);
                seenPromptOrder.Enqueue(prompt.Turn);
                if (seenPromptOrder.Count > HistoryLimits.Kept)
                {
                    var gone = seenPromptOrder.Dequeue();
                    seenPrompts.Remove(gone);
                    promptAttributions.Remove(gone);
                }
            }
            if (prompts.Count > 0 && !discarded)
            {
                lastPromptRecord = prompts[^1].Record;
                lastPromptPrefix = prompts[^1].Prefix;
            }
            return attributed;
        }
    }
}
