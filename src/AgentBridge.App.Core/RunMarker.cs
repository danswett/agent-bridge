using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.App.Core.Feedback;

namespace AgentBridge.App.Core;

public sealed record HangRecord(DateTimeOffset At, int ThreadId, double SecondsStalled, IReadOnlyList<string> LastLogLines);
public sealed record PreviousRun(bool Unclean, string? Version = null, DateTimeOffset? StartedAt = null,
    string? Crash = null, HangRecord? Hang = null)
{
    public int? CrashHResult { get; init; }
    // #7765: the app's own methods the crash passed through, by identity (CrashFrames.Of); never parsed out of Crash.
    public IReadOnlyList<string>? Frames { get; init; }
    public bool ShutdownCompleted { get; init; }
    // Kept once seen: a later crash replaces Crash and CrashHResult, and the run that ends in a layout cycle usually
    // ends with a different error (0x88000FA8 from a queued callback, then a CoreMessaging fail-fast), HOME P0 Dec 14.
    public bool LayoutCycle { get; init; }
    // #5847: the page the app was showing (a nav tag, CrashPage.Of), for a layout cycle that has no frames of ours.
    public string? Page { get; init; }
    // Set only by RunMarker when it recovers this run (UncleanExitCount); never read from or written to a marker.
    [JsonIgnore] public int? UncleanExits { get; init; }
    // The run was still going when an update began (RunMarker.MarkLiveRunsForUpdate, EndingForUpdate); read from its sibling file.
    [JsonIgnore] public bool UpdateBegan { get; init; }
    // #742: "host" for a host crash the app offers (HostCrashOffer); null for the app's own run. Never in a marker.
    [JsonIgnore] public string? Component { get; init; }
}

// Local evidence only. Callers supply diagnostics, never conversation/transcript text.
public sealed class RunMarker : IDisposable
{
    [ThreadStatic] internal static Action<string, byte[]>? WriteFileOverride;
    readonly object gate = new();
    readonly string path;
    readonly TimeProvider clock;
    readonly FileStream ownership;
    PreviousRun current;
    bool completed, disposed;
    volatile string? page;

    public PreviousRun Previous { get; }
    // The version of a previous run an update ended (see the constructor); null otherwise.
    public string? EndedForUpdate { get; }
    public RecoveryReportStore Reports { get; }
    // Reports kept from an earlier launch are retried behind the recovery dialog (#6766), but not on the start after an
    // update ended the app: that dialog says the app did not close cleanly. A later ordinary start retries them.
    public bool RetryKeptReports => !StartedAfterUpdate && Reports.HasReports;
    // This start follows an update that ended the app: abandoned (EndedForUpdate), or completed while ending for it (the app's
    // own update hand-over, closing for another profile's update), which leaves AfterUpdate for this one start.
    public bool StartedAfterUpdate => EndedForUpdate is not null || afterUpdate;
    readonly bool afterUpdate;
    const string AfterUpdate = "ended-for-update";
    public IReadOnlyList<string> RecoveryWarnings { get; } = [];

    RunMarker(string dir, string version, TimeProvider clock)
    {
        this.clock = clock;
        Reports = new(dir, clock);
        path = Path.Combine(dir, $"run-marker.{Guid.NewGuid():N}.json");
        current = new(true, FeedbackRedactor.Redact(version), clock.GetUtcNow());
        Directory.CreateDirectory(dir);
        ownership = UserLock.TryTake(path + ".lock", deleteOnClose: true) ?? throw new IOException("The new run record is already owned.");
        var saved = false;
        List<(string Path, FileStream Owner)> recoveredLeases = [];
        try
        {
            List<(string File, PreviousRun Run)> runs = [];
            Previous = ReadPrevious(dir, recoveredLeases, out var recovered, runs);
            // A run that stopped with no crash or hang recorded, under an older version than this one, was ended by an update:
            // Update.exe ends every process of the installation. That is not a crash to offer or report (owner P0, Dec 12).
            // Its record is still consumed below, so the next start does not read it again.
            var counts = runs.Count == 0 ? null : UncleanExitCount.Add(dir, runs.Where(r => !EndedByUpdate(r.Run, current.Version)).Select(r => (r.File, r.Run.Version)));
            if (EndedByUpdate(Previous, current.Version))
            {
                EndedForUpdate = Previous.Version;
                Previous = new(false);
            }
            else if (recovered is not null && RecoveryFeedback.VersionOf(Previous.Version) is { } release && counts?.TryGetValue(release, out var exits) == true)
            {
                Previous = Previous with { UncleanExits = exits };
            }
            List<string> warnings = [];
            Reports.Report = outcome => warnings.Add($"Recovery report: {outcome}");
            RecoveryWarnings = warnings.AsReadOnly();
            var retained = recovered is null || EndedForUpdate is not null
                || Reports.Capture(Previous, recovered) != RecoveryCustodyOutcome.Unavailable;
            Save();
            var note = Path.Combine(dir, AfterUpdate);
            if (File.Exists(note))
            {
                // Taken only once removed, so a note that cannot be removed never holds kept reports back from later starts.
                try { File.Delete(note); afterUpdate = true; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { warnings.Add($"Update note not removed: {error.GetType().Name}"); }
            }
            if (recovered is not null && retained)
            {
                foreach (var lease in recoveredLeases)
                {
                    try { File.Delete(lease.Path); File.Delete(lease.Path + Updating); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        warnings.Add($"Recovered run marker not removed: {error.GetType().Name}");
                    }
                }
            }
            saved = true;
        }
        finally
        {
            foreach (var lease in recoveredLeases) { lease.Owner.Dispose(); }
            if (!saved) { ownership.Dispose(); }
        }
    }

    // A run still going when an update began was ended by it even when the next start is the same version: Update.exe ends
    // every process of the installation, also for an update this app did not start (its host's, another profile's), and one
    // that then fails restarts the version it ended.
    static bool EndedByUpdate(PreviousRun run, string? now) => run is { Unclean: true, Crash: null, Hang: null }
        && (run.UpdateBegan || run.Version is { } was && IsOlder(was, now));

    // Beside a run's record, while that run is ending for an update.
    const string Updating = ".update";

    // Velopack's before-update hook, before Update.exe ends the installation's processes: every run still going (its
    // record's lock held) under root (one folder per profile) is ending for this update. Returns how many were marked.
    public static int MarkLiveRunsForUpdate(string root)
    {
        if (!Directory.Exists(root)) { return 0; }
        var marked = 0;
        foreach (var file in Directory.EnumerateFiles(root, "run-marker*.json", SearchOption.AllDirectories))
        {
            try
            {
                using var owner = UserLock.TryTake(file + ".lock", deleteOnClose: true);
                if (owner is not null) { continue; }
                File.WriteAllBytes(file + Updating, []);
                marked++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return marked;
    }

    // This run is ending for an update (another profile's, which asked it to close): ended before it completes, it is not a crash.
    public void EndingForUpdate()
    {
        lock (gate)
        {
            if (completed || disposed) { return; }
            File.WriteAllBytes(path + Updating, []);
        }
    }

    static bool IsOlder(string was, string? now) =>
        Release(was) is { } before && Release(now) is { } after && before < after;

    static Version? Release(string? version) =>
        Version.TryParse(version?.Split('-', '+')[0], out var parsed) ? parsed : null;

    public static RunMarker Start(string dir, string version, TimeProvider? clock = null) =>
        new(dir, version, clock ?? TimeProvider.System);

    public static PreviousRun ReadPrevious(string dir)
    {
        List<(string Path, FileStream Owner)> leases = [];
        try { return ReadPrevious(dir, leases, out _); }
        finally { foreach (var lease in leases) { lease.Owner.Dispose(); } }
    }

    static PreviousRun ReadPrevious(string dir, List<(string Path, FileStream Owner)> leases, out string? record, List<(string, PreviousRun)>? runs = null)
    {
        record = null;
        try
        {
            PreviousRun previous = new(false);
            foreach (var file in Directory.EnumerateFiles(dir, "run-marker*.json"))
            {
                // Keep abandoned records owned until the replacement is durable and consumed.
                var owner = UserLock.TryTake(file + ".lock", deleteOnClose: true);
                if (owner is null) { continue; }
                leases.Add((file, owner));
                PreviousRun candidate;
                try { candidate = (JsonSerializer.Deserialize<PreviousRun>(File.ReadAllText(file)) ?? new(true)) with { Unclean = true }; }
                catch (FileNotFoundException) { continue; }
                catch (JsonException) { candidate = new(true); }
                if (File.Exists(file + Updating)) { candidate = candidate with { UpdateBegan = true }; }
                runs?.Add((file, candidate));
                if (!previous.Unclean || candidate.StartedAt.GetValueOrDefault() >= previous.StartedAt.GetValueOrDefault()) { previous = candidate; record = file; }
            }
            return previous;
        }
        catch (DirectoryNotFoundException) { record = null; return new(false); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            record = null;
            return new(true, Crash: "The run marker could not be read.");
        }
    }

    public void RecordHang(int threadId, TimeSpan stalled, IReadOnlyList<string> lastLogLines)
    {
        lock (gate)
        {
            if (completed || disposed) { return; }
            var lines = FeedbackRedactor.RedactLogLines(string.Join('\n', lastLogLines))
                .Split('\n').TakeLast(40).Select(line => Limit(line, 2048)).ToArray();
            current = current with { Hang = new(clock.GetUtcNow(), threadId, stalled.TotalSeconds, lines), Page = page };
            Save();
        }
    }

    // The UI notes each page it shows, so a crash or hang handler (on any thread) never reads UI objects.
    public void NotePage(string? tag) => page = CrashPage.Of(tag);

    public void RecordCrash(Exception? error)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            completed = false;
            // Exception messages can contain transcript text; only type and frames belong here.
            // The frames are extra: reading a stack must never be why the crash itself goes unrecorded (#7981 review, P3-1).
            IReadOnlyList<string>? frames = null;
            try { frames = CrashFrames.Of(error) is { Count: > 0 } named ? named : null; }
            catch (Exception) { }
            current = current with
            {
                Crash = DescribeCrash(error), CrashHResult = error?.HResult, ShutdownCompleted = false,
                Frames = frames,
                LayoutCycle = current.LayoutCycle || LayoutReset.IsLayoutCycle(error),
                Page = page,
            };
            Save();
        }
    }

    public static string DescribeCrash(Exception? error)
    {
        if (error is null) { return "Unknown exception"; }
        List<Exception> errors = [error];
        for (var index = 0; index < errors.Count; index++)
        {
            if (errors[index] is AggregateException aggregate)
            {
                errors.AddRange(aggregate.InnerExceptions.Take(16 - errors.Count));
            }
            else if (errors[index].InnerException is { } inner && errors.Count < 16) { errors.Add(inner); }
        }
        // Share the bound so a long outer stack cannot hide every inner exception.
        var entryLimit = (8192 - errors.Count + 1) / errors.Count;
        return string.Join("\n", errors.Select(item => Limit(
            FeedbackRedactor.Redact(item.GetType().FullName ?? "Exception") + $" 0x{(uint)item.HResult:X8}\n" +
            FeedbackRedactor.Redact(new System.Diagnostics.StackTrace(item, fNeedFileInfo: false).ToString()), entryLimit)));
    }

    public void Complete()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (completed) { return; }
            if (current.Crash is null)
            {
                if (File.Exists(path + Updating)) { File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(path)!, AfterUpdate), []); }
                File.Delete(path); File.Delete(path + Updating);
            }
            else
            {
                current = current with { ShutdownCompleted = true };
                Save();
            }
            completed = true;
        }
    }

    // Letting go without Complete represents an abandoned run; its evidence stays.
    public void Dispose()
    {
        lock (gate) { disposed = true; ownership.Dispose(); }
    }

    static string Limit(string text, int length) => text.Length <= length ? text : text[..length];
    void Save()
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(current);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            (WriteFileOverride ?? WriteFlushed)(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    static void WriteFlushed(string file, byte[] bytes)
    {
        using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }
}
