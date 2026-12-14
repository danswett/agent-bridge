using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Inbox.Store;
using AgentBridge.Transport.Tests;
using Xunit;

// L5 activation, session-adoption.md §9: no typing path (injector, doorbell, reply typing, clear-and-send) acts on an inbox-owned session.
// Every one of them types or reads through the host's IConsoleInjector, so the fence over it is the test's subject, fed by the real store.
public sealed class InboxOwnedConsoleFenceTests : IDisposable
{
    readonly string root = Path.Combine(AppContext.BaseDirectory, "console-fence-tests", Guid.NewGuid().ToString("N"));
    readonly List<string> logged = [];
    readonly Recorder inner = new();
    string? account = "acct";

    public void Dispose() { if (Directory.Exists(root)) { Directory.Delete(root, true); } }

    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task Nothing_is_typed_read_or_resized_in_an_inbox_owned_sessions_console_and_a_legacy_one_is_untouched()
    {
        using var inbox = new HostInbox(root, () => account, () => DateTimeOffset.UtcNow);
        var fence = Fence(inbox, new() { [10] = ["owned"], [20] = ["legacy"] });
        Assert.False(inbox.Owns("owned"));
        Assert.False(Directory.Exists(root)); // a host that never ran the pilot creates no store
        Assert.Equal(InjectionStatus.Typed, (await fence.InjectAsync(10, Keys())).Status);

        Assert.Null(inbox.OrCreate()!.SetOwner("owned", InputOwner.Legacy, InputOwner.Inbox));
        inner.Calls.Clear();
        var typed = await fence.InjectAsync(10, Keys());
        Assert.Equal((InjectionStatus.NothingTyped, false, false), (typed.Status, typed.EnterWritten, typed.SubmitWritten));
        Assert.Null((await fence.ReadScreenAsync(10)).Rows);
        Assert.Null((await fence.WidenAsync(10, DateTimeOffset.UtcNow, 200)).Columns);
        Assert.Null((await fence.SizeForLaunchAsync(10, DateTimeOffset.UtcNow, 200)).Columns);
        Assert.Empty(inner.Calls);
        Assert.Single(logged); // once per process, not per read

        Assert.Equal(InjectionStatus.Typed, (await fence.InjectAsync(20, Keys())).Status);
        Assert.Equal(["inject 20"], inner.Calls);
    }

    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_store_or_binding_that_cannot_be_read_refuses_and_so_does_a_sign_out_or_another_accounts_store()
    {
        using var inbox = new HostInbox(root, () => account, () => DateTimeOffset.UtcNow);
        Assert.Null(inbox.OrCreate()!.SetOwner("owned", InputOwner.Legacy, InputOwner.Inbox));
        var unbound = new InboxOwnedConsoleFence(inner, _ => throw new InvalidOperationException("discovery"), Owners(inbox), logged.Add);
        Assert.Equal(InjectionStatus.NothingTyped, (await unbound.InjectAsync(20, Keys())).Status);

        var fence = Fence(inbox, new() { [10] = ["owned"], [20] = ["legacy"] });
        Assert.Equal(InjectionStatus.Typed, (await fence.InjectAsync(20, Keys())).Status);
        // Signed out, the store on disk cannot be read, and its keepers may still hold sessions: nothing is typed, legacy or not.
        account = null;
        Assert.Equal(InjectionStatus.NothingTyped, (await fence.InjectAsync(10, Keys())).Status);
        Assert.Equal(InjectionStatus.NothingTyped, (await fence.InjectAsync(20, Keys())).Status);
        // Likewise another account's store beside the signed-in one's.
        account = "acct";
        Directory.CreateDirectory(Path.GetDirectoryName(InboxStore.FileOf(root, "other"))!);
        Assert.Equal(InjectionStatus.NothingTyped, (await fence.InjectAsync(20, Keys())).Status);
        Assert.Equal(["inject 20"], inner.Calls);
    }

    InboxOwnedConsoleFence Fence(HostInbox inbox, Dictionary<int, string[]> bound) =>
        new(inner, pid => bound.GetValueOrDefault(pid, []), Owners(inbox), logged.Add);

    InboxInputOwnership Owners(HostInbox inbox) => new(inbox.Owns, logged.Add);

    static KeyPlan Keys() => new([new KeySend("hi", true, 0, 0)]);

    sealed class Recorder : IConsoleInjector
    {
        public readonly List<string> Calls = [];

        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        { Calls.Add($"inject {processId}"); return Task.FromResult(new InjectionResult(InjectionStatus.Typed, "")); }

        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default)
        { Calls.Add($"read {processId}"); return Task.FromResult(new ConsoleScreen(["row"], null)); }

        public Task<ConsoleWidth> WidenAsync(int processId, DateTimeOffset createdAt, int columns, CancellationToken cancellationToken = default)
        { Calls.Add($"widen {processId}"); return Task.FromResult(new ConsoleWidth(columns, null, false)); }

        public Task<ConsoleWidth> SizeForLaunchAsync(int processId, DateTimeOffset createdAt, int columns, CancellationToken cancellationToken = default)
        { Calls.Add($"size {processId}"); return Task.FromResult(new ConsoleWidth(columns, null, false)); }
    }
}
