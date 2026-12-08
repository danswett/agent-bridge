using System.Text.Json;
using System.Threading.Channels;

namespace AgentBridge.Transport.Tests;

// In-memory relay callbacks exercise the real subscription/bootstrap owner without sockets.
public sealed class OfflineRegistryStream : IAsyncDisposable
{
    readonly RelayRegistryStream stream;
    readonly Channel<TaskCompletionSource<IReadOnlyList<JsonElement>>> reads = Channel.CreateUnbounded<TaskCompletionSource<IReadOnlyList<JsonElement>>>();
    readonly Channel<bool> updates = Channel.CreateUnbounded<bool>();
    int gets;
    public int Gets => Volatile.Read(ref gets);
    public RelayRegistrySnapshot? Snapshot => stream.Snapshot;
    public event Action? Changed;

    public OfflineRegistryStream()
    {
        stream = new(_ => Task.CompletedTask, _ =>
        {
            Interlocked.Increment(ref gets);
            var read = new TaskCompletionSource<IReadOnlyList<JsonElement>>(TaskCreationOptions.RunContinuationsAsynchronously);
            reads.Writer.TryWrite(read);
            return read.Task;
        }, why => updates.Writer.TryComplete(new InvalidOperationException(why)));
        stream.Changed += () => { Changed?.Invoke(); updates.Writer.TryWrite(true); };
    }

    public void Start() => stream.Start(true);
    public void Change(JsonElement frame) => stream.ApplyChanged(frame);
    public async Task Baseline(IReadOnlyList<JsonElement> frames)
    {
        var read = await reads.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        while (updates.Reader.TryRead(out _)) { }
        read.SetResult(frames);
        await updates.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }
    public async ValueTask DisposeAsync() { stream.Stop(); await stream.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
}
