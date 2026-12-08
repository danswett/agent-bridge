using System.Security.Cryptography;
using System.Text.Json;

namespace AgentBridge.Relay;

// The same account gate protects registry mutations, their sequence and baseline capture.
public sealed class RegistryStream
{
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
            var bytes = JsonSerializer.SerializeToUtf8Bytes(fields, json);
            revision++;
            return bytes;
        }
    }
}
