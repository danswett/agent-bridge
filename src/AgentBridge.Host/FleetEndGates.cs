namespace AgentBridge.Host;

internal static class FleetEndGates
{
    sealed class Entry(int permits)
    {
        internal readonly SemaphoreSlim Semaphore = new(permits, permits);
        internal int Users;
    }

    static readonly Dictionary<string, Entry> entries = new(OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    internal static Task<IDisposable> RequestAsync(string folder, Guid request, CancellationToken cancellationToken = default) =>
        EnterAsync(folder, $"end-request-{request:D}", cancellationToken: cancellationToken);
    internal static Task<IDisposable> SessionAsync(string folder, string session, CancellationToken cancellationToken = default) =>
        EnterAsync(folder, $"end-session-{session.Replace("-", "")[..16]}", cancellationToken: cancellationToken);

    internal static async Task<IDisposable> EnterAsync(string folder, string domain, int permits = 1, CancellationToken cancellationToken = default)
    {
        var key = Path.Combine(Path.GetFullPath(folder), domain);
        Entry entry;
        lock (entries)
        {
            if (!entries.TryGetValue(key, out entry!)) { entries.Add(key, entry = new(permits)); }
            entry.Users++;
        }
        try { await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch { new Lease(key, entry).Dispose(acquired: false); throw; }
        return new Lease(key, entry);
    }

    sealed class Lease(string key, Entry entry) : IDisposable
    {
        int disposed;
        public void Dispose() => Dispose(acquired: true);
        internal void Dispose(bool acquired)
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) { return; }
            lock (entries)
            {
                if (acquired) { entry.Semaphore.Release(); }
                if (--entry.Users == 0)
                {
                    entries.Remove(key);
                    entry.Semaphore.Dispose();
                }
            }
        }
    }
}
