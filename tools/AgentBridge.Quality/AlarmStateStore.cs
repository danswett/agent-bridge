using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace AgentBridge.Quality;

sealed record AlarmWindow([property: JsonRequired] DateTimeOffset FirstSeenAt,
    [property: JsonRequired] DateTimeOffset? LastMergeAt = null,
    [property: JsonRequired] DateTimeOffset? LastWarningAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Inactive = false);

interface IAlarmStateStore
{
    T Update<T>(string key, Func<AlarmWindow?, (AlarmWindow? State, T Result)> change);
}

sealed class FileAlarmStateStore(string path, Action<string, string>? replace = null,
    Action<string>? commitDirectory = null) : IAlarmStateStore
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

    public T Update<T>(string key, Func<AlarmWindow?, (AlarmWindow? State, T Result)> change)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(directory);
        // A stable lock file covers read/modify/replace across independent one-shot processes.
        using var lease = new FileStream(fullPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var document = Read(fullPath);
        var next = change(document.Windows.GetValueOrDefault(key));
        // Null requests no write, so observing an unseen ineligible head cannot grow the store.
        if (next.State is null) return next.Result;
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
            (replace ?? DurableReplace)(temporary, fullPath);
        }
        finally { File.Delete(temporary); }
        // Existing is not durable: a failed or racing run may have created these directories without committing
        // their links, so every ancestor entry is committed before the warning claim is returned.
        for (var child = directory; Path.GetDirectoryName(child) is { } parent; child = parent)
            (commitDirectory ?? CommitDirectory)(parent);
        return next.Result;
    }

    // Flushing the temporary file does not commit the rename: after a power loss the directory can still
    // hold the previous state, so a returned Warn:true could be claimed again inside its window (#5857).
    static void DurableReplace(string source, string destination)
    {
        if (OperatingSystem.IsWindows())
        {
            const uint replaceExisting = 1, writeThrough = 8;
            if (!MoveFileEx(source, destination, replaceExisting | writeThrough))
                throw new IOException("Alarm state replace failed.", new Win32Exception(Marshal.GetLastPInvokeError()));
            return;
        }
        File.Move(source, destination, overwrite: true);
        CommitDirectory(Path.GetDirectoryName(destination)!);
    }

    // NTFS journals directory metadata and the write-through replace flushes that log in order; Unix needs fsync.
    static void CommitDirectory(string directory)
    {
        if (OperatingSystem.IsWindows()) return;
        using var handle = new SafeFileHandle((nint)OpenUnix(directory, 0), ownsHandle: true);
        // macOS fsync leaves the rename in the drive cache; F_FULLFSYNC (51) flushes it to media.
        if (handle.IsInvalid || (OperatingSystem.IsMacOS() ? FullFsync(handle, 51) : Fsync(handle)) != 0)
            throw new IOException("Alarm state directory commit failed.", new Win32Exception(Marshal.GetLastPInvokeError()));
    }

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool MoveFileEx(string source, string destination, uint flags);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    static extern int OpenUnix(string path, int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    static extern int Fsync(SafeFileHandle handle);

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    static extern int FullFsync(SafeFileHandle handle, int command);
}
