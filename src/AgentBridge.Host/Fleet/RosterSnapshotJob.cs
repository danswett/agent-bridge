using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

internal sealed class RosterSnapshotJob(string folder, IScopedFleetRoster roster, Func<bool> enabled,
    Action<string> log, TimeProvider? time = null, CancellationToken stopping = default, Func<bool>? boardOff = null) : IAsyncDisposable
{
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
    readonly SemaphoreSlim gate = new(1, 1);
    readonly object lifetime = new();
    readonly string target = Path.Combine(folder, "roster-snapshot.json");
    Task<FleetRosterSnapshot>? pendingRead;
    Task? loop;
    Lazy<Task>? shutdown;

    public void Start()
    {
        lock (lifetime)
        {
            if (shutdown is not null) { log("roster snapshot: refused (stopping); no immediate retry"); return; }
            loop ??= Task.Run(LoopAsync);
        }
    }

    bool Allowed()
    {
        if (!enabled() || (boardOff?.Invoke() ?? string.Equals(Environment.GetEnvironmentVariable("FLEET_BOARD")?.Trim(), "off", StringComparison.OrdinalIgnoreCase))) { return false; }
        try { _ = File.GetAttributes(Path.Combine(folder, "roster-snapshot.off")); return false; }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return true; }
    }

    public async Task CycleAsync(CancellationToken ct = default)
    {
        lock (lifetime)
        {
            if (shutdown is not null) { log("roster snapshot: refused (stopping); no immediate retry"); return; }
            if (!gate.Wait(0)) { log("roster snapshot: overlap skipped"); return; }
        }
        string? temporary = null;
        var committing = false;
        try
        {
            var started = clock.GetTimestamp();
            var budget = TimeSpan.FromSeconds(30);
            using var timeout = new CancellationTokenSource(budget, clock);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, stop.Token, timeout.Token);
            var token = limit.Token;
            void CheckDeadline()
            {
                token.ThrowIfCancellationRequested();
                // A suspended host can resume before the timeout callback is delivered.
                if (clock.GetElapsedTime(started) >= budget) { throw new TimeoutException(); }
            }
            if (!Allowed()) { return; }
            CheckDeadline();
            log("roster snapshot: attempted");
            if (pendingRead is { IsCompleted: false }) { throw new InvalidOperationException("previous read pending"); }
            using var fresh = RegistryReads.Scope(true);
            pendingRead = Task.Run(() =>
            {
                if (!Allowed()) { throw new InvalidOperationException("disabled before read"); }
                CheckDeadline();
                return roster.ReadScopedAsync(token);
            }, token);
            _ = pendingRead.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            var snapshot = await pendingRead.WaitAsync(token);
            CheckDeadline();
            if (string.IsNullOrWhiteSpace(snapshot.FleetScope)) { throw new InvalidDataException("missing scope"); }
            var bytes = Project(snapshot.Machines, clock.GetUtcNow());
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) { throw new IOException("linked output folder"); }
            temporary = Path.Combine(folder, ".roster-" + Guid.NewGuid().ToString("N") + ".tmp");
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            snapshot.CompleteRead(() =>
            {
                if (!Allowed()) { throw new InvalidOperationException("disabled during read"); }
                CheckDeadline();
                committing = true;
                File.Move(temporary, target, overwrite: true);
                return true;
            });
            log("roster snapshot: published");
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException
            or OperationCanceledException or TimeoutException or System.Security.SecurityException)
        {
            log($"roster snapshot: {(committing ? "unconfirmed" : "refused")} ({e.GetType().Name}); no immediate retry");
        }
        finally
        {
            try { if (temporary is not null) { File.Delete(temporary); } }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { log($"roster snapshot: temporary cleanup failed ({e.GetType().Name})"); }
            gate.Release();
        }
    }

    // A byte bound, not a row ceiling (#6407): a lossless paged roster of more than 1024 sessions still exports. Over it the
    // old file stays, never a truncated one.
    internal const int MaxBytes = 4 * 1024 * 1024;

    static byte[] Project(IReadOnlyList<FleetMachine> machines, DateTimeOffset now)
    {
        if (machines.Any(machine => machine.Truncated)) { throw new InvalidDataException("truncated roster"); }
        var rows = new List<object>();
        foreach (var machine in machines)
        foreach (var session in machine.Sessions)
        {
            if (session.Node is null || (machine.Online && session.State is null)) { throw new InvalidDataException("missing node or state"); }
            if (!Matches(session.Node, @"\Aagent_bridge_[0-9a-f]{16}\z")) { throw new InvalidDataException("invalid node"); }
            var shortId = session.Node.Substring(13, 8);
            var name = Regex.Replace(session.Name ?? "", @"\A(Copilot|Claude|Agency): ", "").Trim();
            if (!Matches(name, @"\ASG ((Worker|Builder|Lead|Product|Migration|Chief|of|Staff|Engineering|Platform|Quality|Audit|Docs|Split|Reviewer|Architect|Merge|Coordinator|Creative|SRE|CI|Diet|Head|Client|Experience|Team|Security|Relay)( |\z)){1,5}([0-9]{1,3})?\z"))
            { name = "session " + shortId; }
            // The board keeps printing awaitingAnswer for a form wait (Decision 4).
            var state = !machine.Online ? "unknown" : session is { State: "waiting", Wait.Kind: RosterWait.Form } ? RegistrySessionStates.AwaitingAnswer
                : session.State == RegistrySessionStates.AwaitingAnswer || Matches(session.State, @"\A[a-z_]{1,20}\z") ? session.State : "unknown";
            var minutes = (long)Math.Max(0, Math.Floor((now - session.Since).TotalMinutes));
            rows.Add(new
            {
                short_id = shortId, name, state, since = Stamp(session.Since), minutes_in_state = minutes,
                idle_minutes = state == "idle" ? (long?)minutes : null,
                machine = Label(machine),
                // The same model and compactions fleet.list projects (#6398); a bad model reads as null, never as text.
                model = RosterModelContext.ValidModel(session.Model) ? session.Model : null, compactions = session.HealthData?.Compactions,
            });
        }
        // Empty only when a live machine's complete record says so (#6407); no live record is no evidence, and the old file stays.
        if (rows.Count == 0 && !machines.Any(machine => machine.Online && machine.HasRegistryRecord)) { throw new InvalidDataException("empty roster"); }
        // Every machine from the same read, so a live machine with no sessions is still on the board (#6407 R-F09). A live one with no registry
        // record (presence only) has no known session count, so it is not listed as live and empty.
        var listed = machines.Where(machine => !machine.Online || machine.HasRegistryRecord).Select(machine => new { machine = Label(machine), online = machine.Online, sessions = machine.Sessions.Count }).ToList();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { captured_at = Stamp(now), rows, machines = listed });
        if (bytes.Length > MaxBytes) { throw new InvalidDataException("byte budget"); }
        return bytes;
    }

    static string? Label(FleetMachine machine) => machine.Name is { } label && Matches(label, @"\A[A-Za-z0-9._-]{1,40}\z") ? label : null;
    static string Stamp(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    static bool Matches(string value, string pattern) => Regex.IsMatch(value, pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    async Task LoopAsync()
    {
        var interval = TimeSpan.FromMinutes(1);
        var started = clock.GetTimestamp();
        long previousTick = -1;
        using var timer = new PeriodicTimer(interval, clock);
        try
        {
            do
            {
                // Timer callbacks can precede the high-resolution minute boundary slightly.
                var tick = (clock.GetElapsedTime(started) + TimeSpan.FromSeconds(1)).Ticks / interval.Ticks;
                if (tick <= previousTick) { continue; }
                var missed = tick - previousTick - 1;
                previousTick = tick;
                if (missed > 0) { log($"roster snapshot: missed wakes ({missed}); no catch-up replay"); }
                await CycleAsync(stop.Token);
            } while (await timer.WaitForNextTickAsync(stop.Token));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    public ValueTask DisposeAsync()
    {
        Lazy<Task> completion;
        lock (lifetime) { completion = shutdown ??= new(StopAsync); }
        return new(completion.Value);
    }

    async Task StopAsync()
    {
        try { await stop.CancelAsync(); }
        finally
        {
            try { if (loop is not null) { await loop; } }
            finally
            {
                await gate.WaitAsync();
                gate.Release();
                stop.Dispose();
            }
        }
    }
}
