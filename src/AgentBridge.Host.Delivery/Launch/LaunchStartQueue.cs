namespace AgentBridge.Host.Delivery.Launch;

internal sealed class LaunchQueueException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

internal sealed record LaunchQueuePosition(int Position, DateTimeOffset QueuedSince, DateTimeOffset Deadline);

// Scheduling only: admission, durable intent and slot-time authority remain the caller's job.
internal sealed class LaunchStartQueue : IDisposable
{
    internal const int MaximumQueued = 32;
    internal static readonly TimeSpan MaximumWait = TimeSpan.FromMinutes(10);
    readonly Lock gate = new();
    readonly TimeProvider time;
    readonly int capacity;
    readonly TimeSpan maximumWait;
    readonly LinkedList<Waiting> pending = [];
    readonly HashSet<Guid> keys = [];
    Turn? active;
    bool blocked, disposed;

    sealed class Waiting(Guid key, DateTimeOffset since, DateTimeOffset deadline, long timestamp, TimeSpan waitFor)
    {
        public Guid Key { get; } = key;
        public DateTimeOffset Since { get; } = since;
        public DateTimeOffset Deadline { get; } = deadline;
        public long Timestamp { get; } = timestamp;
        public TimeSpan WaitFor { get; } = waitFor;
        public TaskCompletionSource<Turn> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LinkedListNode<Waiting>? Node { get; set; }
        public ITimer? Timer { get; set; }
        public CancellationTokenRegistration Cancellation { get; set; }
    }

    internal sealed class Turn(LaunchStartQueue owner, Guid key) : IDisposable
    {
        internal Guid Key { get; } = key;
        public void Dispose() => owner.Release(this);
    }

    public LaunchStartQueue(TimeProvider time, int capacity = MaximumQueued, TimeSpan? maximumWait = null)
    {
        ArgumentNullException.ThrowIfNull(time);
        if (capacity is < 1 or > MaximumQueued) { throw new ArgumentOutOfRangeException(nameof(capacity)); }
        var wait = maximumWait ?? MaximumWait;
        if (wait <= TimeSpan.Zero || wait > MaximumWait) { throw new ArgumentOutOfRangeException(nameof(maximumWait)); }
        (this.time, this.capacity, this.maximumWait) = (time, capacity, wait);
    }

    public Task<Turn> EnterAsync(Guid key, DateTimeOffset? deadline = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (key == Guid.Empty) { throw new ArgumentException("A launch needs a request key.", nameof(key)); }
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (keys.Contains(key)) { throw new InvalidOperationException("This launch already owns or awaits a start turn."); }
            Advance();
            var now = time.GetUtcNow();
            var until = now + maximumWait;
            if (deadline is { } shorter && shorter < until) { until = shorter; }
            if (until <= now) { return Task.FromException<Turn>(new LaunchQueueException("queue-timeout")); }
            if (pending.Count >= capacity) { return Task.FromException<Turn>(new LaunchQueueException("queue-full")); }
            var waiting = new Waiting(key, now, until, time.GetTimestamp(), until - now);
            keys.Add(key);
            waiting.Node = pending.AddLast(waiting);
            try
            {
                waiting.Timer = time.CreateTimer(_ => CheckDeadline(waiting), null,
                    Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                waiting.Cancellation = cancellationToken.Register(() => Cancel(waiting, cancellationToken));
                CheckDeadline(waiting);
            }
            catch
            {
                Remove(waiting);
                throw;
            }
            // Registration can synchronously cancel; never retain its timer or registration.
            if (waiting.Node.List is null) { Clean(waiting); }
            Advance();
            return waiting.Ready.Task;
        }
    }

    public void SetBlocked(bool value)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            blocked = value;
            Advance();
        }
    }

    public LaunchQueuePosition? Position(Guid key)
    {
        lock (gate)
        {
            var position = 0;
            foreach (var waiting in pending)
            {
                position++;
                if (waiting.Key == key) { return new(position, waiting.Since, waiting.Deadline); }
            }
            return null;
        }
    }

    void Cancel(Waiting waiting, CancellationToken token)
    {
        lock (gate)
        {
            if (waiting.Node?.List is null) { return; }
            Remove(waiting);
            waiting.Ready.TrySetCanceled(token);
            Advance();
        }
    }

    void Release(Turn turn)
    {
        lock (gate)
        {
            // A repeated Dispose must not release the next owner's turn.
            if (!ReferenceEquals(active, turn)) { return; }
            active = null;
            keys.Remove(turn.Key);
            Advance();
        }
    }

    void Advance()
    {
        if (disposed) { return; }
        var now = time.GetUtcNow();
        for (var node = pending.First; node is not null;)
        {
            var next = node.Next;
            var waiting = node.Value;
            if (waiting.Deadline <= now || time.GetElapsedTime(waiting.Timestamp) >= waiting.WaitFor)
            {
                Remove(waiting);
                waiting.Ready.TrySetException(new LaunchQueueException("queue-timeout"));
            }
            node = next;
        }
        if (active is not null || blocked || pending.First is not { } first) { return; }
        var ready = first.Value;
        pending.Remove(first);
        Clean(ready);
        active = new Turn(this, ready.Key);
        ready.Ready.TrySetResult(active);
    }

    void CheckDeadline(Waiting waiting)
    {
        lock (gate)
        {
            if (waiting.Node?.List is null) { return; }
            var wall = waiting.Deadline - time.GetUtcNow();
            var elapsed = waiting.WaitFor - time.GetElapsedTime(waiting.Timestamp);
            var left = wall < elapsed ? wall : elapsed;
            if (left <= TimeSpan.Zero)
            {
                Remove(waiting);
                waiting.Ready.TrySetException(new LaunchQueueException("queue-timeout"));
                Advance();
            }
            else { waiting.Timer!.Change(left, Timeout.InfiniteTimeSpan); }
        }
    }

    void Remove(Waiting waiting)
    {
        if (waiting.Node?.List is not null) { pending.Remove(waiting.Node); }
        keys.Remove(waiting.Key);
        Clean(waiting);
    }

    static void Clean(Waiting waiting)
    {
        waiting.Timer?.Dispose();
        // Dispose could wait for a callback which itself needs gate.
        waiting.Cancellation.Unregister();
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) { return; }
            disposed = true;
            while (pending.First is { } first)
            {
                var waiting = first.Value;
                Remove(waiting);
                waiting.Ready.TrySetException(new ObjectDisposedException(nameof(LaunchStartQueue)));
            }
        }
    }
}
