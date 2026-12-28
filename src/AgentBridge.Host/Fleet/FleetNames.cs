using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Migration;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

public sealed record NameSource(string Name, string By, long Revision);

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

    public const string SourcesFileName = "fleet-name-sources.json";
    public const int MaxSources = 4096;

    public FleetNames(string folder, TimeProvider? time = null, Action<string>? log = null, int bound = MaxSources)
    {
        path = Path.Combine(folder, FileName);
        names = Load(path);
        foreach (var (id, name) in names) { index.Add(name, id); }
    }

    public string? Get(string id) { lock (gate) { return names.GetValueOrDefault(id); } }

    public bool SourcesUsable => true;
    public long Dropped => 0;
    public NameSource? Source(string id) => null;

    // SessionSource.FleetTitle: a headless (inbox-owned) session's fleet name, its title, since its ACP Copilot takes no --name; a
    // session a console Copilot runs keeps its own title (the fleet name is host state, not a title). Ownership is asked only of a
    // session with a fleet name, every pass until it is inbox-owned and then kept: a session the inbox owns stays its (inbox-contract §6).
    public Func<string, string?> HeadlessTitle(Func<string, bool> inboxOwns)
    {
        var owned = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        return id =>
        {
            if (Get(id) is not { } name) { return null; }
            if (owned.ContainsKey(id)) { return name; }
            if (!inboxOwns(id)) { return null; }
            owned.TryAdd(id, true);
            return name;
        };
    }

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
        string named;
        lock (gate)
        {
            if (names.ContainsKey(id) || edited.Contains(id)) { return false; }
            named = Commit(source, JsonSerializer.SerializeToElement(new { id, name })).Id;
        }
        Shown(source, named);
        return true;
    }

    public object Rename(ISessionSource source, JsonElement data)
    {
        var (id, value) = Commit(source, data);
        Shown(source, id);
        return new { id, name = value };
    }

    // The session's title follows its fleet name (SessionSource.FleetTitle): shown again, outside the store gate.
    static void Shown(ISessionSource source, string id)
    {
        try { _ = source.DisplayTitleChangedAsync(id).ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted); }
        catch (NotSupportedException) { }
    }

    (string Id, string Name) Commit(ISessionSource source, JsonElement data)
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
        }
        return (id, value);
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
