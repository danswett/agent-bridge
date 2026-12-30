using AgentBridge.Protocol;

namespace AgentBridge.Host.Core;

internal sealed record DriverPrompt(string Turn, string Text, UserMessageFrom? From);

public sealed partial class SessionDriver
{
    // Presentation-only exact-word attribution outlives the driver arm, but expires for future identical prompts.
    static readonly TimeSpan PromptRetention = TimeSpan.FromHours(24);
    // Restoring an arm changes its generation, not the identity used to cancel its send.
    long expectedSend;
    sealed record ExpectedPrompt(long Send, DateTimeOffset At, string? Words, string? Label);
    readonly List<ExpectedPrompt> expectedPrompts = [];
    readonly HashSet<string> seenPrompts = new(StringComparer.Ordinal);
    readonly Queue<string> seenPromptOrder = new();
    readonly Dictionary<string, (bool IsAgent, string? Label)> promptAttributions = new(StringComparer.Ordinal);
    DriverPrompt? currentPrompt;

    void ExpectPrompt(long send, DateTimeOffset now, string? words, string? label)
    {
        // Only this send's own and expired expectations go: another send whose words are still to come keeps its own (Expect(text, send)).
        expectedPrompts.RemoveAll(p => now - p.At >= PromptRetention || p.Send == send);
        // Attribution is presentation only and fails closed: a full queue drops its oldest, which then claims nothing, never failing the arm.
        if (expectedPrompts.Count >= HistoryLimits.Kept) { expectedPrompts.RemoveRange(0, expectedPrompts.Count - HistoryLimits.Kept + 1); }
        expectedPrompts.Add(new(send, now, words, label));
    }

    // A send that failed before its words reached the agent: its words are not to come, so they
    // cannot stand beside a retry's (identical words twice read as ambiguous) or claim a later prompt.
    // While it is still the send armed, its arm goes too, and so does a turn already started awaiting its words (Codex's task_started);
    // a newer arm is left as it is. The shown driver does not change.
    public void Retire(long send)
    {
        lock (gate)
        {
            expectedPrompts.RemoveAll(p => p.Send == send);
            if (expectedSend == send) { (pendingAt, expected, wordsToCome, armedLabel, awaitingAgentPrompt, awaitingLabel) = (null, null, false, null, false, null); }
        }
    }

    internal (IReadOnlyList<(string Turn, string? Label)> Attributed, (DriverKind? Kind, string? Principal) Driver, (bool IsAgent, string? Label) Sender) ObservePrompts(
        Session full, TimeProvider time, TimeSpan arm, string? prompt, int prompts, string? promptTurn, IReadOnlyList<DriverPrompt> read, bool discarded)
    {
        lock (gate)
        {
            var attributed = AttributePrompts(read, time.GetUtcNow(), discarded);
            Observe(full, time.GetUtcNow(), arm, prompt, prompts, discarded);
            return (attributed, ShownLocked(), promptTurn is { } turn && promptAttributions.TryGetValue(turn, out var from) ? from : PromptSender);
        }
    }

    internal IReadOnlyList<(string Turn, string? Label)> AttributePrompts(IReadOnlyList<DriverPrompt> prompts, DateTimeOffset now, bool discarded = false)
    {
        lock (gate)
        {
            expectedPrompts.RemoveAll(p => now - p.At >= PromptRetention);
            if (discarded) { expectedPrompts.Clear(); openingPrompt = null; }
            if (prompts.Count > 0) { currentPrompt = prompts[^1]; }
            if (openingPrompt is not null && prompts.Count == 0 && currentPrompt is not null) { prompts = [currentPrompt]; }
            var fresh = prompts.DistinctBy(p => p.Turn).Where(p => !seenPrompts.Contains(p.Turn)).ToArray();
            var normalized = new Dictionary<string, string>(StringComparer.Ordinal);
            string Words(DriverPrompt prompt) => normalized.TryGetValue(prompt.Turn, out var words) ? words : normalized[prompt.Turn] = Collapse(prompt.Text);
            var attributed = new List<(string, string?)>();
            if (discarded || expected is not null)
            {
                // Recheck complete text for late launches too; known agent prompts keep their sender. A launch's inbox line is taken off, as Observe does.
                foreach (var prompt in discarded || openingPrompt is not null ? prompts : fresh)
                {
                    if (!discarded && openingPrompt is { } launch && Matches(launch, InboxLaunchPrompt.Strip(prompt.Text), cut: false)) { continue; }
                    if (!promptAttributions.TryGetValue(prompt.Turn, out var had) || !had.IsAgent) { promptAttributions[prompt.Turn] = (false, null); }
                }
            }
            var groups = expectedPrompts.Where(p => p.Words is not null).GroupBy(p => p.Words!).ToArray();
            // A launch arms no expectation, but its words compete too: a prompt they also match is ambiguous.
            bool Launched(DriverPrompt p) => !discarded && openingPrompt is { } launch && Matches(launch, InboxLaunchPrompt.Strip(p.Text), cut: false);
            foreach (var group in groups)
            {
                var matches = fresh.Where(p => Matches(group.Key, p.Text, cut: false, Words(p))).ToArray();
                if (matches.Length == 0) { continue; }
                // Consume ambiguous matches too: they cannot claim a later owner's identical words.
                foreach (var candidate in matches) { promptAttributions[candidate.Turn] = (false, null); }
                if (matches is [var match] && group.Count() == 1 && !Launched(match)
                    && groups.Count(g => Matches(g.Key, match.Text, cut: false, Words(match))) == 1 && (match.From is null or UserMessageFrom.Agent))
                {
                    var label = group.First().Label;
                    attributed.Add((match.Turn, label));
                    promptAttributions[match.Turn] = (true, label);
                }
                foreach (var expected in group) { expectedPrompts.Remove(expected); }
            }
            foreach (var prompt in fresh)
            {
                seenPrompts.Add(prompt.Turn);
                seenPromptOrder.Enqueue(prompt.Turn);
                if (seenPromptOrder.Count > HistoryLimits.Kept && seenPromptOrder.TryDequeue(out var gone))
                {
                    seenPrompts.Remove(gone);
                    promptAttributions.Remove(gone);
                }
            }
            return attributed;
        }
    }
}
