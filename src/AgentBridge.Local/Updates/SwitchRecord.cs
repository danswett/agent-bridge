using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.Local.Updates;

// #8398 (epic #8397): one measured switch of a profile's host. Until this there were three stopwatch cycles from one
// machine, so nothing could be judged against D8's 5 s. It is a measurement and nothing else: nothing reads it to
// decide anything, a record that is missing, older, damaged or oversized is "no measurement", and a write that fails
// is a measurement lost, never an error. Kept beside the install record and the host's proof
// (InstallStateFile.SwitchPath), so a machine with no installation (a build folder) has none.
//
// When a phase happened. Run and Mono name the process that saw it and its monotonic clock (ms): two marks of one run
// are compared on that clock, marks of two processes only by the wall clock.
public sealed record SwitchMark(DateTimeOffset At, string? Run = null, long? Mono = null);

public sealed record SwitchEntry
{
    // Required, so an unrelated JSON object ({}) is not read as a switch with every member at its default (#9293 item 2).
    [JsonRequired] public int V { get; init; } = SwitchRecord.Version;
    // update, restart, stop, crash, or unknown (nobody said: a kill, a reboot, a first start).
    [JsonRequired] public string Cause { get; init; } = "unknown";
    public string? By { get; init; }
    public string? From { get; init; }
    public string? To { get; init; }
    public string? Layout { get; init; }
    public string? Arch { get; init; }
    public int? KeepersBefore { get; init; }
    public int? Keepers { get; init; }
    public int? SessionsBefore { get; init; }
    public int? Sessions { get; init; }
    // HostSwitcher's SwitchResult, lower case, where the supervisor made the switch; null for one it did not.
    public string? Result { get; init; }
    // The exit code of a host the launcher saw crash on the way: beside who asked and why, never instead of it.
    public string? Crash { get; init; }
    [JsonRequired] public IReadOnlyDictionary<string, SwitchMark> Marks { get; init; } = new Dictionary<string, SwitchMark>();

    public bool Has(string phase) => Marks.ContainsKey(phase);
    public SwitchEntry With(string phase, SwitchMark mark) => this with { Marks = new Dictionary<string, SwitchMark>(Marks) { [phase] = mark } };
}

// What the launcher saw as the host's process ended (HostSupervisor.Exited), in a file of its own beside the host's
// record. The launcher never writes the host's record, so it can never land over one a running host is completing
// (#9293 item 4): the next host reads both (WithExit).
public sealed record LauncherExit([property: JsonRequired] SwitchMark At, int Code, bool Crash);

// Away: the old host gone to the new one serving, as HostSwitcher times SwitchOutcome.HostAway. Relay: the old host
// gone to the new one's relay connected. Slow: back, but later than HostSwitcher.AwayTarget (d1 = c: still switched).
// Null where a phase is missing or a clock went back.
public sealed record SwitchSummary(TimeSpan? Away, TimeSpan? Relay, bool Slow, string Line);

public static class SwitchRecord
{
    public const int Version = 1, MaxBytes = 16 * 1024, HistoryMax = 50;
    // asked: someone asked the host to leave. closed: it stopped accepting work. exited: it is gone (its last act, or
    // the supervisor seeing it gone). started, pipe, stores, relay, keeper1/keepers: the next host's start. proved: the
    // supervisor read its serving proof. returned: the proof failed and the version that worked was started again.
    public const string Asked = "asked", Closed = "closed", Exited = "exited", Started = "started", Pipe = "pipe", Stores = "stores",
        Relay = "relay", FirstKeeper = "keeper1", KeepersBack = "keepers", Proved = "proved", Returned = "returned";

    // This process, in every mark it makes.
    public static readonly string ThisRun = Guid.NewGuid().ToString("N")[..12];
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static SwitchMark Now(TimeProvider time, string? run = null) => new(time.GetUtcNow(), run ?? ThisRun, (long)time.GetElapsedTime(0).TotalMilliseconds);

    // A record's folder as it names one (InstallStateFile.FolderOf): a slot, or the in-place "current".
    public static string? LayoutOf(string? folder) => folder is null ? null : folder.StartsWith("slots/", StringComparison.Ordinal) ? "slot" : "in-place";

    public static string HistoryOf(string path) => Path.ChangeExtension(path, null) + ".history.json";

    public static string ExitOf(string path) => Path.ChangeExtension(path, null) + ".exit.json";

    public static LauncherExit? ReadExit(string path) => ReadAs<LauncherExit>(ExitOf(path), 1024) is { At.At.Year: > 2000 } exit ? exit : null;

    public static bool WriteExit(string path, LauncherExit exit) => InstallStateFile.Replace(ExitOf(path), JsonSerializer.SerializeToUtf8Bytes(exit, Json));

    public static SwitchEntry? Read(string path) => ReadAs<SwitchEntry>(path, MaxBytes) is { } e && Valid(e) ? e : null;

    // The last HistoryMax switches, oldest first, each held to exactly what Read holds a record to.
    public static IReadOnlyList<SwitchEntry> History(string path) =>
        ReadAs<List<SwitchEntry?>>(HistoryOf(path), HistoryMax * MaxBytes)?.OfType<SwitchEntry>().Where(Valid).ToList() ?? [];

    static bool Valid(SwitchEntry e) => e is { V: Version, Cause: not null, Marks: not null } && e.Marks.Values.All(m => m is { At.Year: > 2000 });

    static T? ReadAs<T>(string path, int max) where T : class
    {
        try { return InstallStateFile.Bytes(path, max, out _) is { } bytes ? JsonSerializer.Deserialize<T>(bytes, Json) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException
            or System.Security.SecurityException) { return null; }
    }

    // Whole or not at all. A record Read would refuse (over MaxBytes) is not written over the one there (#9293 item 3).
    public static bool Write(string path, SwitchEntry entry) =>
        JsonSerializer.SerializeToUtf8Bytes(entry, Json) is { Length: <= MaxBytes } bytes && InstallStateFile.Replace(path, bytes);

    // Read, then replaced: each history has one writer, and a second at the same moment can cost one line, never the record.
    public static bool Append(string path, SwitchEntry entry) => JsonSerializer.SerializeToUtf8Bytes(entry, Json).Length <= MaxBytes
        && InstallStateFile.Replace(HistoryOf(path), JsonSerializer.SerializeToUtf8Bytes(History(path).Append(entry).TakeLast(HistoryMax), Json));

    // From phase a to phase b, never negative: a clock set back in between reads as unknown.
    public static TimeSpan? Between(SwitchEntry e, string a, string b) =>
        e.Marks.TryGetValue(a, out var from) && e.Marks.TryGetValue(b, out var to) && Signed(from, to) is { } t && t >= TimeSpan.Zero ? t : null;

    // Within one process on its monotonic clock, across two by wall clock. A damaged record's marks can overflow: no
    // measurement, never a throw or a wrapped time.
    internal static TimeSpan? Signed(SwitchMark from, SwitchMark to)
    {
        try { return from.Run is not null && from.Run == to.Run && from.Mono is { } m0 && to.Mono is { } m1 ? TimeSpan.FromMilliseconds(checked(m1 - m0)) : to.At - from.At; }
        catch (Exception e) when (e is OverflowException or ArgumentOutOfRangeException) { return null; }
    }

    // Back: the supervisor's proof where it read one, else the later of the pipe listening and the stores open, both
    // needed before a session can receive again. Which is later is found apart from the duration, so stores opening
    // first still has a time on the wall clock alone (#9221 item 1). Null while either is missing.
    public static string? Back(SwitchEntry e) => e.Has(Proved) ? Proved
        : e.Marks.TryGetValue(Pipe, out var pipe) && e.Marks.TryGetValue(Stores, out var stores) && Signed(pipe, stores) is { } order ? order >= TimeSpan.Zero ? Stores : Pipe : null;

    // A departure nobody has come back from yet, as it was recorded: also one whose next host started and never got as
    // far as serving (stopped while starting, crashed, killed), which must not restart the clock. Back is Back's, the
    // one readiness test everywhere (#9293 item 5). Null otherwise.
    public static SwitchEntry? Unfinished(SwitchEntry? e) => e is null || !e.Has(Closed) || Back(e) is not null ? null : e with
    {
        To = null, Layout = null, Arch = null, Result = null, Keepers = null, Sessions = null,
        Marks = e.Marks.Where(m => m.Key is Asked or Closed or Exited).ToDictionary(m => m.Key, m => m.Value),
    };

    // The record as the launcher's last sight of the host's end leaves it; as it was where that sight is no later than
    // the record's last mark (the record has moved on since). A departure gets the exit time it lacks, and a crash the
    // code beside who asked; a crash of a host that had served, which nobody announced, is a departure of its own, so
    // the restart after it is measured too. Any other end of a host that served (3: another host had the profile) is not.
    public static SwitchEntry? WithExit(SwitchEntry? e, LauncherExit? exit)
    {
        if (exit is null || e is not null && e.Marks.Values.Any(m => m.At >= exit.At.At)) { return e; }
        var pending = Unfinished(e);
        if (pending is null && !exit.Crash) { return e; }
        var entry = pending ?? new SwitchEntry { Cause = "crash", From = e?.To }.With(Closed, exit.At);
        if (exit.Crash) { entry = entry with { Crash = $"0x{unchecked((uint)exit.Code):X8}" }; }
        return entry.Has(Exited) ? entry : entry.With(Exited, exit.At);
    }

    public static SwitchSummary Summarize(SwitchEntry e)
    {
        var back = Back(e);
        var away = back is null ? null : Between(e, Exited, back);
        var after = (string phase) => back is null ? null : Between(e, back, phase);
        var slow = away > HostSwitcher.AwayTarget && e.Result is null or "switched";
        var said = e.Result switch
        {
            "returned" => $"{S(Between(e, Exited, Returned))} s, failed: the version that worked was started again",
            "unfinished" => $"{S(away)} s, unfinished",
            _ => $"{S(away)} s{(slow ? $", slow (over {HostSwitcher.AwayTarget.TotalSeconds:0} s)" : "")}",
        };
        var line = $"switch: host away {said} (hand-over {S(Between(e, Asked, Exited))} of {HostSwitcher.HandOver.TotalSeconds:0}: ask->stop {S(Between(e, Asked, Closed))}, "
            + $"stop->exit {S(Between(e, Closed, Exited))}; exit->start {S(Between(e, Exited, Started))}, start->pipe {S(Between(e, Started, Pipe))}, "
            + $"pipe->stores {S(Between(e, Pipe, Stores))}, start->proof {S(Between(e, Started, Proved))} of {HostSwitcher.ProofWithin.TotalSeconds:0}; "
            + $"relay {S(after(Relay), "+0.0;-0.0")}; keepers {N(e.Keepers)}/{N(e.KeepersBefore)} by {S(after(KeepersBack), "+0.0;-0.0")}; "
            + $"sessions {N(e.Sessions)}/{N(e.SessionsBefore)}) {e.From ?? "?"} -> {e.To ?? "?"} cause={e.Cause} by={e.By ?? "?"} layout={e.Layout ?? "?"} arch={e.Arch ?? "?"}"
            + (e.Crash is { } crashed ? $" crash={crashed}" : "");
        return new(away, Between(e, Exited, Relay), slow, line);
    }

    static string S(TimeSpan? t, string format = "0.0") => t is { } v ? v.TotalSeconds.ToString(format, CultureInfo.InvariantCulture) : "?";
    static string N(int? n) => n?.ToString(CultureInfo.InvariantCulture) ?? "?";
}
