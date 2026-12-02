using System.Text;
using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

public sealed record QueueSender(string Kind, string? Name = null, string? Node = null);

public sealed record QueuedMessage(string Id, QueueSender Sender, DateTimeOffset QueuedAt, string Priority, string Text)
{
    public int SizeBytes => Encoding.UTF8.GetByteCount(Text);
    public string Preview => Text.Split(['\r', '\n'], 2)[0];
}

public sealed record SessionQueuePage(string Session, int TotalCount, IReadOnlyList<QueuedMessage> Messages, string? NextCursor = null);

// The durable adapter owns ordering, restart-safe cursors and one consistent journal snapshot per page.
// Only pending, undelivered messages belong here; unavailable/corrupt storage must throw, not return [].
public interface IQueuedMessageJournal
{
    Task<SessionQueuePage> ReadAsync(string session, string? cursor, CancellationToken ct);
}

internal static class SessionQueueRead
{
    public const string Op = "session.queue";

    public static async Task<SessionQueuePage> HandleAsync(IQueuedMessageJournal? journal, JsonElement data, CancellationToken ct)
    {
        if (data.ValueKind != JsonValueKind.Object
            || data.EnumerateObject().Any(p => p.Name is not ("id" or "cursor"))
            || data.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() != 1)
            || !data.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String
            || id.GetString() is not { } target || !Guid.TryParseExact(target, "D", out _))
        { throw new InvalidOperationException("refused: session.queue needs a session UUID and optional cursor"); }
        string? cursor = null;
        if (data.TryGetProperty("cursor", out var next))
        {
            if (next.ValueKind != JsonValueKind.String || next.GetString() is not { Length: > 0 and <= 256 } value)
            { throw new InvalidOperationException("refused: queue cursor must be a nonempty string of at most 256 characters"); }
            cursor = value;
        }
        if (journal is null) { throw new InvalidOperationException("refused: durable queue journal is unavailable"); }
        var page = await journal.ReadAsync(target, cursor, ct);
        if (page.Session != target || page.TotalCount < page.Messages.Count
            || page.Messages.Count > 50 || page.NextCursor is { Length: 0 or > 256 }
            || page.Messages.Count == 0 && page.NextCursor is not null
            || cursor is null && page.TotalCount > page.Messages.Count && page.NextCursor is null)
        { throw new InvalidOperationException("refused: invalid durable queue page"); }
        // Keep framing headroom; refuse rather than truncate a message or silently lose the next page.
        if (ProtocolJson.ByteCount(page) > ProtocolJson.MaxMessageBytes)
        { throw new InvalidOperationException("refused: durable queue page exceeds the native read size limit"); }
        return page;
    }
}
