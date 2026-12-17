using System.Security.Cryptography;
using System.Text.Json;

namespace AgentBridge.Relay;

// The same account gate protects registry mutations, their sequence and baseline capture.
public sealed class RegistryStream(TimeProvider? time = null)
{
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly string generation = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
    long revision;
    public object Gate { get; } = new();

    public T Capture<T>(Func<string, long, T> capture)
    {
        lock (Gate) { return capture(generation, revision); }
    }

    public byte[] Changed(object change, JsonSerializerOptions json) => Changed(change, json, null, out _);

    // Alternate is the same change as a reader without page sets sees it (dual view, #6394), on the same revision.
    public byte[] Changed(object change, JsonSerializerOptions json, object? alternate, out byte[]? alternateBytes)
    {
        lock (Gate)
        {
            var next = checked(revision + 1);
            var now = clock.GetUtcNow();
            byte[] Encode(object c)
            {
                var frame = JsonSerializer.SerializeToElement(c, json);
                var fields = frame.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value);
                fields["generation"] = generation;
                fields["revision"] = next;
                // Heartbeats must advance receipt metadata, not leave the baseline's time cached.
                if (frame.TryGetProperty("online", out var online) && online.ValueKind == JsonValueKind.True) { fields["lastSeen"] = now; }
                return JsonSerializer.SerializeToUtf8Bytes(fields, json);
            }
            var bytes = Encode(change);
            alternateBytes = alternate is null ? null : Encode(alternate);
            revision++;
            return bytes;
        }
    }
}
