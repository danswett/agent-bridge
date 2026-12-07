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
    public string? Error => Volatile.Read(ref error);
    public Task Completion { get; private set; } = Task.CompletedTask;
    public event Action? Changed;

    public RelayRegistryStream(Func<CancellationToken, Task> subscribe,
        Func<CancellationToken, Task<IReadOnlyList<JsonElement>>> read, Action<string> failed)
    {
        this.subscribe = subscribe; this.read = read; this.failed = failed;
        cache.ResyncNeeded += () => { Volatile.Write(ref error, "resync"); resync.Writer.TryWrite(true); };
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
            while (true)
            {
                var frames = await read(stop.Token).WaitAsync(stop.Token);
                if (!cache.CompleteBaseline(lease, frames))
                {
                    stop.Token.ThrowIfCancellationRequested();
                    throw new InvalidOperationException("invalid registry baseline");
                }
                Volatile.Write(ref error, null);
                Changed?.Invoke();
                await resync.Reader.ReadAsync(stop.Token);
                lease = cache.BeginBaseline();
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
        var size = System.Text.Encoding.UTF8.GetByteCount(frame.GetRawText());
        if (Machines.Count >= 256 || size > 8 * 1024 * 1024 - bytes) { throw new InvalidOperationException("registry baseline too large"); }
        bytes += size;
        Machines.Add(frame.Clone());
    }
}
