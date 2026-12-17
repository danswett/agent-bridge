using AgentBridge.Protocol;

namespace AgentBridge.Host.Core.Diagnostics;

// A producer's view of the journal that caps its repeats (#737 S3), so a busy or failing producer cannot evict
// the other producers' records from the shared ring. A record is kept only while fewer than PerKey records of
// the same kind, outcome, code and first stage, and fewer than Total records of this producer's class (Ok progress, or
// anything else), were kept in the last Window: routine progress never crowds out a failure. The rest are dropped here
// and never reach the journal. Reads pass through.
public sealed class RepeatCappedJournal(IDiagnosticsJournal inner, TimeProvider? time = null) : IDiagnosticsJournal
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    public const int PerKey = 3;
    public const int Total = 12;

    readonly TimeProvider time = time ?? TimeProvider.System;
    readonly object gate = new();
    readonly Queue<(DateTimeOffset At, (JournalKind, JournalOutcome, int?, JournalStageName?) Key)> kept = new();
    readonly Dictionary<(JournalKind, JournalOutcome, int?, JournalStageName?), int> counts = [];
    readonly int[] totals = new int[2];

    static int Class(JournalOutcome outcome) => outcome == JournalOutcome.Ok ? 0 : 1;

    public bool Record(JournalEntry draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var key = (draft.Kind, draft.Outcome, draft.Code, draft.Stages is [var first, ..] ? first.Name : (JournalStageName?)null);
        lock (gate)
        {
            var now = time.GetUtcNow();
            while (kept.TryPeek(out var oldest) && now - oldest.At >= Window)
            {
                kept.Dequeue();
                totals[Class(oldest.Key.Item2)]--;
                if (--counts[oldest.Key] == 0) { counts.Remove(oldest.Key); }
            }
            if (totals[Class(draft.Outcome)] >= Total || counts.GetValueOrDefault(key) >= PerKey) { return false; }
            kept.Enqueue((now, key));
            counts[key] = counts.GetValueOrDefault(key) + 1;
            totals[Class(draft.Outcome)]++;
        }
        return inner.Record(draft);
    }

    public JournalSnapshot Read(int maxEntries, int maxBytes) => inner.Read(maxEntries, maxBytes);

    public ValueTask<JournalSnapshot> ReadAsync(int maxEntries, int maxBytes, CancellationToken cancellationToken) =>
        inner.ReadAsync(maxEntries, maxBytes, cancellationToken);
}
