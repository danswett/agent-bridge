namespace AgentBridge.Inbox.Keeper;

// N1d (#8312 HnAFw): the keeper's current runtime, which a reload replaces.
public sealed class KeeperRuntimeSlot<T>(T first) where T : class, IAsyncDisposable
{
    T? current = first;
    public T? Current => Volatile.Read(ref current);

    public async Task<T> ReplaceAsync(Func<T> start, CancellationToken ct)
    {
        var old = current;
        current = null;
        if (old is not null) { await old.DisposeAsync(); }
        return current = start();
    }

    public async Task EndAsync()
    {
        if (current is { } r) { await r.DisposeAsync(); }
    }
}
