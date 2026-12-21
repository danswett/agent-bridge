using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.Inbox.Contract;

// A person's reply with attachments, as one inbox append (no store schema change): the envelope's payload is this JSON under ContentType,
// and a text-only reply stays text/plain. Each file is a copy the host staged privately (AttachmentStore, the console's limits) for the
// session's keeper, which runs as the same user, to hand the agent in its next prompt.
public static class InboxPrompt
{
    public const string ContentType = "application/vnd.agent-bridge.prompt+json";

    public static byte[] Encode(string text, IReadOnlyList<InboxPromptFile> files) =>
        JsonSerializer.SerializeToUtf8Bytes(new InboxPromptBody(text, files), InboxPromptJson.Default.InboxPromptBody);

    // Null when the payload is not a well-formed prompt body: every file a full local path with a name and a media type.
    public static InboxPromptBody? Decode(ReadOnlySpan<byte> payload)
    {
        try
        {
            return JsonSerializer.Deserialize(payload, InboxPromptJson.Default.InboxPromptBody) is { Text: not null, Files: { } files } body
                && files.All(f => f is { Path.Length: > 0, Name: not null, MimeType.Length: > 0 } && System.IO.Path.IsPathFullyQualified(f.Path)) ? body : null;
        }
        catch (JsonException) { return null; }
    }
}

public sealed record InboxPromptFile(string Path, string Name, string MimeType, long Size);
public sealed record InboxPromptBody(string Text, IReadOnlyList<InboxPromptFile> Files);

[JsonSerializable(typeof(InboxPromptBody))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class InboxPromptJson : JsonSerializerContext;
