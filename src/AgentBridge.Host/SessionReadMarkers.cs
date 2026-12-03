using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Staging;

namespace AgentBridge.Host;

public sealed class SessionReadMarkers : IDisposable
{
    public const int MaxMarkers = 1500;
    static readonly JsonSerializerOptions Json = new() { AllowDuplicateProperties = false, MaxDepth = 8 };
    readonly object gate = new();
    readonly string path;
    readonly ISessionSource source;
    readonly Func<string?> account;
    readonly Action<string> log;
    string? bound;
    Dictionary<string, int> markers = new(StringComparer.Ordinal);
    sealed record Saved(int Version, string Account, Dictionary<string, int> Markers);

    public SessionReadMarkers(string path, ISessionSource source, Func<string?> account, Action<string> log)
    {
        this.path = path; this.source = source; this.account = account; this.log = log;
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length > 1024 * 1024) { throw new JsonException("marker store exceeds its byte bound"); }
            var saved = JsonSerializer.Deserialize<Saved>(file, Json);
            if (saved is not { Version: 1, Account.Length: > 0, Markers: { } values } || values.Count > MaxMarkers
                || values.Any(p => p.Key.Length is 0 or > 256 || p.Value < 0))
            { throw new JsonException("invalid marker store"); }
            bound = saved.Account; markers = new(values, StringComparer.Ordinal);
            if (source.Held is null) { foreach (var id in markers.Keys.Where(id => source.Get(id) is null).ToArray()) { markers.Remove(id); } }
        }
        catch (FileNotFoundException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        { log($"read markers unavailable ({e.GetType().Name}); notifications remain enabled"); }
        source.Changed += Changed;
    }

    void Bind()
    {
        var current = account();
        if (bound == current) { return; }
        markers.Clear(); bound = current;
    }

    public int? Get(string session)
    {
        lock (gate)
        {
            Bind();
            return markers.TryGetValue(session, out var turn) && source.Get(session)?.Activity.TurnCount >= turn ? turn : null;
        }
    }

    public int Mark(string session, int turn, Func<bool> admitted)
    {
        lock (gate)
        {
            Bind();
            if (!admitted() || string.IsNullOrEmpty(bound)) { throw new InvalidOperationException("marking read requires a current paired person"); }
            if (session.Length is 0 or > 256 || turn < 0 || source.Get(session)?.Activity.TurnCount is not { } latest || turn > latest)
            { throw new ArgumentException("markRead needs an own session and an issued main-agent turn"); }
            if (markers.TryGetValue(session, out var previous) && turn <= previous) { return previous; }
            if (!markers.ContainsKey(session) && markers.Count >= MaxMarkers) { throw new InvalidOperationException("read marker store is full"); }
            var next = new Dictionary<string, int>(markers, StringComparer.Ordinal) { [session] = turn };
            Save(next, admitted); markers = next;
            return turn;
        }
    }

    void Changed(object? sender, SessionChange change)
    {
        if (change.Kind != SessionChangeKind.Removed) { return; }
        lock (gate)
        {
            Bind();
            if (!markers.Remove(change.Id)) { return; }
            try { Save(markers); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { log($"read marker pruning not durable ({e.GetType().Name})"); }
        }
    }

    void Save(Dictionary<string, int> next, Func<bool>? admitted = null)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = PrivateFolder.CreateNew(temp))
            {
                JsonSerializer.Serialize(file, new Saved(1, bound!, next), Json);
                if (file.Position > 1024 * 1024) { throw new IOException("read marker store exceeds its byte bound"); }
                file.Flush(true);
            }
            if (admitted?.Invoke() == false) { throw new InvalidOperationException("the paired person admission expired before commit"); }
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) { File.Delete(temp); } }
    }

    public void Dispose() => source.Changed -= Changed;
}
