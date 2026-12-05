using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.Quality;

sealed record AlarmWindow([property: JsonRequired] DateTimeOffset FirstSeenAt,
    [property: JsonRequired] DateTimeOffset? LastMergeAt = null,
    [property: JsonRequired] DateTimeOffset? LastWarningAt = null);

interface IAlarmStateStore
{
    T Update<T>(string key, Func<AlarmWindow?, (AlarmWindow State, T Result)> change);
}

sealed class FileAlarmStateStore(string path) : IAlarmStateStore
{
    sealed record Document([property: JsonRequired] int Version,
        [property: JsonRequired] Dictionary<string, AlarmWindow> Windows);

    static void Validate(AlarmWindow? window)
    {
        if (window is null || window.FirstSeenAt == default || window.LastMergeAt == default(DateTimeOffset) ||
            window.LastWarningAt == default(DateTimeOffset))
            throw new InvalidDataException("Invalid alarm window.");
    }

    Document Read(string fullPath)
    {
        try
        {
            var document = JsonSerializer.Deserialize<Document>(File.ReadAllText(fullPath));
            if (document is null || document.Version != 1 || document.Windows is null ||
                document.Windows.Keys.Any(string.IsNullOrWhiteSpace))
                throw new InvalidDataException("Invalid alarm state schema.");
            foreach (var window in document.Windows.Values) Validate(window);
            return document;
        }
        catch (FileNotFoundException) { return new(1, []); }
        catch (JsonException e) { throw new InvalidDataException("Invalid alarm state JSON.", e); }
    }

    public T Update<T>(string key, Func<AlarmWindow?, (AlarmWindow State, T Result)> change)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        // A stable lock file covers read/modify/replace across independent one-shot processes.
        using var lease = new FileStream(fullPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var document = Read(fullPath);
        var next = change(document.Windows.GetValueOrDefault(key));
        Validate(next.State);
        document.Windows[key] = next.State;
        var temporary = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, document);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, fullPath, overwrite: true);
        }
        finally { File.Delete(temporary); }
        return next.Result;
    }
}
