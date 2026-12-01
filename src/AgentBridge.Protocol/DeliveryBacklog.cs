using System.Text.Json;

namespace AgentBridge.Protocol;

public sealed record DeliveryBacklog(int Depth, double OldestAgeSeconds, int DistinctSenders, string Pressure)
{
    public const string RelayCapability = "rosterBacklog";
    public static readonly DeliveryBacklog Empty = new(0, 0, 0, "normal");
    public DeliveryBacklog ForPublication() => this with { OldestAgeSeconds = Math.Floor(OldestAgeSeconds / 60) * 60 };

    public static DeliveryBacklog? Read(JsonElement session)
    {
        if (!session.TryGetProperty("backlog", out var value)) { return null; }
        if (value.ValueKind == JsonValueKind.Object)
        {
            var fields = value.EnumerateObject().Select(p => p.Name).ToArray();
            if (fields.Length == 4 && fields.Distinct(StringComparer.Ordinal).Count() == 4
                && value.TryGetProperty("depth", out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetInt32(out var depth)
                && value.TryGetProperty("oldestAgeSeconds", out var a) && a.ValueKind == JsonValueKind.Number && a.TryGetDouble(out var age)
                && value.TryGetProperty("distinctSenders", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt32(out var senders)
                && value.TryGetProperty("pressure", out var p) && p.ValueKind == JsonValueKind.String
                && p.GetString() is "normal" or "backingUp" or "overloaded"
                && depth >= 0 && double.IsFinite(age) && age >= 0 && senders >= 0 && senders <= depth
                && (depth > 0 ? senders > 0 : age == 0 && senders == 0 && p.GetString() == "normal"))
            { return new(depth, age, senders, p.GetString()!); }
        }
        throw new InvalidDataException("invalid delivery backlog observation");
    }
}
