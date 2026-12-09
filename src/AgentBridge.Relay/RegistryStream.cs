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

    public byte[] Changed(object change, JsonSerializerOptions json)
    {
        lock (Gate)
        {
            var frame = JsonSerializer.SerializeToElement(change, json);
            var fields = frame.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value);
            fields["generation"] = generation;
            fields["revision"] = checked(revision + 1);
            // Heartbeats must advance receipt metadata, not leave the baseline's time cached.
            if (frame.TryGetProperty("online", out var online) && online.ValueKind == JsonValueKind.True)
            {
                fields["lastSeen"] = clock.GetUtcNow();
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(fields, json);
            revision++;
            return bytes;
        }
    }
}
