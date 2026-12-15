using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Migration;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

// Host-owned display names, never populated from agent homes or session titles.
public sealed class FleetNames
{
    public const string Op = "session.rename";
    public const string FileName = "fleet-names.json";
    readonly string path;
    readonly object gate = new();
    Dictionary<string, string> names;
    readonly FleetNameIndex<string> index = new();
    readonly HashSet<string> edited = new(StringComparer.Ordinal);
    // Signal-only handlers: commits notify under the store gate.
    public event Action? Committed;
    // The session whose name a commit changed; signal-only too.
    public event Action<string>? Renamed;

    public FleetNames(string folder)
    {
        path = Path.Combine(folder, FileName);
        names = Load(path);
        foreach (var (id, name) in names) { index.Add(name, id); }
    }

    public string? Get(string id) { lock (gate) { return names.GetValueOrDefault(id); } }

    // The name a session is published under: its fleet name, else the title a person gave it (owner P0, Dec 13 19:05), each only
    // when it is a valid name. One rule for the publisher and the launch duplicate check.
    public static string? Published(string? fleetName, string? namedTitle)
    {
        var name = fleetName?.Trim();
        if (name is not null && IsValidName(name)) { return name; }
        var title = namedTitle?.Trim();
        return title is not null && IsValidName(title) ? title : null;
    }

    internal IReadOnlyList<string> Find(ISessionSource source, string name)
    {
        // Retain saved labels for resume, but probe only this key's live candidates.
        lock (gate) { return index.Find(name).Where(id => source.Get(id) is not null).ToArray(); }
    }

    internal bool TryNameNew(ISessionSource source, string id, string name)
    {
        lock (gate)
        {
            if (names.ContainsKey(id) || edited.Contains(id)) { return false; }
            Rename(source, JsonSerializer.SerializeToElement(new { id, name }));
            return true;
        }
    }

    public object Rename(ISessionSource source, JsonElement data)
    {
        var (id, value) = Validate(source, data);
        lock (gate)
        {
            var next = new Dictionary<string, string>(names, StringComparer.Ordinal);
            if (value.Length == 0) { next.Remove(id); }
            else { next[id] = value; }
            // Publish the in-memory change only after the durable replacement succeeds.
            DurableFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(next, ProtocolJson.Options));
            if (names.TryGetValue(id, out var previous)) { index.Remove(previous, id); }
            if (value.Length > 0) { index.Add(value, id); }
            names = next;
            // A clear must also fence any initial label still waiting on registration.
            edited.Add(id);
            Committed?.Invoke();
            Renamed?.Invoke(id);
        }
        return new { id, name = value };
    }

    internal static (string Id, string Name) Validate(ISessionSource source, JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(id.GetString())
            || !data.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException("session.rename needs an id and name");
        }
        var session = source.Get(id.GetString()!) ?? throw new ArgumentException("session.rename: session is not listed");
        return (session.Id, Normalize(name.GetString()!));
    }

    static string Normalize(string name)
    {
        var value = name.Trim();
        if (value.Length > 0 && !IsValidName(value))
        {
            throw new ArgumentException("session.rename name must be 1 to 64 of A-Za-z0-9 space _.+()-; empty clears it");
        }
        return value;
    }

    internal static bool IsValidName(string value) => value.Length is > 0 and <= 64
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '_' or '.' or '+' or '(' or ')' or '-');

    static Dictionary<string, string> Load(string path)
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(path); }
        catch (FileNotFoundException) { return new(StringComparer.Ordinal); }
        catch (DirectoryNotFoundException) { return new(StringComparer.Ordinal); }
        var saved = JsonSerializer.Deserialize<Dictionary<string, string>>(bytes)
            ?? throw new InvalidDataException("fleet-names.json must contain a session-id-to-name object");
        foreach (var (id, name) in saved)
        {
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name) || name != Normalize(name))
            {
                throw new InvalidDataException("fleet-names.json contains an invalid fleet-name setting");
            }
        }
        return saved;
    }
}
