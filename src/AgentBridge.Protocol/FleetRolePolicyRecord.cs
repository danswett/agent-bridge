using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using AgentBridge.Roster;

namespace AgentBridge.Protocol;

// An inert wire record, not launch/end authority. Consumers must separately verify current
// person trust/presence, account membership, generation and freshness before using a policy.
public sealed class FleetRolePolicyRecord
{
    public const int Version = 1;
    public const int MaxBytes = 16 * 1024;
    public const int MaxClasses = 16;
    public const int MaxCap = 60;
    public const int MaxAccountBytes = 128;
    public const string Label = "agent-bridge fleet role policy record v1";

    public string Account { get; }
    public long Generation { get; }
    public bool Enabled { get; }
    public int LivePerMachine { get; }
    public int LaunchesPerCallerPerHour { get; }
    public IReadOnlyList<string> Classes { get; }
    public string By { get; }
    readonly byte[] signature;

    FleetRolePolicyRecord(string account, long generation, bool enabled, int live, int hourly,
        string[] classes, string by, byte[] signature)
    {
        Account = account;
        Generation = generation;
        Enabled = enabled;
        LivePerMachine = live;
        LaunchesPerCallerPerHour = hourly;
        Classes = Array.AsReadOnly(classes);
        By = by;
        this.signature = signature;
    }

    public static FleetRolePolicyRecord Parse(ReadOnlyMemory<byte> utf8)
    {
        Require(utf8.Length is > 0 and <= MaxBytes && Utf8.IsValid(utf8.Span), "json");
        using var doc = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = 4 });
        var root = doc.RootElement;
        Fields(root, "version", "account", "generation", "enabled", "caps", "classes", "by", "sig");
        Require(Integer(root.GetProperty("version")) == Version, "version");
        var account = Text(root.GetProperty("account"));
        Require(account.Length > 0 && Encoding.UTF8.GetByteCount(account) <= MaxAccountBytes
            && !account.Any(c => char.IsControl(c)), "account");
        var generation = Integer(root.GetProperty("generation"));
        Require(generation > 0, "generation");
        var enabled = root.GetProperty("enabled");
        Require(enabled.ValueKind is JsonValueKind.True or JsonValueKind.False, "enabled");
        var caps = root.GetProperty("caps");
        Fields(caps, "livePerMachine", "launchesPerCallerPerHour");
        var live = Integer(caps.GetProperty("livePerMachine"));
        var hourly = Integer(caps.GetProperty("launchesPerCallerPerHour"));
        Require(live is >= 1 and <= MaxCap && hourly is >= 1 and <= MaxCap, "caps");
        var classes = root.GetProperty("classes");
        Require(classes.ValueKind == JsonValueKind.Array && classes.GetArrayLength() is >= 1 and <= MaxClasses, "classes");
        var names = classes.EnumerateArray().Select(Text).ToArray();
        Require(names.All(name => !name.Any(char.IsControl) && LaunchProtocol.IsRole(name))
            && names.Distinct(StringComparer.Ordinal).Count() == names.Length, "classes");
        var by = Text(root.GetProperty("by"));
        Require(Codec.IsId(by), "by");
        var sig = Text(root.GetProperty("sig"));
        Require(sig.Length is >= 11 and <= 96 && Codec.TryBase64Url(sig, out _), "signature");
        var signature = Codec.FromBase64Url(sig, "signature");
        try { P256.CheckRosterSignature(signature, "signature"); }
        catch (RosterFormatException) { throw new JsonException("fleet role policy: signature"); }
        return new(account, generation, enabled.GetBoolean(), (int)live, (int)hourly, names, by, signature);
    }

    // Domain-separated, deterministic signed bytes; the signature itself is never signed.
    public byte[] Signed()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", Version);
            writer.WriteString("account", Account);
            writer.WriteNumber("generation", Generation);
            writer.WriteBoolean("enabled", Enabled);
            writer.WriteStartObject("caps");
            writer.WriteNumber("livePerMachine", LivePerMachine);
            writer.WriteNumber("launchesPerCallerPerHour", LaunchesPerCallerPerHour);
            writer.WriteEndObject();
            writer.WriteStartArray("classes");
            foreach (var name in Classes) { writer.WriteStringValue(name); }
            writer.WriteEndArray();
            writer.WriteString("by", By);
            writer.WriteEndObject();
        }
        return Framing.F(Framing.Label(Label), stream.ToArray());
    }

    // The supplied key must come from verified person/account trust, never from this record.
    public bool CheckSignature(ReadOnlySpan<byte> trustedPersonSigningKey) =>
        P256.IsPoint(trustedPersonSigningKey) && P256.Verify(trustedPersonSigningKey, Signed(), signature);

    static void Fields(JsonElement value, params string[] required)
    {
        Require(value.ValueKind == JsonValueKind.Object, "fields");
        string[] names;
        try { names = value.EnumerateObject().Select(p => p.Name).ToArray(); }
        catch (InvalidOperationException) { throw new JsonException("fleet role policy: fields"); }
        Require(names.Length == required.Length && names.Distinct(StringComparer.Ordinal).Count() == names.Length
            && names.All(name => required.Contains(name, StringComparer.Ordinal)), "fields");
    }

    static long Integer(JsonElement value)
    {
        Require(value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _), "integer");
        var number = value.GetInt64();
        Require(value.GetRawText() == number.ToString(CultureInfo.InvariantCulture), "integer");
        return number;
    }

    static string Text(JsonElement value)
    {
        Require(value.ValueKind == JsonValueKind.String, "text");
        try { return value.GetString()!; }
        catch (InvalidOperationException) { throw new JsonException("fleet role policy: text"); }
    }

    static void Require(bool valid, string reason)
    {
        if (!valid) { throw new JsonException("fleet role policy: " + reason); }
    }
}
