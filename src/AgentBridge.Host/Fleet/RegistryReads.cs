using System.Runtime.CompilerServices;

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
        return new Restore(() => fresh.Value = before);
    }

    // One lookup's first relay account, shared by its backoff retries: a later attempt on another account is notSameAccount.
    static readonly AsyncLocal<StrongBox<string?>?> account = new();
    public static StrongBox<string?>? LookupAccount => account.Value;

    public static IDisposable PinAccount()
    {
        var before = account.Value;
        account.Value = new();
        return new Restore(() => account.Value = before);
    }

    sealed class Restore(Action undo) : IDisposable { public void Dispose() => undo(); }
}