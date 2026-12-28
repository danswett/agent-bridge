using System.Globalization;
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
    public const string Person = "person";
    public const string Launcher = "launcher";
    const string SourcesSchema = "agent-bridge.fleet-name-sources/v1";
    const long MaxRevision = 9007199254740991;
    static readonly TimeSpan Skew = TimeSpan.FromMinutes(5);
    static readonly JsonSerializerOptions SourceJson = new(JsonSerializerDefaults.Web);

    // #4971 R3b-2: who set each name ("" a person's clear) at a monotonic revision, beside fleet-names.json so an older host still
    // reads that file unchanged. A name is described only while the two agree. An unusable sidecar describes nothing, is never
    // overwritten and refuses launcher names, since it may hold a person's clear. At most `bound` entries: launcher entries go
    // first, then the oldest, each counted.
    sealed record SourceEntry(string Name, string By, long Revision, string WrittenAt);
    sealed record SavedSources(string? Schema, long Dropped, Dictionary<string, SourceEntry>? Entries);
    readonly string sourcesPath;
    readonly TimeProvider time;
    readonly int bound;
    Dictionary<string, SourceEntry> sources;
    long dropped;

    public FleetNames(string folder, TimeProvider? time = null, Action<string>? log = null, int bound = MaxSources)
    {
        path = Path.Combine(folder, FileName);
        names = Load(path);
        foreach (var (id, name) in names) { index.Add(name, id); }
        sourcesPath = Path.Combine(folder, SourcesFileName);
        this.time = time ?? TimeProvider.System;
        this.bound = bound;
        var loaded = LoadSources(sourcesPath, this.time.GetUtcNow());
        if (loaded is null) { log?.Invoke(SourcesFileName + " was not usable; no fleet name is described and the file is kept"); }
        SourcesUsable = loaded is not null;
        (sources, dropped) = loaded ?? (new(StringComparer.Ordinal), 0);
    }

    public string? Get(string id) { lock (gate) { return names.GetValueOrDefault(id); } }

    public bool SourcesUsable { get; }

    public long Dropped { get { lock (gate) { return dropped; } } }

    // The name's source while the sidecar and the names file agree; a clear only while the id has no name.
    public NameSource? Source(string id)
    {
        lock (gate)
        {
            if (!SourcesUsable || !sources.TryGetValue(id, out var e)) { return null; }
            var held = names.GetValueOrDefault(id);
            return (e.Name.Length == 0 ? held is null : held == e.Name) ? new(e.Name, e.By, e.Revision) : null;
        }
    }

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
            // Any recorded source fences it, so a person's clear, even one saved before a restart, is never undone.
            if (!SourcesUsable || names.ContainsKey(id) || edited.Contains(id) || sources.ContainsKey(id)) { return false; }
            named = Commit(source, JsonSerializer.SerializeToElement(new { id, name }), Launcher).Id;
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

    (string Id, string Name) Commit(ISessionSource source, JsonElement data, string by = Person)
    {
        var (id, value) = Validate(source, data);
        lock (gate)
        {
            // The source first: if the names write then fails, the two disagree and describe nothing, and a person's entry still fences.
            if (SourcesUsable) { WriteSource(id, value, by); }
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

    // FleetAssignments' revision rule: after every held revision and at least the write time in microseconds.
    void WriteSource(string id, string name, string by)
    {
        var now = time.GetUtcNow();
        var revision = Math.Max(sources.Values.Select(e => e.Revision).DefaultIfEmpty(0).Max() + 1, now.ToUnixTimeMilliseconds() * 1000);
        if (revision > MaxRevision) { throw new InvalidDataException(SourcesFileName + " revision is exhausted"); }
        var next = new Dictionary<string, SourceEntry>(sources, StringComparer.Ordinal)
        { [id] = new(name, by, revision, now.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)) };
        var old = next.Where(e => e.Key != id).OrderBy(e => e.Value.By == Person).ThenBy(e => e.Value.Revision).Take(next.Count - bound).ToList();
        foreach (var e in old) { next.Remove(e.Key); }
        var nextDropped = dropped + old.Count;
        DurableFile.Write(sourcesPath, JsonSerializer.SerializeToUtf8Bytes(new SavedSources(SourcesSchema, nextDropped, next), SourceJson));
        (sources, dropped) = (next, nextDropped);
    }

    // Null when unreadable, malformed, another schema or written in the future: no name is described, never a wrong one.
    static (Dictionary<string, SourceEntry>, long)? LoadSources(string path, DateTimeOffset now)
    {
        SavedSources? saved;
        try { saved = JsonSerializer.Deserialize<SavedSources>(File.ReadAllBytes(path), SourceJson); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return (new(StringComparer.Ordinal), 0); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return null; }
        if (saved is not { Schema: SourcesSchema, Dropped: >= 0, Entries: { } loaded }) { return null; }
        foreach (var (id, e) in loaded)
        {
            // Only a person clears; a launcher only names.
            if (string.IsNullOrEmpty(id) || e is not { Name: { } name, By: Person or Launcher } || e.Revision is <= 0 or > MaxRevision
                || (name.Length > 0 ? !IsValidName(name) || name != name.Trim() : e.By != Person)
                || !DateTimeOffset.TryParseExact(e.WrittenAt, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
                || at > now + Skew)
            { return null; }
        }
        return (new(loaded, StringComparer.Ordinal), saved.Dropped);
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
