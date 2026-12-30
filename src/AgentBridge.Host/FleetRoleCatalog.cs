using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using AgentBridge.Blueprint.Briefs;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

public sealed record FleetRoleModel(string Model, string? Effort = null, string? Context = null);

// When a session of the role should hand over to a successor; any one limit reached is enough.
public sealed record FleetRoleHandover(int? TranscriptMB, int? Compactions, int? Tokens);

public sealed record FleetRole(string Name, string Kind, string? Agent, IReadOnlyList<FleetRoleModel> Models,
    FleetRoleHandover? Handover, string? Brief, string? BriefRole = null);

// Seat: the catalog role whose seat the launch takes (a lead role, LeadRoles), or null.
public sealed record FleetRoleLaunch(string Model, string? Effort, string? Context, string Kind, string? Brief = null, string? BriefRole = null, string? Seat = null);

// fleet.roles in config.json (#6862, docs/host-config.md "Role catalog"): what each role class launches with and the
// brief it is given. Keys are role-class names, the same names launch `role` takes (LaunchProtocol.IsRole); seats,
// roleId and routing are the roster's (design/roster-contract.md). Read afresh by each caller. One bad entry leaves
// the whole catalog unavailable, never a partial one, and touches no other setting.
public static class FleetRoleCatalog
{
    public const int MaxRoles = 64, MaxModels = 4;
    public const string Usage = "agent-bridge-host fleet roles [--json] [--profile <name>]";
    // Owner S54 (Dec 15): a launch of one of these catalog roles takes the role's seat automatically (RoleSeatLaunchHook).
    public static readonly FrozenSet<string> LeadRoles = new[] { "quality", "engineering", "sre", "product", "chief" }.ToFrozenSet(StringComparer.Ordinal);
    static readonly string[] RoleFields = ["kind", "agent", "models", "handover", "brief", "briefRole"];
    static readonly string[] ModelFields = ["model", "effort", "context"];
    static readonly string[] HandoverFields = ["transcriptMB", "compactions", "tokens"];

    sealed class Bad(string message) : Exception(message);

    public static (IReadOnlyList<FleetRole> Roles, string? Problem) Current(string folder)
    {
        string text;
        try { text = File.ReadAllText(Path.Combine(folder, HostSettings.FileName)); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return ([], null); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ([], $"{HostSettings.FileName} could not be read ({e.GetType().Name})"); }
        return Parse(text);
    }

    // The catalog a config.json text holds, as Current reads it from the file.
    public static (IReadOnlyList<FleetRole> Roles, string? Problem) Parse(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text, HostSettings.Options);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { return ([], $"{HostSettings.FileName} is not an object"); }
            if (Only(root, "version") is { ValueKind: not JsonValueKind.Null } v
                && !(v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var version) && version is >= 1 and <= HostSettings.Version))
            { return ([], $"{HostSettings.FileName} version is not one this host reads"); }
            if (Only(root, "fleet") is not { } fleet) { return ([], null); }
            if (fleet.ValueKind != JsonValueKind.Object) { return ([], "fleet is not an object"); }
            return Only(fleet, "roles") is { } roles ? (Read(roles), null) : ([], null);
        }
        catch (JsonException) { return ([], $"{HostSettings.FileName} is not valid JSON"); }
        catch (InvalidOperationException) { return ([], "fleet.roles: holds text that is not valid Unicode"); }
        catch (Bad e) { return ([], "fleet.roles: " + e.Message); }
    }

    // Why a fleet.roles value would not load, by the same rules, or null when it would.
    public static string? Problem(JsonElement roles)
    {
        try { Read(roles); return null; }
        catch (InvalidOperationException) { return "fleet.roles: holds text that is not valid Unicode"; }
        catch (Bad e) { return "fleet.roles: " + e.Message; }
    }

    // The one member of that name; a repeated one could hide the entry a reader validates.
    static JsonElement? Only(JsonElement value, string name)
    {
        var found = value.EnumerateObject().Where(p => p.NameEquals(name)).Select(p => p.Value).ToList();
        return found.Count switch { 0 => null, 1 => found[0], _ => throw new Bad($"{name} appears more than once") };
    }

    static IReadOnlyList<FleetRole> Read(JsonElement roles)
    {
        var entries = Fields(roles, null, "is not an object of role classes");
        if (entries.Count > MaxRoles) { throw new Bad($"has more than {MaxRoles} roles"); }
        return [.. entries.Select(p => Role(p.Name, p.Value))];
    }

    static FleetRole Role(string name, JsonElement value)
    {
        if (!LaunchProtocol.IsRole(name) || name.Any(char.IsControl)) { throw new Bad("a role name uses letters, digits and hyphens, at most 64"); }
        var fields = Named(value, RoleFields, $"{name} is not an object of kind, agent, models, handover, brief and briefRole");
        string? Text(string field) => fields.TryGetValue(field, out var f)
            ? f.ValueKind == JsonValueKind.String ? f.GetString() : throw new Bad($"{name}.{field} is not a string") : null;
        var kind = DisplayRoles.Known(Text("kind")) ?? throw new Bad($"{name}.kind is not lead, builder, reviewer or helper");
        var agent = Text("agent");
        if (agent is not null && !LaunchProtocol.Agents.Contains(agent, StringComparer.Ordinal))
        { throw new Bad($"{name}.agent is not {string.Join(", ", LaunchProtocol.Agents)}"); }
        if (!fields.TryGetValue("models", out var models) || models.ValueKind != JsonValueKind.Array
            || models.GetArrayLength() is 0 or > MaxModels)
        { throw new Bad($"{name}.models needs 1 to {MaxModels} entries"); }
        var options = models.EnumerateArray().Select(m => Model(name, m)).ToArray();
        if (options.DistinctBy(m => m.Model, StringComparer.Ordinal).Count() != options.Length) { throw new Bad($"{name}.models names a model twice"); }
        var brief = Text("brief");
        if (brief is not null && (Encoding.UTF8.GetByteCount(brief) > LaunchProtocol.MaxPrompt
            || brief.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))))
        { throw new Bad($"{name}.brief is over {LaunchProtocol.MaxPrompt} bytes or holds control characters"); }
        // shared-launch-brief.md T2: the standing launch brief the class launches with, as data; never inferred from its name.
        var briefRole = Text("briefRole");
        if (briefRole is not null && !LaunchBrief.Roles.Contains(briefRole, StringComparer.Ordinal))
        { throw new Bad($"{name}.briefRole is not {string.Join(", ", LaunchBrief.Roles)}"); }
        if (briefRole is not null && brief is not null) { throw new Bad($"{name} has both brief and briefRole; a class gives one brief"); }
        return new(name, kind, agent, options, fields.TryGetValue("handover", out var h) ? Handover(name, h) : null, brief, briefRole);
    }

    static FleetRoleModel Model(string role, JsonElement value)
    {
        var fields = Named(value, ModelFields, $"{role}.models entry is not an object of model, effort and context");
        string? Tuning(string field) => fields.TryGetValue(field, out var f)
            ? f.ValueKind == JsonValueKind.String && RosterModelContext.ValidModel(f.GetString())
                ? f.GetString() : throw new Bad($"{role}.models {field} is not a value an agent offers")
            : null;
        return new(Tuning("model") ?? throw new Bad($"{role}.models entry has no model"), Tuning("effort"), Tuning("context"));
    }

    static FleetRoleHandover Handover(string role, JsonElement value)
    {
        var fields = Named(value, HandoverFields, $"{role}.handover is not an object of transcriptMB, compactions and tokens");
        if (fields.Count == 0) { throw new Bad($"{role}.handover names no limit"); }
        int? Limit(string field, int max) => fields.TryGetValue(field, out var f)
            ? f.ValueKind == JsonValueKind.Number && f.TryGetInt32(out var n) && n >= 1 && n <= max ? n
                : throw new Bad($"{role}.handover.{field} is not 1 to {max}")
            : null;
        return new(Limit("transcriptMB", 1024), Limit("compactions", 1000), Limit("tokens", 10_000_000));
    }

    // An object's members in file order, refusing duplicates and, when known is given, any other name.
    static List<JsonProperty> Fields(JsonElement value, string[]? known, string problem)
    {
        if (value.ValueKind != JsonValueKind.Object) { throw new Bad(problem); }
        var fields = value.EnumerateObject().ToList();
        if (fields.DistinctBy(p => p.Name, StringComparer.Ordinal).Count() != fields.Count
            || known is not null && fields.Any(p => !known.Contains(p.Name, StringComparer.Ordinal)))
        { throw new Bad(problem); }
        return fields;
    }

    static Dictionary<string, JsonElement> Named(JsonElement value, string[] known, string problem) =>
        Fields(value, known, problem).ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);

    // #6862 N8c: the settings `fleet launch --role` and MCP launch `role` take from the catalog, read afresh. A stated value must
    // agree with the class's (a model must be one of its options, whose effort and context then apply) or fill one it leaves unset.
    // Kind becomes the display role. A lead role (LeadRoles) names its seat; the class grants nothing; an unreadable catalog refuses (fail closed).
    public static (FleetRoleLaunch? Launch, string? Problem) ForLaunch(string folder, string role, string? agent, string? model,
        string? effort, string? context, string? kind)
    {
        if (folder.Length == 0) { return (null, "role catalog unavailable: no host profile folder"); }
        var (roles, problem) = Current(folder);
        if (problem is not null) { return (null, "role catalog unavailable: " + problem); }
        if (roles.FirstOrDefault(r => r.Name == role) is not { } found) { return (null, $"role {role} is not in the role catalog (fleet.roles)"); }
        var option = model is null ? found.Models[0] : found.Models.FirstOrDefault(m => m.Model == model);
        var conflict = Differs("agent", agent, found.Agent)
            ?? (option is null ? $"model {string.Join(" or ", found.Models.Select(m => m.Model))}, not {model}" : null)
            ?? Differs("effort", effort, option!.Effort) ?? Differs("context", context, option.Context) ?? Differs("display role", kind, found.Kind);
        return conflict is not null ? (null, $"role {role} launches with {conflict}")
            : (new(option!.Model, effort ?? option.Effort, context ?? option.Context, found.Kind, found.Brief, found.BriefRole,
                LeadRoles.Contains(found.Name) ? found.Name : null), null);
        static string? Differs(string field, string? given, string? set) =>
            given is not null && set is not null && given != set ? $"{field} {set}, not {given}" : null;
    }

    // #6071 (N9): a class's brief goes first, then the caller's own prompt, as the launched session's one prompt. The brief is the
    // person's text from Settings (fleet.roles, person-only); it grants nothing. Over the prompt limit together, nothing is sent.
    public static (string? Prompt, string? Problem) WithBrief(FleetRoleLaunch? role, string? prompt)
    {
        if (role?.Brief is not { Length: > 0 } brief) { return (prompt, null); }
        var composed = string.IsNullOrEmpty(prompt) ? brief : brief + "\n\n" + prompt;
        return Encoding.UTF8.GetByteCount(composed) > LaunchProtocol.MaxPrompt
            ? (null, $"role brief and prompt together are over {LaunchProtocol.MaxPrompt} bytes")
            : (composed, null);
    }

    public static Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error)
    {
        var (json, bad) = (false, args.Count < 2 || args[0] != "fleet" || args[1] != "roles");
        string? profile = null;
        for (var i = 2; i < args.Count && !bad; i++)
        {
            if (args[i] == "--json" && !json) { json = true; }
            else if (args[i] == "--profile" && profile is null && i + 1 < args.Count) { profile = args[++i]; }
            else { bad = true; }
        }
        if (bad || profile is not null && !Identity.IsValidProfile(profile)) { error.WriteLine("usage: " + Usage); return Task.FromResult(2); }
        var (roles, problem) = Current(Path.Combine(root, profile ?? "default"));
        if (json)
        {
            output.WriteLine(problem is null ? JsonSerializer.Serialize(new { roles }, ProtocolJson.Options)
                : JsonSerializer.Serialize(new { problem }, ProtocolJson.Options));
        }
        else if (problem is not null) { error.WriteLine("role catalog unavailable: " + problem); }
        else
        {
            foreach (var role in roles)
            {
                output.WriteLine($"{role.Name} ({role.Kind}): " + string.Join(", ", role.Models.Select(m =>
                    string.Join('/', new[] { m.Model, m.Effort, m.Context }.Where(s => s is not null)))));
            }
        }
        return Task.FromResult(problem is null ? 0 : 1);
    }
}
