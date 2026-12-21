using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using AgentBridge.Roster;

namespace AgentBridge.Host.Fleet;

// #8951 R4c-2: the person's host-local lifecycle policy, lifecycle-policy.json in the host folder: {"id", "classes"?: {class:
// {"protected", "keepAlive"}}}. Only a person writes it; no config command or agent tool does. It is read for each publish, and a
// missing file or one that does not read cleanly publishes no lifecycle group, which readers take as unknown, never unprotected.
// ProtectedIds: the reaper's keep list; null when it could not be read, which publishes every session protected.
public sealed record FleetLifecyclePolicy(string Ref, IReadOnlyList<string>? ProtectedIds, IReadOnlyDictionary<string, (bool Protected, bool KeepAlive)>? Classes)
{
    public const string FileName = "lifecycle-policy.json";

    // A manual session, including one whose launcher claimed nothing, stays protected whatever the file says.
    static readonly Dictionary<string, (bool Protected, bool KeepAlive)> Defaults = new(StringComparer.Ordinal)
    {
        ["persistent"] = (true, true), ["manual"] = (true, false), ["reviewer-once"] = (false, false), ["builder-assignment"] = (false, false),
    };

    public static FleetLifecyclePolicy? Load(string folder, IReadOnlyList<string>? protectedIds)
    {
        try
        {
            var bytes = File.ReadAllBytes(Path.Combine(folder, FileName));
            if (bytes.Length > 4096) { return null; }
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (!Closed(root, ["id", "classes"]) || !root.TryGetProperty("id", out var idValue) || idValue.GetString() is not { Length: >= 1 and <= 64 } id
                || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            { return null; }
            var classes = new Dictionary<string, (bool Protected, bool KeepAlive)>(StringComparer.Ordinal);
            if (root.TryGetProperty("classes", out var set))
            {
                if (!Closed(set, LaunchProtocol.LifecycleClasses)) { return null; }
                foreach (var c in set.EnumerateObject())
                {
                    if (!Closed(c.Value, ["protected", "keepAlive"]) || !Flag(c.Value, "protected", out var kept) || !Flag(c.Value, "keepAlive", out var alive)
                        || c.Name == LaunchProtocol.ManualLifecycle && !kept)
                    { return null; }
                    classes[c.Name] = (kept, alive);
                }
            }
            return new($"{id}-{Convert.ToHexStringLower(SHA256.HashData(bytes))[..12]}", protectedIds, classes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return null; }
    }

    public RosterLifecycle Apply(string session, LaunchLifecycle recorded)
    {
        var (kept, alive) = Classes?.TryGetValue(recorded.Class, out var set) == true ? set : Defaults[recorded.Class];
        kept |= ProtectedIds?.Contains(session, StringComparer.OrdinalIgnoreCase) != false;
        return new(recorded.Class, Ref, kept, alive, recorded.EndWhenIdle);
    }

    // An object with no repeated member and none outside the allowed set.
    static bool Closed(JsonElement e, IReadOnlyCollection<string> allowed) => e.ValueKind == JsonValueKind.Object
        && e.EnumerateObject().GroupBy(p => p.Name).All(g => g.Count() == 1 && allowed.Contains(g.Key));

    static bool Flag(JsonElement e, string name, out bool value)
    {
        value = e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        return e.TryGetProperty(name, out v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False;
    }
}