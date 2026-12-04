using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.Protocol;

public static class LaunchWatch
{
    public const string Op = "launch.watch";
    public static readonly TimeSpan ReplyMargin = TimeSpan.FromSeconds(5);

    public static (string Request, DateTimeOffset Deadline) Read(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object
            || data.EnumerateObject().Count() != 2
            || !data.TryGetProperty("request", out var request) || request.ValueKind != JsonValueKind.String
            || !Guid.TryParseExact(request.GetString(), "D", out var id)
            || !data.TryGetProperty("deadline", out var deadline) || !Timestamp(deadline, out var at))
        { throw new ArgumentException("launch.watch needs only request (UUID) and deadline (timestamp)"); }
        return (id.ToString("D"), at);
    }

    internal static bool Timestamp(JsonElement value, out DateTimeOffset at)
    {
        at = default;
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: >= 20 } text
            || !(text.EndsWith('Z') || text.Length >= 25 && text[^6] is '+' or '-' && text[^3] == ':')) { return false; }
        return value.TryGetDateTimeOffset(out at);
    }

    public static async Task<T> UntilAsync<T>(Task<T> task, DateTimeOffset deadline, TimeProvider time, CancellationToken ct = default)
    {
        while (true)
        {
            var left = deadline - time.GetUtcNow();
            if (left <= TimeSpan.Zero) { return await task.WaitAsync(TimeSpan.Zero, time, ct); }
            // Timer implementations cap a single wait at about 49 days.
            var delay = TimeSpan.FromMilliseconds(Math.Min(left.TotalMilliseconds, uint.MaxValue - 1));
            try { return await task.WaitAsync(delay, time, ct); }
            catch (TimeoutException) when (!task.IsCompleted && time.GetUtcNow() < deadline) { }
        }
    }
}

public sealed class LaunchDeadlineConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        return LaunchWatch.Timestamp(doc.RootElement, out var value) ? value : throw new JsonException("a launch deadline must be a complete timestamp");
    }
    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        new UtcTimeConverter().Write(writer, value, options);
}
