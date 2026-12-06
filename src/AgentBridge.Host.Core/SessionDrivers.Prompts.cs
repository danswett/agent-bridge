using AgentBridge.Protocol;

namespace AgentBridge.Host.Core;

internal sealed record DriverPrompt(string Turn, string Text, UserMessageFrom? From);

// Arming refused: too many agent replies still wait to be seen. The reply is refused, not sent.
public sealed class PromptAttributionsFullException() : InvalidOperationException("Too many agent replies are still waiting to reach their session; no reply was sent.");

public sealed partial class SessionDriver
{
    long personSends;

    // Exact-word attribution outlives the short driver arm, but never becomes indefinite
    // authority for a future identical owner prompt. It is presentation only, not a driver arm.
    static readonly TimeSpan PromptRetention = TimeSpan.FromHours(24);
    sealed record ExpectedPrompt(long Generation, DateTimeOffset At, string? Words, string? Label);
    readonly List<ExpectedPrompt> expectedPrompts = [];
    readonly HashSet<string> seenPrompts = new(StringComparer.Ordinal);
    readonly Queue<string> seenPromptOrder = new();
    readonly Dictionary<string, (bool IsAgent, string? Label)> promptAttributions = new(StringComparer.Ordinal);

    void ExpectPrompt(long nextGeneration, DateTimeOffset now, string? words, string? label)
    {
        expectedPrompts.RemoveAll(p => now - p.At >= PromptRetention);
        expectedPrompts.RemoveAll(p => p.Generation == nextGeneration || (words is null && p.Words is null));
        if (expectedPrompts.Count >= HistoryLimits.Kept)
        {
            // A person's words are never refused: losing the oldest evidence only loses a label, and a
            // person's that goes takes the agent sends of the same words with it, so neither is guessed.
            if (nextGeneration > 0) { throw new PromptAttributionsFullException(); }
            var gone = expectedPrompts[0];
            expectedPrompts.RemoveAt(0);
            if (gone.Generation < 0 && gone.Words is { } said)
            {
                expectedPrompts.RemoveAll(p => p.Generation > 0 && p.Words is { } w && (Matches(w, said, truncated: false) || Matches(said, w, truncated: false)));
            }
        }
        expectedPrompts.Add(new(nextGeneration, now, words, label));
    }

    // A person's reply from a device is about to be typed: its words compete with any agent send
    // still waiting for the same words, so neither is guessed. Presentation only; it arms nothing.
    // Returns how to withdraw it when the reply was not typed.
    public Action? ExpectPerson(DateTimeOffset now, string? words)
    {
        if (Collapse(words ?? "") is not { Length: > 0 } said) { return null; }
        long key;
        lock (gate)
        {
            // Negative, never an arm's generation.
            key = --personSends;
            ExpectPrompt(key, now, said, null);
        }
        return () => CompleteReply(key, null);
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
            if (this.generation == generation && pendingAt is not null) { pendingAt = pending; }
        }
    }

    internal IReadOnlyList<(string Turn, string? Label)> AttributePrompts(IReadOnlyList<DriverPrompt> prompts, DateTimeOffset now, bool discarded = false)
    {
        lock (gate)
        {
            expectedPrompts.RemoveAll(p => now - p.At >= PromptRetention);
            // Discarded evidence may have consumed any pending send; do not guess which one.
            if (discarded) { expectedPrompts.Clear(); }
            var fresh = prompts.DistinctBy(p => p.Turn).Where(p => !seenPrompts.Contains(p.Turn)).ToArray();
            var attributed = new List<(string, string?)>();
            if (discarded || (expected is not null && openingPrompt is null))
            {
                // Complete raw text overrides the legacy budgeted-display match, including a mismatch.
                foreach (var prompt in fresh) { promptAttributions[prompt.Turn] = (false, null); }
            }
            var groups = expectedPrompts.Where(p => p.Words is not null).GroupBy(p => p.Words!).ToArray();
            foreach (var group in groups)
            {
                var matches = fresh.Where(p => Matches(group.Key, p.Text, truncated: false)).ToArray();
                if (matches.Length == 0) { continue; }
                // Identical agent/owner words in one read cannot be assigned safely.
                // Consume ambiguous expectations too, so they cannot claim a later owner prompt.
                foreach (var match in matches) { promptAttributions[match.Turn] = (false, null); }
                if (matches.Length == 1 && group.Count() == 1 && group.First().Generation > 0
                    && groups.Count(g => Matches(g.Key, matches[0].Text, truncated: false)) == 1)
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
            return attributed;
        }
    }
}
