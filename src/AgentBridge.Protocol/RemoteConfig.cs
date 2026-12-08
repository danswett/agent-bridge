using System.Text.Json;

namespace AgentBridge.Protocol;

// Parsing is not authorization: the receiver must verify the person's signed command first.
public static class RemoteConfigProtocol
{
    public const string Capability = "manage.config.laneDelivery";
    public const string Read = "manage.config.read";
    public const string Change = "manage.config.change";
    public const string Undo = "manage.config.undo";
    public const string History = "manage.config.history";
    public const string LaneDelivery = "agentMessaging.laneDelivery";

    public static (RemoteConfigChange? Change, string? Problem) ReadChange(CommandBody body)
    {
        if (!Args(body, Change, ["key", "revision", "operation", "value"], out var args))
        { return (null, ManageReason.BadArgs); }
        if (Text(args, "key") is not { } key || key != LaneDelivery)
        { return (null, "key-not-allowed"); }
        if (!Revision(Text(args, "revision"))) { return (null, ManageReason.BadArgs); }
        var operation = Text(args, "operation");
        var hasValue = args.TryGetProperty("value", out var value);
        if (operation == "set" && hasValue && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
        { return (new(key, args.GetProperty("revision").GetString()!, value.GetBoolean()), null); }
        if (operation == "unset" && !hasValue)
        { return (new(key, args.GetProperty("revision").GetString()!, null), null); }
        return (null, ManageReason.BadArgs);
    }

    public static (RemoteConfigUndo? Undo, string? Problem) ReadUndo(CommandBody body)
    {
        if (!Args(body, Undo, ["change", "revision"], out var args)
            || Text(args, "change") is not { } text
            || !Guid.TryParseExact(text, "D", out var change) || change == Guid.Empty || text != change.ToString("D")
            || !Revision(Text(args, "revision")))
        { return (null, ManageReason.BadArgs); }
        return (new(change, args.GetProperty("revision").GetString()!), null);
    }

    static bool Args(CommandBody body, string action, string[] allowed, out JsonElement args)
    {
        args = default;
        if (body.Action != action || body.ContentSha256 is not null
            || body.Target is not { Session: null, Question: null, Shown: null }
            || body.Args is not { ValueKind: JsonValueKind.Object } value) { return false; }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
        {
            if (!seen.Add(field.Name) || !allowed.Contains(field.Name, StringComparer.Ordinal)) { return false; }
        }
        args = value;
        return true;
    }

    static string? Text(JsonElement args, string name) =>
        args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    static bool Revision(string? revision) => revision is { Length: 64 }
        && revision.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}

// A null Value means remove the explicit setting, not write JSON null.
public sealed record RemoteConfigChange(string Key, string Revision, bool? Value);
public sealed record RemoteConfigUndo(Guid Change, string Revision);
