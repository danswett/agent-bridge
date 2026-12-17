using System.Text.Json;

namespace AgentBridge.Host;

internal static class FleetNameCommands
{
    internal static async Task RenameAsync(string id, string name, Func<Task<JsonElement>> rename,
        TextWriter output, TextWriter error)
    {
        error.WriteLine("The relay sees this label. Choose a public-safe label, such as a role name. Do not include private task details, account names, email addresses, repository names or paths. Blank clears the label.");
        await error.FlushAsync();
        var renamed = await rename();
        if (renamed.ValueKind != JsonValueKind.Object
            || !renamed.TryGetProperty("id", out var savedId) || savedId.ValueKind != JsonValueKind.String || savedId.GetString() != id
            || !renamed.TryGetProperty("name", out var savedName) || savedName.ValueKind != JsonValueKind.String || savedName.GetString() != name.Trim())
        {
            throw new InvalidDataException("the host did not confirm the requested label");
        }
        var status = renamed.TryGetProperty("duplicateStatus", out var duplicate) && duplicate.ValueKind == JsonValueKind.String
            ? duplicate.GetString() : null;
        var notice = status switch
        {
            "present" => "Another live session uses this label; lookup may refuse or select a newer session.",
            "absent" => "No duplicate was found in the checked view.",
            _ => "Duplicate status is unknown; the host could not confirm whether another live session uses this label.",
        };
        output.WriteLine(renamed.GetRawText());
        error.WriteLine((name.Trim().Length == 0 ? "Label cleared. " : "Saved label. ") + notice);
    }
}
