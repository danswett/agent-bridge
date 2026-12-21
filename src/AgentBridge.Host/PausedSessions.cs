using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Migration;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// The sessions this host paused (session.pause, Pauses): their agent process ended, the session kept to resume with
// session.launch and resume set. A paused session that is live again (resumed here, or by hand) loses its mark.
public sealed class PausedSessions
{
    const string FileName = "paused-sessions.json";
    readonly string path;
    readonly ISessionSource source;
    readonly Action<string>? log;
    readonly Lock gate = new();
    IReadOnlyList<PausedSession> paused;

    public PausedSessions(string folder, ISessionSource source, Action<string>? log = null)
    {
        path = Path.Combine(folder, FileName);
        this.source = source; this.log = log;
        try
        {
            paused = JsonSerializer.Deserialize<PausedSession[]>(File.ReadAllBytes(path), ProtocolJson.Options) is { } read
                && read.All(p => p is { Id.Length: > 0 and <= 256 } && p.PausedAt != default) ? read : [];
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            if (e is not (FileNotFoundException or DirectoryNotFoundException)) { log?.Invoke($"paused sessions: {FileName} unreadable, starting with none ({e.GetType().Name})"); }
            paused = [];
        }
        source.Changed += (_, _) => DropLive();
        DropLive();
    }

    public PausedList List() => new([.. Volatile.Read(ref paused).Where(p => source.Get(p.Id) is null)]);

    public void Add(Session session, DateTimeOffset at)
    {
        var mark = new PausedSession { Id = session.Id, Agent = session.Agent, Title = session.DisplayTitle ?? session.Title, Cwd = session.Cwd, PausedAt = at };
        lock (gate) { Save([mark, .. paused.Where(p => p.Id != session.Id).Take(Pauses.MaxPaused - 1)]); }
    }

    void DropLive()
    {
        lock (gate)
        {
            if (paused.Any(p => source.Get(p.Id) is not null)) { Save([.. paused.Where(p => source.Get(p.Id) is null)]); }
        }
    }

    void Save(IReadOnlyList<PausedSession> next)
    {
        // Kept in memory when the file can't be written: the session has already ended, and the mark is only a list.
        try { DurableFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(next, ProtocolJson.Options)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log?.Invoke($"paused sessions: {FileName} not saved ({e.GetType().Name})"); }
        finally { Volatile.Write(ref paused, next); }
    }
}
