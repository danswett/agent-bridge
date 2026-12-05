using System.Text.Json;

namespace AgentBridge.Host.Reaping;

public sealed record SessionReaperEvidence(ReaperSnapshot Snapshot, IReadOnlyList<string>? StopIntents,
    IReadOnlyList<string>? ObservedStopIntents = null);
public sealed record SessionReaperReceipt(int Schema, string Id, string Machine, DateTimeOffset At, string Mode,
    IReadOnlyList<ReaperDecision> Ended, IReadOnlyList<ReaperDecision> Kept, string? Problem = null,
    IReadOnlyList<string>? ObservedStopIntents = null);

public sealed class SessionReaperService : IAsyncDisposable
{
    readonly string folder, machine;
    readonly Func<CancellationToken, Task<SessionReaperEvidence>> read;
    readonly Func<SessionReaperSettings> settings;
    readonly Action<string> log;
    readonly TimeProvider clock;
    readonly CancellationTokenSource stop;
    readonly SemaphoreSlim gate = new(1, 1);
    Task<(SessionReaperSettings Config, SessionReaperEvidence Evidence)>? pendingRead;
    Task? loop;
    int started, disposed;
    public event Action<SessionReaperReceipt>? Completed;
    internal Func<IReadOnlyList<string>?>? ReadStopIntents { get; set; }

    public SessionReaperService(string folder, string machine, Func<CancellationToken, Task<SessionReaperEvidence>> read,
        Func<SessionReaperSettings> settings, Action<string> log, TimeProvider? time = null, CancellationToken stopping = default)
    {
        this.folder = folder; this.machine = machine; this.read = read; this.settings = settings; this.log = log;
        clock = time ?? TimeProvider.System;
        stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (Interlocked.Exchange(ref started, 1) == 0) { loop = Task.Run(LoopAsync); }
    }

    public async Task<SessionReaperReceipt?> CycleAsync(CancellationToken ct = default)
    {
        if (!await gate.WaitAsync(0, ct)) { return null; }
        try
        {
            var began = clock.GetTimestamp();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2), clock);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, stop.Token, timeout.Token);
            var token = limit.Token;
            var receipt = new SessionReaperReceipt(1, Guid.NewGuid().ToString("N"), machine, clock.GetUtcNow(), "dry-run", [], []);
            SessionReaperSettings? retentionSettings = null;
            try
            {
                if (pendingRead is { IsCompleted: false }) { throw new InvalidOperationException("previous read still pending"); }
                pendingRead = Task.Run(async () =>
                {
                    var config = settings();
                    token.ThrowIfCancellationRequested();
                    var evidence = await read(token);
                    token.ThrowIfCancellationRequested();
                    if (ReadStopIntents is { } intents)
                    {
                        var observed = intents();
                        // The audit cannot prove global absence: an unaudited HA action may have preceded a restart.
                        evidence = evidence with { ObservedStopIntents = observed,
                            StopIntents = evidence.StopIntents is { } known && observed is not null
                                ? known.Concat(observed).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : null };
                    }
                    return (config, evidence);
                }, token);
                // A timed-out reader may ignore cancellation; never publish its late result or leave its fault unobserved.
                _ = pendingRead.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                var (config, evidence) = await pendingRead.WaitAsync(token);
                retentionSettings = config;
                token.ThrowIfCancellationRequested();
                if (clock.GetElapsedTime(began) >= TimeSpan.FromMinutes(2)) { throw new TimeoutException(); }
                var snapshot = evidence.Snapshot;
                if (snapshot.Machine != machine) { throw new InvalidDataException("wrong machine"); }
                if (!snapshot.Complete || !SessionReaperPolicy.Fresh(snapshot.At, clock.GetUtcNow()))
                    throw new InvalidDataException("discovery incomplete or stale");
                snapshot = snapshot with { IsVm = config.MachineId == machine ? config.IsVm : null,
                    OwnerLaptop = config.MachineId == machine ? config.OwnerLaptop : null };
                receipt = receipt with
                {
                    ObservedStopIntents = evidence.ObservedStopIntents,
                    Kept = SessionReaperPolicy.Plan(snapshot, clock.GetUtcNow(), config.ProtectedIds, config.ProtectedNames, evidence.StopIntents)
                        .Select(row => row.Eligible ? row with { Eligible = false, Reason = "dry-run: eligible" } : row).ToArray(),
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || stop.IsCancellationRequested) { throw; }
            catch (Exception e) when (NonFatal(e) && e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException
                or InvalidOperationException or OperationCanceledException or TimeoutException
                or System.ComponentModel.Win32Exception or System.Security.SecurityException or ArgumentException)
            {
                receipt = receipt with { Problem = $"evidence unavailable ({e.GetType().Name}); all sessions kept" };
                log($"session reaper: {receipt.Problem}");
            }
            ct.ThrowIfCancellationRequested();
            stop.Token.ThrowIfCancellationRequested();
            try { WriteReceipt(receipt, retentionSettings); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException or System.Security.SecurityException)
            { log($"session reaper receipt unavailable ({e.GetType().Name}); no ending permitted"); throw; }
            log($"session reaper dry-run: ended=0 kept={receipt.Kept.Count}; receipt={receipt.Id}.json");
            foreach (Action<SessionReaperReceipt> subscriber in Completed?.GetInvocationList() ?? [])
            {
                try { subscriber(receipt); }
                catch (Exception e) when (NonFatal(e))
                { log($"session reaper subscriber unavailable ({e.GetType().Name}); receipt persisted"); }
            }
            return receipt;
        }
        finally { gate.Release(); }
    }

    async Task LoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15), clock);
        try
        {
            do
            {
                try { await CycleAsync(stop.Token); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
                catch (Exception e) when (NonFatal(e))
                { log($"session reaper cycle unavailable ({e.GetType().Name}); next attempt in fifteen minutes"); }
            } while (await timer.WaitForNextTickAsync(stop.Token));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    void WriteReceipt(SessionReaperReceipt receipt, SessionReaperSettings? config)
    {
        var profile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var reaper = Path.Combine(profile, "reaper");
        var directory = Path.Combine(reaper, "receipts");
        RefuseLinkedReceiptDirectories(profile, reaper, directory);
        Directory.CreateDirectory(directory);
        RefuseLinkedReceiptDirectories(profile, reaper, directory);
        var target = Path.Combine(directory, receipt.Id + ".json");
        var temporary = Path.Combine(directory, receipt.Id + ".tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, receipt, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                file.Flush(flushToDisk: true);
            }
            RetainReceipts(directory, new FileInfo(temporary).Length, receipt.At, config);
            File.Move(temporary, target);
        }
        finally { if (File.Exists(temporary)) { File.Delete(temporary); } }
    }

    static void RefuseLinkedReceiptDirectories(params string[] directories)
    {
        foreach (var directory in directories)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(directory); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("receipt directory is a link");
        }
    }

    void RetainReceipts(string directory, long incoming, DateTimeOffset now, SessionReaperSettings? config)
    {
        const int maxCount = 256;
        const long maxBytes = 16 * 1024 * 1024;
        var files = new DirectoryInfo(directory).EnumerateFiles("*.json")
            .Where(file => Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out _)
                && (file.Attributes & FileAttributes.ReparsePoint) == 0)
            .OrderBy(file => file.LastWriteTimeUtc).ThenBy(file => file.Name, StringComparer.Ordinal).ToArray();
        var count = files.Length;
        var bytes = files.Sum(file => file.Length);
        var approval = config?.ApprovedReceipt;
        string? approvedId = null;
        if (approval is not null)
        {
            var name = Path.GetFileNameWithoutExtension(approval.Replace('\\', Path.DirectorySeparatorChar));
            if (!Guid.TryParse(name, out var id)) { throw new IOException("approval receipt reference is unrecognized"); }
            approvedId = id.ToString("N");
        }
        // Unknown approval cannot authorize deletion; refuse growth at the budget instead.
        if (config is not null && incoming <= maxBytes)
        {
            foreach (var file in files)
            {
                if (string.Equals(Path.GetFileNameWithoutExtension(file.Name), approvedId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (file.LastWriteTimeUtc >= now.AddDays(-7).UtcDateTime && count < maxCount && bytes <= maxBytes - incoming)
                    break;
                var length = file.Length;
                file.Delete();
                count--;
                bytes -= length;
            }
        }
        if (count >= maxCount || incoming > maxBytes || bytes > maxBytes - incoming)
        {
            log("session reaper receipt retention full; approval preserved or unavailable");
            throw new IOException("receipt retention budget exceeded");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) { return; }
        try
        {
            try { await stop.CancelAsync(); }
            catch (Exception e) when (NonFatal(e))
            { log($"session reaper cancellation unavailable ({e.GetType().Name}); shutdown continues"); }
            try { if (loop is not null) { await loop; } }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception e) when (NonFatal(e))
            { log($"session reaper loop unavailable ({e.GetType().Name}); shutdown continues"); }
        }
        finally { stop.Dispose(); }
    }

    static bool NonFatal(Exception error) =>
        error is not (OutOfMemoryException or StackOverflowException or AccessViolationException)
        && (error is AggregateException aggregate ? aggregate.InnerExceptions.All(NonFatal)
            : error.InnerException is null || NonFatal(error.InnerException));
}
