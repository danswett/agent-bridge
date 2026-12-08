using System.Text.Json;
using System.Threading.Channels;

namespace AgentBridge.Transport;

internal sealed class RelayRegistryStream
{
    readonly RelayRegistryCache cache = new();
    readonly CancellationTokenSource stop = new();
    readonly Channel<bool> resync = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    readonly Func<CancellationToken, Task> subscribe;
    readonly Func<CancellationToken, Task<IReadOnlyList<JsonElement>>> read;
    readonly Action<string> failed;
    int started, stopped;
    string? error = "not-ready";
    public RelayRegistrySnapshot? Snapshot => cache.Snapshot;
    public string? Error => Volatile.Read(ref error) ?? (Snapshot is null ? "resync" : null);
    public Task Completion { get; private set; } = Task.CompletedTask;
    public event Action? Changed;

    public RelayRegistryStream(Func<CancellationToken, Task> subscribe,
        Func<CancellationToken, Task<IReadOnlyList<JsonElement>>> read, Action<string> failed)
    {
        this.subscribe = subscribe; this.read = read; this.failed = failed;
        cache.ResyncNeeded += () => resync.Writer.TryWrite(true);
    }

    public void Start(bool supported)
    {
        if (Volatile.Read(ref stopped) != 0 || Interlocked.Exchange(ref started, 1) != 0) { return; }
        if (!supported) { Volatile.Write(ref error, "unsupported"); return; }
        Completion = RunAsync();
    }

    public void ApplyChanged(JsonElement frame)
    {
        var previous = Snapshot;
        cache.ApplyChanged(frame);
        if (!ReferenceEquals(previous, Snapshot)) { Changed?.Invoke(); }
    }

    async Task RunAsync()
    {
        try
        {
            var lease = cache.BeginBaseline();
            await subscribe(stop.Token).WaitAsync(stop.Token);
            var retried = false;
            while (true)
            {
                var frames = await read(stop.Token).WaitAsync(stop.Token);
                if (!cache.CompleteBaseline(lease, frames, out var interrupted))
                {
                    stop.Token.ThrowIfCancellationRequested();
                    if (interrupted && !retried)
                    {
                        // The failed lease's resync signal is satisfied by this one replacement.
                        while (resync.Reader.TryRead(out _)) { }
                        lease = cache.BeginBaseline();
                        retried = true;
                        continue;
                    }
                    throw new InvalidOperationException(interrupted ? "registry baseline interrupted repeatedly" : "invalid registry baseline");
                }
                Volatile.Write(ref error, null);
                Changed?.Invoke();
                // Cache notifications run outside its lock and may outlive their failed lease.
                do { await resync.Reader.ReadAsync(stop.Token); } while (cache.Snapshot is not null);
                lease = cache.BeginBaseline();
                retried = false;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or InvalidOperationException or TimeoutException or OperationCanceledException or ObjectDisposedException or System.Net.WebSockets.WebSocketException)
        {
            Volatile.Write(ref error, e.Message);
            failed(e.Message);
        }
        finally { cache.Invalidate(); Changed?.Invoke(); }
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0) { return; }
        stop.Cancel();
        cache.Invalidate();
        if (Error is null or "not-ready" or "resync") { Volatile.Write(ref error, "disconnected"); }
        Changed?.Invoke();
    }
}

internal sealed class RegistryReply(bool includeKnown)
{
    public readonly List<JsonElement> Machines = [];
    public readonly TaskCompletionSource<IReadOnlyList<JsonElement>> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly bool IncludeKnown = includeKnown;
    int bytes;
    public void Add(JsonElement frame)
    {
        if (Done.Task.IsCompleted) { return; }
        var size = System.Text.Encoding.UTF8.GetByteCount(frame.GetRawText());
        if (Machines.Count >= 256 || size > 8 * 1024 * 1024 - bytes)
        {
            // A per-read budget is not a malformed socket: fail this caller, not every request.
            Machines.Clear();
            Done.TrySetException(new InvalidOperationException("registry baseline too large"));
            return;
        }
        bytes += size;
        Machines.Add(frame.Clone());
    }
}
