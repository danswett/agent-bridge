using AgentBridge.Protocol;

namespace AgentBridge.Host.Core;

internal sealed record DriverPrompt(string Turn, string Text, UserMessageFrom? From);

public sealed class PromptAttributionCapacityException() : InvalidOperationException("Too many pending agent prompt attributions") { }

public sealed partial class SessionDriver
{
    // Exact-word attribution outlives the short driver arm, but never becomes indefinite
    // authority for a future identical owner prompt. It is presentation only, not a driver arm.
    static readonly TimeSpan PromptRetention = TimeSpan.FromHours(24);
    sealed record ExpectedPrompt(long Generation, DateTimeOffset At, string? Words, string? Label, bool IsAgent);
    long personExpectation, stamped;
    readonly List<ExpectedPrompt> expectedPrompts = [];
    readonly HashSet<string> seenPrompts = new(StringComparer.Ordinal);
    readonly Queue<string> seenPromptOrder = new();
    readonly Dictionary<string, (bool IsAgent, string? Label)> promptAttributions = new(StringComparer.Ordinal);

    void ExpectPrompt(long nextGeneration, DateTimeOffset now, string? words, string? label, bool isAgent = true)
    {
        expectedPrompts.RemoveAll(p => now - p.At >= PromptRetention);
        expectedPrompts.RemoveAll(p => p.Generation == nextGeneration || (words is null && p.Words is null));
        if (expectedPrompts.Count >= HistoryLimits.Kept) { throw new PromptAttributionCapacityException(); }
        expectedPrompts.Add(new(nextGeneration, now, words, label, isAgent));
    }

    // Competing person words must be visible before typing, without taking a newer driver's arm.
    public long ExpectPersonReply(DateTimeOffset now, string text)
    {
        lock (gate)
        {
            var token = --personExpectation;
            // An attachment-only reply has no words to match; it must not hold a slot for a day.
            if (Collapse(text) is { Length: > 0 } said) { ExpectPrompt(token, now, said, null, isAgent: false); }
            return token;
        }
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
            // Stamped once per delivery: a retried completion must not keep extending the arm.
            if (this.generation == generation && pendingAt is not null && (pending is null || stamped != generation))
            { (pendingAt, stamped) = (pending, pending is null ? stamped : generation); }
        }
    }

    internal IReadOnlyList<(string Turn, string? Label)> AttributePrompts(IReadOnlyList<DriverPrompt> prompts, DateTimeOffset now, bool discarded = false)
    {
        lock (gate)
        {
            expectedPrompts.RemoveAll(p => now - p.At >= PromptRetention);
            // Discarded evidence may have consumed any pending send; do not guess which one.
            if (discarded) { expectedPrompts.Clear(); }
            var fresh = prompts.DistinctBy(p => p.Turn).Where(p => !seenPrompts.Contains(p.Turn))
                .Select(p => p with { Text = Collapse(p.Text) }).ToArray();
            var attributed = new List<(string, string?)>();
            if (discarded || (expected is not null && openingPrompt is null))
            {
                // Complete raw text overrides the legacy budgeted-display match, including a mismatch.
                // After lost evidence, a seen owner prompt read again too; a known agent's keeps its sender.
                foreach (var prompt in discarded ? prompts : fresh)
                {
                    if (!promptAttributions.TryGetValue(prompt.Turn, out var had) || !had.IsAgent) { promptAttributions[prompt.Turn] = (false, null); }
                }
            }
            var groups = expectedPrompts.Where(p => p.Words is not null).GroupBy(p => p.Words!).ToArray();
            foreach (var group in groups)
            {
                var matches = fresh.Where(p => MatchesNormalized(group.Key, p.Text)).ToArray();
                if (matches.Length == 0) { continue; }
                // Identical agent/owner words in one read cannot be assigned safely.
                // Consume ambiguous expectations too, so they cannot claim a later owner prompt.
                foreach (var match in matches) { promptAttributions[match.Turn] = (false, null); }
                if (matches.Length == 1 && group.Count() == 1
                    && groups.Count(g => MatchesNormalized(g.Key, matches[0].Text)) == 1)
                {
                    var match = matches[0];
                    if (group.First().IsAgent && match.From is null or UserMessageFrom.Agent)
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
