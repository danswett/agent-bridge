using System.Text.Json;

namespace AgentBridge.Quality;

static partial class MergeRuleCommand
{
    const int CheckpointStatusLimit = 1000;
    sealed record CheckpointHistory(int Count, JsonElement Current);

    static CheckpointHistory ReadCheckpointHistory(Session session, string head, string context)
    {
        // The workflow's single writer owns this pass; successful posts extend its in-memory snapshot.
        if (!session.CheckpointStatuses.TryGetValue(head, out var statuses))
        {
            statuses = RestPages(session, $"repos/{session.Slug}/commits/{head}/statuses").ToList();
            session.CheckpointStatuses.Add(head, statuses);
        }
        var count = 0;
        var current = default(JsonElement);
        foreach (var status in statuses)
        {
            if (!string.Equals(status.GetProperty("context").GetString(), context, StringComparison.OrdinalIgnoreCase)) continue;
            count++;
            if (current.ValueKind == JsonValueKind.Undefined
                && Login(status.GetProperty("creator")) == session.Config.StatusPoster)
                current = status;
        }
        return new(count, current);
    }

    static void RecordCheckpoint(Session session, string head, string context, string state, string description) =>
        session.CheckpointStatuses[head].Insert(0, JsonSerializer.SerializeToElement(new
        {
            context, state, description, creator = new { login = session.Config.StatusPoster },
        }));

    static bool RetainPendingCheckpoint(CheckpointHistory history, string state, string context, TextWriter output)
    {
        // Reserve the last slot for permanent invalidation, then trade coalescing for full drains.
        if (history.Count < CheckpointStatusLimit - 1) return false;
        output.WriteLine($"::warning::merge-rule: {context} status budget {history.Count}/{CheckpointStatusLimit}; retaining pending and judging conservatively.");
        if (state == "success"
            || history.Current.ValueKind == JsonValueKind.Object && history.Current.GetProperty("state").GetString() == "pending")
            return true;
        if (history.Count >= CheckpointStatusLimit)
            throw new InvalidOperationException($"{context} status budget exhausted; cannot durably invalidate the completed checkpoint");
        return false;
    }
}
