using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AgentBridge.Quality;

internal static class PayloadSizeReport
{
    static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static void Write(string vectorPath, TextWriter output)
    {
        var sizes = new SortedDictionary<string, List<int>>(StringComparer.Ordinal);
        var files = Directory.GetFiles(vectorPath, "*.json")
            .Where(file => (File.GetAttributes(file) & FileAttributes.Hidden) == 0).ToArray();
        if (files.Length == 0)
            throw new InvalidOperationException($"No JSON vector files found in '{vectorPath}'.");

        foreach (var file in files)
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(file));
                // Handshake, roster and signing fixtures do not use the record-vector schema.
                if (!document.RootElement.TryGetProperty("records", out var records)) continue;
                foreach (var record in records.EnumerateObject())
                {
                    if (!sizes.TryGetValue(record.Name, out var bytes))
                        sizes.Add(record.Name, bytes = []);
                    foreach (var kind in new[] { "valid", "refused" })
                        foreach (var vector in record.Value.GetProperty(kind).EnumerateArray())
                            bytes.Add(JsonSerializer.SerializeToUtf8Bytes(vector.GetProperty("json"), Json).Length);
                    if (bytes.Count == 0)
                        throw new InvalidOperationException($"Record '{record.Name}' has no payload vectors.");
                }
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException
                or IOException or UnauthorizedAccessException)
            {
                throw new IOException($"Cannot measure vector file '{Path.GetFileName(file)}': {error.Message}", error);
            }
        }
        if (sizes.Count == 0)
            throw new InvalidOperationException($"No record payload vectors found in '{vectorPath}'.");

        // Validate the entire input before emitting even the header.
        output.WriteLine("MessageType\tMinBytes\tMaxBytes\tCount");
        foreach (var (name, bytes) in sizes)
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{name}\t{bytes.Min()}\t{bytes.Max()}\t{bytes.Count}"));
    }
}
