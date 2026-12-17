using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AgentBridge.App.Core;

// U8b of #6640 (no-restart-update-architecture.md section 4): a running installed app's lease, app-leases/<pid>-<start
// ticks>.json in the install root, naming the release it runs. Written once the app holds its profile and removed when it
// closes; one left by an app that ended without closing is ignored, because its process no longer runs, and removed.
public sealed partial class AppLease : IDisposable
{
    public const string Folder = "app-leases";
    sealed record Lease([property: JsonPropertyName("version")] string Version);
    static readonly JsonSerializerOptions Json = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true,
    };
    readonly string path;
    AppLease(string path) => this.path = path;

    // This process's lease in the install its app folder belongs to; null outside an install (a development copy).
    public static AppLease? Take(string appFolder, string version)
    {
        if (SlotEntry.RootForPayload(appFolder) is not { } root) { return null; }
        using var me = Process.GetCurrentProcess();
        return Write(root, me.Id, me.StartTime.ToUniversalTime().Ticks, version);
    }

    internal static AppLease Write(string root, int pid, long started, string version)
    {
        var folder = Path.Combine(Path.GetFullPath(root), Folder);
        SlotPointer.NoLinks(folder);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"{pid}-{started}.json");
        SlotFloor.WriteAtomic(path, JsonSerializer.SerializeToUtf8Bytes(new Lease(version), Json));
        return new(path);
    }

    public void Dispose()
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Trace.TraceWarning("App lease not removed: {0}", e.Message); }
    }

    [GeneratedRegex(@"\A([0-9]{1,10})-([0-9]{1,19})\.json\z")]
    private static partial Regex Name();

    // The release of each app whose lease names a process that may still run (running: unreadable is running). A lease
    // such an app holds that cannot be read throws InvalidDataException.
    public static IReadOnlyList<string> LiveVersions(string root, Func<int, long, bool> running)
    {
        var folder = Path.Combine(Path.GetFullPath(root), Folder);
        SlotPointer.NoLinks(folder);
        if (!Directory.Exists(folder)) { return []; }
        var versions = new List<string>();
        foreach (var path in Directory.EnumerateFiles(folder))
        {
            if (Name().Match(Path.GetFileName(path)) is not { Success: true } match
                || !int.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
                || !long.TryParse(match.Groups[2].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var started)) { continue; }
            if (!running(pid, started))
            {
                try { File.Delete(path); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                continue;
            }
            // One whose app closed since it was listed is gone, as that app is.
            try { versions.Add(Read(path)); }
            catch (FileNotFoundException) { }
        }
        return versions;
    }

    static string Read(string path)
    {
        SlotPointer.NoLinks(path);
        byte[] bytes;
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            if (file.Length is <= 0 or > 1024) { throw new InvalidDataException("Invalid app lease size."); }
            bytes = new byte[file.Length];
            file.ReadExactly(bytes);
        }
        try { return JsonSerializer.Deserialize<Lease>(bytes, Json) is { Version.Length: > 0 } lease ? lease.Version : throw new InvalidDataException("Damaged app lease."); }
        catch (JsonException e) { throw new InvalidDataException("Damaged app lease.", e); }
    }
}
