using System.Text.Json;

namespace AgentBridge.Protocol;

public sealed record RosterSessionHealth(int? Compactions, long? TranscriptBytes, string? TranscriptBytesUnavailable, string? Effort, string? ContextTier)
{
    public const string RelayCapability = "rosterSessionHealthV1";
    public static readonly string[] Members = ["compactions", "transcriptBytes", "transcriptBytesUnavailable", "effort", "contextTier"];
    public static bool Unavailable(string? reason) => reason is "path-unavailable" or "not-a-file" or "not-found" or "access-denied" or "io-error" or "invalid-path";
    public static RosterSessionHealth From(Session session) =>
        new(session.Activity.Compactions, session.TranscriptBytes, session.TranscriptBytesUnavailable, session.Effort, session.Context);

    public bool IsValid() => Compactions is null or >= 0 && TranscriptBytes is null or >= 0
        && (TranscriptBytesUnavailable is null || TranscriptBytes is null && Unavailable(TranscriptBytesUnavailable))
        && (Effort is null || RosterModelContext.ValidModel(Effort))
        && (ContextTier is null || RosterModelContext.ValidModel(ContextTier));

    public RosterSessionHealth Known() => new(Compactions is >= 0 ? Compactions : null, TranscriptBytes is >= 0 ? TranscriptBytes : null,
        TranscriptBytes is not >= 0 && Unavailable(TranscriptBytesUnavailable) ? TranscriptBytesUnavailable : null,
        RosterModelContext.ValidModel(Effort) ? Effort : null, RosterModelContext.ValidModel(ContextTier) ? ContextTier : null);

    public static RosterSessionHealth Read(JsonElement row)
    {
        var health = new RosterSessionHealth((int?)Number("compactions", int.MaxValue), Number("transcriptBytes", long.MaxValue),
            Text("transcriptBytesUnavailable"), Text("effort"), Text("contextTier"));
        if (!health.IsValid()) { throw new InvalidDataException("invalid roster session health"); }
        return health;

        long? Number(string name, long max)
        {
            if (!row.TryGetProperty(name, out var value)) { return null; }
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number) || number < 0 || number > max)
            { throw new InvalidDataException("invalid roster session health counter"); }
            return number;
        }
        string? Text(string name)
        {
            if (!row.TryGetProperty(name, out var value)) { return null; }
            if (value.ValueKind != JsonValueKind.String) { throw new InvalidDataException("invalid roster session health option"); }
            return value.GetString();
        }
    }
}
