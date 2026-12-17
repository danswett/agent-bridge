using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.Protocol;

// Screen evidence for one roster row (docs/design/roster-contract.md cut 22): whether the screen showed the
// session idle and one complete, empty main input box, and when the host's read began. Either reading may be
// unknown (absent), but a row never carries a reading without its read time. It grants nothing: a deliverer
// still reads the screen itself before typing.
public sealed record RosterScreenProof(bool? ScreenIdle, bool? MainInputReady,
    [property: JsonPropertyName("screenObservedAt")] DateTimeOffset ObservedAt)
{
    public const string RelayCapability = "rosterScreenProofV1";
    // Matches the lane's own screen snapshot age, so a row never outlives what the host would act on.
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(3);
    public static IReadOnlyCollection<string> Members { get; } = Array.AsReadOnly(new[] { "screenIdle", "mainInputReady", "screenObservedAt" });
    const string Format = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    [JsonIgnore]
    public string Stamp => ObservedAt.UtcDateTime.ToString(Format, CultureInfo.InvariantCulture);

    // Proof read more than MaxAge away from the reader's clock, either way, is unknown.
    public RosterScreenProof? Fresh(DateTimeOffset now) => (now - ObservedAt).Duration() <= MaxAge ? this : null;

    // Null when the row has no proof; malformed or unbound proof throws, so the relay refuses the record.
    public static RosterScreenProof? Read(JsonElement row)
    {
        bool? Reading(string name) => !row.TryGetProperty(name, out var v) ? null
            : v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : throw new InvalidDataException("invalid screen proof");
        var idle = Reading("screenIdle");
        var ready = Reading("mainInputReady");
        if (!row.TryGetProperty("screenObservedAt", out var stamp))
        {
            return idle is null && ready is null ? null : throw new InvalidDataException("screen proof without its read time");
        }
        if (idle is null && ready is null || stamp.ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParseExact(stamp.GetString(), Format, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at))
        { throw new InvalidDataException("invalid screen proof"); }
        return new(idle, ready, at);
    }
}
