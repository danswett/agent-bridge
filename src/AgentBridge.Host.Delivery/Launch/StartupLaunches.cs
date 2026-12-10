using System.ComponentModel;
using System.Text.Json;
using AgentBridge.Host.Delivery.Staging;

namespace AgentBridge.Host.Delivery.Launch;

public enum StartupExit { AbortUnverified, NoProcess, Exited, Aborted, Kept, ExitedUnknownCause }
public readonly record struct StartupSafety(bool? QuestionPending, bool? TurnStarted)
{
    public bool CanAbort => QuestionPending == false && TurnStarted == false;
}
public interface IStartupProcessTree : IDisposable
{
    bool Matches(Started started);
    uint? ActiveProcesses();
    bool Terminate();
}

// Separate from discovery and registered provenance; no prompt, credential or session id.
public sealed class StartupLaunches(string folder, Func<Started, IStartupProcessTree?>? open = null, Action<string>? log = null) : IDisposable
{
    sealed record Entry(int Version, Started? Process, StartupExit? Exit = null, bool StopRequested = false, bool StopConfirmed = false);
    readonly Lock gate = new();
    readonly Dictionary<Guid, IStartupProcessTree> held = [];
    readonly Func<Started, IStartupProcessTree?> opener = open ?? (p => OperatingSystem.IsWindows() ? WindowsStartupTree.Open(p) : null);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static bool Valid(Started p) => p.ProcessId > 0 && p.StartedAt != default
        && p.Tree is { } name && name.StartsWith("Local\\AgentBridge.Startup.", StringComparison.Ordinal)
        && Guid.TryParseExact(name["Local\\AgentBridge.Startup.".Length..], "N", out _);

    public Started? Identity(Guid request) { lock (gate) { return Read(request)?.Process; } }

    public void Capture(Guid request, Started process)
    {
        lock (gate)
        {
            if (!Valid(process)) { throw new IOException("startup tree identity is unavailable"); }
            var tree = opener(process);
            try
            {
                if (tree?.Matches(process) != true) { throw new IOException("startup tree ownership is unverified"); }
                Write(request, new(1, process), replace: false);
                held.Add(request, tree);
            }
            catch { tree?.Dispose(); throw; }
        }
    }

    // Called only for the starter's positive, pre-creation failure proof.
    public void NoProcess(Guid request) { lock (gate) { Write(request, new(1, null, StartupExit.NoProcess), replace: false); } }
    public StartupExit Observe(Guid request) => Check(request, null);
    public StartupExit Abort(Guid request, Func<StartupSafety> freshSafety) => Check(request, freshSafety);
    public void ReleaseHandle(Guid request) { lock (gate) { if (held.Remove(request, out var tree)) { tree.Dispose(); } } }

    StartupExit Check(Guid request, Func<StartupSafety>? safety)
    {
        lock (gate)
        {
            try
            {
                var entry = Read(request);
                if (entry?.Exit is { } proof) { return proof; }
                if (entry?.Process is not { } process) { return StartupExit.AbortUnverified; }
                if (safety is not null && !safety().CanAbort) { return StartupExit.Kept; }
                if (!held.TryGetValue(request, out var tree))
                {
                    tree = opener(process);
                    if (tree is null) { return StartupExit.AbortUnverified; }
                    held.Add(request, tree);
                }
                if (!tree.Matches(process) || tree.ActiveProcesses() is not { } active) { return StartupExit.AbortUnverified; }
                if (active != 0)
                {
                    if (safety is null) { return StartupExit.Kept; }
                    Write(request, entry with { StopRequested = true }, replace: true);
                    var allowed = false;
                    try { allowed = safety().CanAbort; }
                    finally { if (!allowed) { Write(request, entry, replace: true); } }
                    if (!allowed) { return StartupExit.Kept; }
                    entry = entry with { StopRequested = true };
                    if (!tree.Terminate()) { return StartupExit.AbortUnverified; }
                    entry = entry with { StopConfirmed = true };
                    Write(request, entry, replace: true);
                    if (tree.ActiveProcesses() != 0) { return StartupExit.AbortUnverified; }
                }
                var outcome = entry.StopConfirmed ? StartupExit.Aborted
                    : entry.StopRequested ? StartupExit.ExitedUnknownCause : StartupExit.Exited;
                Write(request, entry with { Exit = outcome }, replace: true);
                ReleaseHandle(request);
                return outcome;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or Win32Exception)
            { log?.Invoke($"startup tree: abort-unverified ({e.GetType().Name})"); return StartupExit.AbortUnverified; }
        }
    }

    string PathFor(Guid request) => request != Guid.Empty ? Path.Combine(folder, request.ToString("N") + ".json") : throw new ArgumentException("empty startup request");
    Entry? Read(Guid request)
    {
        var path = PathFor(request);
        if (!File.Exists(path)) { return null; }
        using var stream = File.OpenRead(path);
        if (stream.Length > 4096 || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)
            || new DirectoryInfo(folder).Attributes.HasFlag(FileAttributes.ReparsePoint) || !PrivateFolder.IsPrivate(folder))
        { throw new IOException("startup record is not private or bounded"); }
        var entry = JsonSerializer.Deserialize<Entry>(stream, Json);
        if (entry is not { Version: 1 } || (entry.Process is null ? entry.Exit != StartupExit.NoProcess
            : !Valid(entry.Process) || entry.Exit is not (null or StartupExit.Exited or StartupExit.Aborted or StartupExit.ExitedUnknownCause)))
        { throw new IOException("invalid startup record"); }
        return entry;
    }
    void Write(Guid request, Entry entry, bool replace)
    {
        PrivateFolder.Ensure(folder, "startup identity folder", "no startup identity is committed");
        var path = PathFor(request);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = PrivateFolder.CreateNew(temp)) { stream.Write(JsonSerializer.SerializeToUtf8Bytes(entry, Json)); stream.Flush(true); }
            File.Move(temp, path, overwrite: replace);
        }
        finally { if (File.Exists(temp)) { File.Delete(temp); } }
    }
    public void Dispose() { lock (gate) { foreach (var tree in held.Values) { tree.Dispose(); } held.Clear(); } }
}
