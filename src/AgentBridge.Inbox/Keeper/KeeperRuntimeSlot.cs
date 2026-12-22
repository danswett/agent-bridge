namespace AgentBridge.Inbox.Keeper;

// N1d (#8312 HnAFw): the keeper's current runtime, which a reload replaces. A replacement and the keeper's end take turns: an end heard
// during a replacement waits for it and ends what it started, and no replacement starts after an end.
public sealed class KeeperRuntimeSlot<T>(T first) where T : class, IAsyncDisposable
{
    readonly SemaphoreSlim turn = new(1, 1);
    T? current = first;
    bool ended;
    public T? Current => Volatile.Read(ref current);

    public async Task<T> ReplaceAsync(Func<T> start, CancellationToken ct)
    {
        await turn.WaitAsync(ct);
        try
        {
            if (Volatile.Read(ref ended)) { throw new OperationCanceledException("keeper: ended"); }
            var old = current;
            Volatile.Write(ref current, null); // the old one's exit is not the keeper's
            if (old is not null) { await old.DisposeAsync(); }
            Volatile.Write(ref current, start());
            return current!;
        }
        finally { turn.Release(); }
    }

    // The current runtime stays current once ended, so its exit is still the keeper's.
    public async Task EndAsync()
    {
        Volatile.Write(ref ended, true);
        await turn.WaitAsync();
        try { if (current is { } r) { await r.DisposeAsync(); } }
        finally { turn.Release(); }
    }
}
