using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Migration;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

public sealed class SessionTitles
{
    const string FileName = "session-titles.json";
    sealed record SavedTitle(string? Text, DateTimeOffset At);
    readonly string path;
    readonly SemaphoreSlim gate = new(1, 1);
    Dictionary<string, SavedTitle> titles;

    public SessionTitles(string folder)
    {
        path = Path.Combine(folder, FileName);
        try { titles = JsonSerializer.Deserialize<Dictionary<string, SavedTitle>>(File.ReadAllBytes(path), ProtocolJson.Options)
            ?? throw new InvalidDataException("session-titles.json must contain session titles"); }
        catch (FileNotFoundException) { titles = new(StringComparer.Ordinal); }
        catch (DirectoryNotFoundException) { titles = new(StringComparer.Ordinal); }
        if (titles.Any(p => string.IsNullOrEmpty(p.Key) || p.Value is null || p.Value.At == default
            || p.Value.Text is { } text && !DisplayTitles.Valid(text)))
        { throw new InvalidDataException("session-titles.json contains an invalid display title"); }
    }

    public (string? Text, DateTimeOffset At)? Get(string id) =>
        Volatile.Read(ref titles).TryGetValue(id, out var saved) ? (saved.Text, saved.At) : null;

    public async Task<object> SetAsync(ISessionSource source, JsonElement data, TimeProvider time)
    {
        if (data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String
            || id.GetString() is not { Length: > 0 and <= 256 } key
            || !data.TryGetProperty("title", out var title) || title.ValueKind != JsonValueKind.String)
        { throw new ArgumentException("Choose a session and enter a name, then try renaming it again."); }
        var raw = title.GetString()!;
        var text = raw.Trim();
        if (text.Length > 0 && (!DisplayTitles.Valid(raw) || !DisplayTitles.Valid(text)))
        { throw new ArgumentException("Use 1 to 120 plain-text characters without controls or invisible characters, or leave the name blank to clear it."); }
        await gate.WaitAsync();
        try
        {
            var session = source.Get(key) ?? throw new ArgumentException("This session is no longer listed. Refresh the session list and choose a current session to rename.");
            var at = time.GetUtcNow();
            if (at <= session.UpdatedAt) { at = session.UpdatedAt.AddMilliseconds(1); }
            var saved = new SavedTitle(text.Length == 0 ? null : text, at);
            var next = new Dictionary<string, SavedTitle>(titles, StringComparer.Ordinal) { [session.Id] = saved };
            DurableFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(next, ProtocolJson.Options));
            Volatile.Write(ref titles, next);
            await source.DisplayTitleChangedAsync(session.Id);
            return new Dictionary<string, object?> { ["id"] = session.Id, ["displayTitle"] = saved.Text };
        }
        finally { gate.Release(); }
    }
}
