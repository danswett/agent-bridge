namespace AgentBridge.Host.Fleet;

// Whether the captured local view must match the latest stream and presence snapshots.
// `fresh: true` refuses publication lag; it requests no new relay observation (docs/design/local-fleet-registry.md).
// Flows with the async call, and is restored when the op returns.
static class RegistryReads
{
    static readonly AsyncLocal<bool> fresh = new();
    public static bool FreshRequested => fresh.Value;

    public static IDisposable Scope(bool requested)
    {
        var before = fresh.Value;
        fresh.Value = requested;
        return new Restore(before);
    }

    sealed class Restore(bool before) : IDisposable { public void Dispose() => fresh.Value = before; }
}
