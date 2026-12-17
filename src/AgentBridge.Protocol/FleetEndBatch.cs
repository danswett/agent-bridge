using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.Protocol;

// This is syntax, not authority. Each target still requires the single-end policy checks.
public static class FleetEndBatch
{
    public const int MaxSessions = 200;

    internal static bool Session(string? value) =>
        FleetSessionId.IsCanonical(value) && value != Guid.Empty.ToString("D")
        || value is { Length: 16 } && value != "0000000000000000"
            && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static void Fields(JsonElement data, params string[] allowed)
    {
        if (data.ValueKind != JsonValueKind.Object) { throw new JsonException("batch end needs an object"); }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in data.EnumerateObject())
        {
            if (!seen.Add(field.Name) || !allowed.Contains(field.Name, StringComparer.Ordinal))
            { throw new JsonException("batch end has a duplicate or unknown field"); }
        }
    }

    internal static string Text(JsonElement data, string name) =>
        data.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString()! : throw new JsonException($"batch end needs {name} as a string");
}

[JsonConverter(typeof(FleetEndBatchRequestConverter))]
public sealed class FleetEndBatchRequest
{
    public IReadOnlyList<string> Sessions { get; }
    FleetEndBatchRequest(string[] sessions) => Sessions = Array.AsReadOnly(sessions);

    public static FleetEndBatchRequest Create(IReadOnlyList<string> sessions)
    {
        if (sessions is null || sessions.Count is < 1 or > FleetEndBatch.MaxSessions)
        { throw new JsonException("batch end needs 1 to 200 session ids"); }
        var copy = sessions.ToArray();
        if (copy.Length is < 1 or > FleetEndBatch.MaxSessions)
        { throw new JsonException("batch end needs 1 to 200 session ids"); }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var session in copy)
        {
            if (!FleetEndBatch.Session(session)) { throw new JsonException("batch end has an invalid session id"); }
            // The single-end CLI's short identity is the first 16 UUID hex digits.
            if (!seen.Add(session.Replace("-", "")[..16]))
            { throw new JsonException("batch end has duplicate or ambiguous session ids"); }
        }
        return new(copy);
    }
}

[JsonConverter(typeof(FleetEndBatchResultConverter))]
public sealed class FleetEndBatchResult
{
    public string Session { get; }
    public string Outcome { get; }
    public string? Reason { get; }
    FleetEndBatchResult(string session, string outcome, string? reason) =>
        (Session, Outcome, Reason) = (session, outcome, reason);

    public static FleetEndBatchResult Create(string session, string outcome, string? reason = null)
    {
        if (!FleetEndBatch.Session(session)) { throw new JsonException("batch end has an invalid result session id"); }
        if (outcome is not ("ended" or "already-ended" or "refused" or "unproved"))
        { throw new JsonException("batch end has an unknown result outcome"); }
        if (outcome == "refused" ? !Refusal(reason) : reason is not null)
        { throw new JsonException("only a refused batch end result needs a refusal code"); }
        return new(session, outcome, reason);
    }

    static bool Refusal(string? reason) => reason is { Length: > 0 and <= 64 }
        && reason.Split('-').All(part => part.Length > 0
            && part.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9'));
}

public sealed class FleetEndBatchRequestConverter : JsonConverter<FleetEndBatchRequest>
{
    public override bool HandleNull => true;

    public override FleetEndBatchRequest Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var data = doc.RootElement;
        FleetEndBatch.Fields(data, "sessions");
        if (!data.TryGetProperty("sessions", out var sessions) || sessions.ValueKind != JsonValueKind.Array)
        { throw new JsonException("batch end needs a sessions array"); }
        if (sessions.GetArrayLength() is < 1 or > FleetEndBatch.MaxSessions)
        { throw new JsonException("batch end needs 1 to 200 session ids"); }
        var targets = sessions.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.String
            ? value.GetString()! : throw new JsonException("batch end session ids must be strings")).ToArray();
        return FleetEndBatchRequest.Create(targets);
    }

    public override void Write(Utf8JsonWriter writer, FleetEndBatchRequest value, JsonSerializerOptions options)
    {
        if (value is null) { throw new JsonException("batch end needs a request"); }
        writer.WriteStartObject();
        writer.WritePropertyName("sessions");
        writer.WriteStartArray();
        foreach (var session in value.Sessions) { writer.WriteStringValue(session); }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }
}

public sealed class FleetEndBatchResultConverter : JsonConverter<FleetEndBatchResult>
{
    public override bool HandleNull => true;

    public override FleetEndBatchResult Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var data = doc.RootElement;
        FleetEndBatch.Fields(data, "session", "outcome", "reason");
        var reason = data.TryGetProperty("reason", out var field) && field.ValueKind != JsonValueKind.Null
            ? FleetEndBatch.Text(data, "reason") : null;
        return FleetEndBatchResult.Create(FleetEndBatch.Text(data, "session"), FleetEndBatch.Text(data, "outcome"), reason);
    }

    public override void Write(Utf8JsonWriter writer, FleetEndBatchResult value, JsonSerializerOptions options)
    {
        if (value is null) { throw new JsonException("batch end needs a result"); }
        writer.WriteStartObject();
        writer.WriteString("session", value.Session);
        writer.WriteString("outcome", value.Outcome);
        if (value.Reason is not null) { writer.WriteString("reason", value.Reason); }
        writer.WriteEndObject();
    }
}
