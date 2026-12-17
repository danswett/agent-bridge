// Bridge Protocol v1, a sent image's thumbnail from the host that holds it (docs/protocol/v1-sessions.md,
// "Sent images"; design docs/design/sent-image-thumbnails.md). Offered with session.history, to the same readers.
namespace AgentBridge.Protocol;

public static class ThumbnailProtocol
{
    public const string Op = "session.attachment.thumbnail";
    public const string Capability = "sessions.attach.thumbnail";
    // The longer side of a thumbnail, in pixels.
    public const int MaxSide = 240;
    // Image bytes in one reply: 43 KiB as base64, so the largest reply stays under MaxMessageBytes.
    public const int MaxBytes = 32 * 1024;
    public const int MaxRefBytes = 1024;
    public const long MaxSourceBytes = 100L * 1024 * 1024;
    public const string NotFound = "not-found";
    public const string TooLarge = "too-large";
    public const string Busy = "busy";

    // Null when the host takes the request; otherwise why not.
    public static string? Check(ThumbnailRequest r)
    {
        if (string.IsNullOrWhiteSpace(r.Session)) { return "session.attachment.thumbnail needs a session id"; }
        if (r.Session.Length > HistoryLimits.MaxIdBytes) { return $"a session id is at most {HistoryLimits.MaxIdBytes} characters"; }
        if (string.IsNullOrEmpty(r.Ref) || r.Ref[0] != '@' || System.Text.Encoding.UTF8.GetByteCount(r.Ref) > MaxRefBytes)
        { return $"ref is an @ reference of at most {MaxRefBytes} bytes"; }
        return null;
    }
}

// Ref: an @<path> exactly as the session's prompt names it.
public sealed record ThumbnailRequest
{
    public required string Session { get; init; }
    public required string Ref { get; init; }
}

// Either Outcome (not-found, too-large or busy), or the image: Width and Height are the original's,
// Type image/png or image/jpeg, Data the thumbnail's bytes in base64.
public sealed record ThumbnailResult
{
    public string? Outcome { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public string? Type { get; init; }
    public string? Data { get; init; }
}
