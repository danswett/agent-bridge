using System.Text;
using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Core.Parsing;

internal static class Text
{
    // One display line: the first non-blank line, with runs of whitespace collapsed.
    public static string? OneLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) { return null; }
        foreach (var raw in text.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(raw)) { continue; }
            var sb = new StringBuilder(raw.Length);
            var space = false;
            foreach (var c in raw.Trim())
            {
                if (char.IsWhiteSpace(c)) { space = true; continue; }
                if (space && sb.Length > 0) { sb.Append(' '); }
                space = false;
                sb.Append(c);
            }
            return sb.ToString();
        }
        return null;
    }

    // A title: the whole text on one line, whitespace collapsed, cut to the limit.
    public static string? Title(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) { return null; }
        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return Limits.KeepStart(collapsed, Limits.Title);
    }

    public static string? NonBlank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}

// The one line a client shows for a tool call: its `description` argument when it has
// one (Copilot's shell tools and Claude's Bash and Task carry one written for people),
// else a short form of the argument that says what it acts on. History never keeps command text:
// it reads with `command: false`, so a call with only a command, a raw argument or a script-like input has no summary there.
internal static class ToolSummary
{
    static readonly string[] MainArguments =
    [
        "command", "cmd", "file_path", "path", "notebook_path", "pattern", "query", "url",
        "prompt", "question", "message", "skill", "agent_id", "shellId", "name", "input",
    ];

    public static string? From(JsonElement? arguments, bool command = true)
    {
        if (arguments is not { } args) { return null; }
        if (args.ValueKind == JsonValueKind.String)
        {
            // Codex passes function arguments as a JSON string, and custom tools a raw one. Every
            // string here is read as shown (CopilotFieldSchema.Shown): half a surrogate pair in a
            // tool's argument threw, and the line holding it failed on every pass, dropping the
            // session and holding discovery (#921 review).
            var raw = CopilotFieldSchema.Shown(args);
            if (raw is { Length: > 0 } && raw.TrimStart().StartsWith('{'))
            {
                try
                {
                    using var doc = JsonDocument.Parse(Json.Repaired(System.Text.Encoding.UTF8.GetBytes(raw)));
                    return From(doc.RootElement, command);
                }
                // A backstop: text that still can't be decoded is summarised as text.
                catch (Exception e) when (e is JsonException or InvalidOperationException) { }
            }
            return command ? Cut(raw) : null;
        }
        if (args.ValueKind != JsonValueKind.Object) { return null; }
        if (CopilotFieldSchema.Shown(args, "description") is { } description && Cut(description) is { } d) { return d; }
        if (!command && (Json.Get(args, "command") is not null || Json.Get(args, "cmd") is not null)) { return null; }
        foreach (var name in MainArguments)
        {
            if (!command && name == "input") { continue; }
            if (Json.Get(args, name) is { } value && Cut(Describe(value)) is { } s) { return s; }
        }
        // A tool's input, or any string it has, can be a script: history keeps neither.
        if (!command) { return null; }
        foreach (var property in args.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String && Cut(CopilotFieldSchema.Shown(property.Value)) is { } s) { return s; }
        }
        return null;
    }

    // Codex runs commands as argv arrays, usually ["bash", "-lc", "<script>"]: the script
    // is what a person wants to see.
    static string? Describe(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String) { return CopilotFieldSchema.Shown(value); }
        if (value.ValueKind != JsonValueKind.Array) { return null; }
        var parts = value.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.String).Select(p => CopilotFieldSchema.Shown(p)).ToList();
        if (parts.Count >= 3 && parts[1] is "-lc" or "-c" or "/c" or "-Command") { return parts[^1]; }
        return parts.Count == 0 ? null : string.Join(' ', parts);
    }

    public static string? Cut(string? text) => Limits.KeepStart(Text.OneLine(text), Limits.ToolSummary);
}
