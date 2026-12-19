using System.Globalization;
using System.Text.Json;

namespace AgentBridge.Host.Core.Switches;

// One measured switch (#8398): a host stop/start, or the app window closing and coming back. Whoever goes away writes
// the record and whoever comes back completes it, across the process boundary, in the profile's data folder. The only
// timings before this were three stopwatch cycles on one machine, so nothing could be judged against "away under 5 s".
// It is a measurement and nothing else: a missing, older, damaged or oversized record is "no measurement", and a write
// that fails is swallowed. Nothing reads it to decide anything.

// When a phase happened. Run and Mono name the process that saw it and its monotonic clock (ms): two marks of one run
// are compared on that clock; marks of different processes only by wall clock.
public sealed record SwitchMark(DateTimeOffset At, string? Run = null, long? Mono = null);

public sealed record SwitchEntry
{
    public int V { get; init; } = SwitchRecord.Version;
    public string Kind { get; init; } = SwitchRecord.Host;
    // update, restart, heal, stop, crash, or unknown (nobody said: a kill, a reboot, a first start).
    public string Cause { get; init; } = "unknown";
    public string? By { get; init; }
    public string? From { get; init; }
    public string? To { get; init; }
    public string? Layout { get; init; }
    public string? Arch { get; init; }
    public int? KeepersBefore { get; init; }
    public int? Keepers { get; init; }
    public int? SessionsBefore { get; init; }
    public int? Sessions { get; init; }
    // The host completing this record (its start time is the started mark): while it runs, nobody else replaces the record.
    public int? Pid { get; init; }
    // The exit code of a host the launcher saw crash on the way: beside who asked and why, never instead of it.
    public string? Crash { get; init; }
    public IReadOnlyDictionary<string, SwitchMark> Marks { get; init; } = new Dictionary<string, SwitchMark>();

    public bool Has(string phase) => Marks.ContainsKey(phase);
    public SwitchEntry With(string phase, SwitchMark mark) => this with { Marks = new Dictionary<string, SwitchMark>(Marks) { [phase] = mark } };
    // A departure nobody has come back from yet, as it was recorded: also one whose next host started and never got as
    // far as serving (stopped while starting, crashed, killed), which must not restart the clock. A host is back only
    // with both its pipe listening and its stores open, as Summarize counts it. Null otherwise.
    public SwitchEntry? Unfinished() => !Has(SwitchRecord.Closed) || (Kind == SwitchRecord.Window ? Has(SwitchRecord.Shown) : Has(SwitchRecord.Stores) && Has(SwitchRecord.Pipe)) ? null : this with
    {
        To = null, Layout = null, Arch = null, Pid = null,
        Marks = Marks.Where(m => m.Key is SwitchRecord.Asked or SwitchRecord.Closed or SwitchRecord.Exited).ToDictionary(m => m.Key, m => m.Value),
    };
}

// Away: the old host stopped accepting work, to the new one's pipe listening and stores open. Relay: the same start, to
// the relay connected. Gone: the old window closed, to the new one usable. Null where a phase is missing or unknown.
public sealed record SwitchSummary(TimeSpan? Away, TimeSpan? Relay, TimeSpan? Gone, string Line);

// Where a record is kept. Every call may block or throw: HostSwitch and WindowSwitch only ever call it behind their callers.
public interface ISwitchStore
{
    SwitchEntry? Read();
    void Write(SwitchEntry entry);
    void Append(SwitchEntry entry);
}

public sealed class SwitchFile(string path) : ISwitchStore
{
    public SwitchEntry? Read() => SwitchRecord.Read(path);
    public void Write(SwitchEntry entry) => SwitchRecord.Write(path, entry);
    public void Append(SwitchEntry entry) => SwitchRecord.Append(path, entry);
}

public static class SwitchRecord
{
    public const int Version = 1, MaxBytes = 16 * 1024, HistoryMax = 50;
    public const string Host = "host", Window = "window", HostFile = "switch-host.json", WindowFile = "switch-window.json";
    public const string Asked = "asked", Closed = "closed", Exited = "exited", Started = "started", Pipe = "pipe", Stores = "stores",
        Relay = "relay", FirstKeeper = "keeper1", KeepersBack = "keepers", Shown = "shown";

    // This process, in every mark it makes.
    public static readonly string ThisRun = Guid.NewGuid().ToString("N")[..12];
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    public static string HistoryFile(string file) => Path.ChangeExtension(file, null) + "-history.json";

    public static SwitchMark Now(TimeProvider time, string? run = null) => new(time.GetUtcNow(), run ?? ThisRun, (long)time.GetElapsedTime(0).TotalMilliseconds);

    public static SwitchEntry? Read(string path) => ReadAs<SwitchEntry>(path, MaxBytes) is { V: Version, Marks: not null, Kind: not null, Cause: not null } e
        && e.Marks.Values.All(m => m is { At.Year: > 2000 }) ? e : null;

    public static IReadOnlyList<SwitchEntry> History(string file) =>
        ReadAs<List<SwitchEntry?>>(HistoryFile(file), HistoryMax * MaxBytes)?.OfType<SwitchEntry>().Where(e => e is { V: Version, Marks: not null } && e.Marks.Values.All(m => m is not null)).ToList() ?? [];

    static T? ReadAs<T>(string path, int max) where T : class
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length <= max ? JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), Json) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException) { return null; }
    }

    // Atomic: a same-folder temporary file, then a rename over the record, so a reader sees the old one or the new one.
    public static void Write(string path, SwitchEntry entry) => WriteBytes(path, JsonSerializer.SerializeToUtf8Bytes(entry, Json));

    // The last HistoryMax completed switches, oldest first: a machine's own record, read later. Read, then replaced: each
    // history has one writer (the host its own, the app the window's), and a second writer at the same moment (two apps
    // of one profile) can cost one line of history, never the current record.
    public static void Append(string file, SwitchEntry entry) =>
        WriteBytes(HistoryFile(file), JsonSerializer.SerializeToUtf8Bytes(History(file).Append(entry).TakeLast(HistoryMax), Json));

    static void WriteBytes(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Its own staging file per write: the launcher's exit callbacks can overlap, and two writes never share one.
        var staging = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(staging, bytes);
            File.Move(staging, path, overwrite: true);
        }
        finally { try { File.Delete(staging); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    // From phase a to phase b. Within one process, on its monotonic clock. Across processes by wall clock, where a
    // clock set back in between reads as unknown, never as a negative time.
    public static TimeSpan? Between(SwitchEntry e, string a, string b)
    {
        if (!e.Marks.TryGetValue(a, out var from) || !e.Marks.TryGetValue(b, out var to)) { return null; }
        if (from.Run is not null && from.Run == to.Run && from.Mono is { } m0 && to.Mono is { } m1)
        {
            // A damaged record's marks can overflow: no measurement, never a throw or a wrapped time.
            try { return TimeSpan.FromMilliseconds(checked(m1 - m0)); }
            catch (Exception overflow) when (overflow is OverflowException or ArgumentOutOfRangeException) { return null; }
        }
        var wall = to.At - from.At;
        return wall < TimeSpan.Zero ? null : wall;
    }

    public static SwitchSummary Summarize(SwitchEntry e)
    {
        var tail = $"{e.From ?? "?"} -> {e.To ?? "?"} cause={e.Cause} by={e.By ?? "?"} layout={e.Layout ?? "?"} arch={e.Arch ?? "?"}{(e.Crash is { } crashed ? $" crash={crashed}" : "")}";
        if (e.Kind == Window)
        {
            var gone = Between(e, Closed, Shown);
            return new(null, null, gone, $"switch: window gone {S(gone)} s (close->start {S(Between(e, Closed, Started))}, start->shown {S(Between(e, Started, Shown))}) {tail}");
        }
        // Back: the later of the pipe listening and the stores open, both needed before a session can receive again.
        var back = Between(e, Pipe, Stores) is not { } order ? null : order >= TimeSpan.Zero ? Stores : Pipe;
        var away = back is null ? null : Between(e, Closed, back);
        var after = (string phase) => back is null ? null : Between(e, back, phase);
        return new(away, Between(e, Closed, Relay), null,
            $"switch: host away {S(away)} s (ask->stop {S(Between(e, Asked, Closed))}; stop->exit {S(Between(e, Closed, Exited))}, exit->start {S(Between(e, Exited, Started))}, "
            + $"start->pipe {S(Between(e, Started, Pipe))}, pipe->stores {S(Between(e, Pipe, Stores))}; relay {S(after(Relay), "+0.0;-0.0")}; "
            + $"keepers {N(e.Keepers)}/{N(e.KeepersBefore)} by {S(after(KeepersBack), "+0.0;-0.0")}; sessions {N(e.Sessions)}/{N(e.SessionsBefore)}) {tail}");
    }

    static string S(TimeSpan? t, string format = "0.0") => t is { } v ? v.TotalSeconds.ToString(format, CultureInfo.InvariantCulture) : "?";
    static string N(int? n) => n?.ToString(CultureInfo.InvariantCulture) ?? "?";

    // The launcher saw the host's process end (HostSupervisor). A planned departure gets its exit time; a crash, which
    // nobody announced, becomes a departure of its own, so the restart after it is measured too. A record that a running
    // host is completing (another host has the profile, and the one that ended was not it) is never touched. exited: the
    // mark taken when the launcher saw the end, so the pool's delay is not counted as downtime. Never throws.
    public static void HostExited(string folder, int code, bool crash, TimeProvider time, Func<int, DateTimeOffset, bool>? alive = null, SwitchMark? exited = null)
    {
        try
        {
            var path = Path.Combine(folder, HostFile);
            var now = exited ?? Now(time);
            var found = Read(path);
            if (found is { Pid: { } pid } && found.Marks.TryGetValue(Started, out var began) && (alive ?? Alive)(pid, began.At)) { return; }
            var pending = found?.Unfinished();
            if (pending is null && !crash) { return; }
            var entry = pending ?? new SwitchEntry { Cause = "crash" }.With(Closed, now);
            if (crash) { entry = entry with { Crash = $"0x{unchecked((uint)code):X8}" }; }
            if (!entry.Has(Exited)) { entry = entry.With(Exited, now); }
            if (!ReferenceEquals(entry, pending)) { Write(path, entry); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { }
    }

    // The process with that id is the one that started then, and has not ended.
    static bool Alive(int pid, DateTimeOffset started)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited && (process.StartTime.ToUniversalTime() - started.UtcDateTime).Duration() < TimeSpan.FromSeconds(2);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return false; }
    }
}
