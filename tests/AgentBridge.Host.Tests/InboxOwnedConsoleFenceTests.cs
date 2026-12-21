using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Inbox.Store;
using AgentBridge.Protocol;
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

        var fence = Fence(inbox, new() { [10] = ["owned"], [20] = ["legacy"], [30] = ["theirs"] });
        Assert.Equal(InjectionStatus.Typed, (await fence.InjectAsync(20, Keys())).Status);
        // #7788: signed out, the store on disk is read read-only for its rows, and its keepers may still hold sessions: only those are fenced.
        account = null;
        Assert.Equal(InjectionStatus.NothingTyped, (await fence.InjectAsync(10, Keys())).Status);
        Assert.Equal(InjectionStatus.Typed, (await fence.InjectAsync(20, Keys())).Status);
        // Likewise another account's store beside the signed-in one's: its row fences, its absence does not.
        account = "acct";
        using (var other = InboxStore.Open(root, "other", () => DateTimeOffset.UtcNow))
        { Assert.Null(other.SetOwner("theirs", InputOwner.Legacy, InputOwner.Inbox)); }
        Assert.Equal(InjectionStatus.NothingTyped, (await fence.InjectAsync(30, Keys())).Status);
        Assert.Equal(InjectionStatus.Typed, (await fence.InjectAsync(20, Keys())).Status);
        Assert.Null(inbox.Attention);
        // A store that cannot be read even read-only still refuses every session, and is host attention.
        Directory.CreateDirectory(Path.Combine(root, new string('b', 32)));
        Assert.Equal(InjectionStatus.NothingTyped, (await fence.InjectAsync(20, Keys())).Status);
        Assert.StartsWith("Inbox store unreadable", inbox.Attention);
        Assert.Equal(["inject 20", "inject 20", "inject 20"], inner.Calls);
    }

    // #7788: the signed-in account's store that cannot open (here a body key DPAPI cannot unwrap) still answers ownership read-only, while
    // inbox delivery to its sessions stays unavailable and the fault is host attention; one with a schema the host does not know fails closed.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task The_signed_in_store_that_cannot_open_still_fences_its_sessions_and_delivery_stays_unavailable()
    {
        using (var first = new HostInbox(root, () => account, () => DateTimeOffset.UtcNow))
        { Assert.Null(first.OrCreate()!.SetOwner("owned", InputOwner.Legacy, InputOwner.Inbox)); }
        Sql("UPDATE meta SET value = x'00' WHERE name = 'body-key'");
        List<string> raised = [];
        var changes = 0;
        using var inbox = new HostInbox(root, () => account, () => DateTimeOffset.UtcNow, raised.Add);
        inbox.Changed += () => changes++;
        var fence = Fence(inbox, new() { [10] = ["owned"], [20] = ["legacy"] });

        Assert.Equal(InjectionStatus.NothingTyped, (await fence.InjectAsync(10, Keys())).Status);
        Assert.Equal(InjectionStatus.Typed, (await fence.InjectAsync(20, Keys())).Status);
        Assert.StartsWith("Inbox store for the signed-in account cannot open", inbox.Attention);
        Assert.Single(raised); // raised once, not per read
        // Each raise and clear tells host.status; a fault alternating with a clear (signed out, the store is read by path) logs once.
        account = null;
        Assert.Equal(InjectionStatus.NothingTyped, (await fence.InjectAsync(10, Keys())).Status);
        Assert.Null(inbox.Attention);
        account = "acct";
        Assert.Equal(InjectionStatus.NothingTyped, (await fence.InjectAsync(10, Keys())).Status);
        Assert.Equal((1, 3), (raised.Count, changes));
        var delivery = new HostInboxDelivery(inbox, () => account, () => null, (_, _) => Task.FromResult(true), () => DateTimeOffset.UtcNow, logged.Add);
        var reply = await delivery.ReplyAsync(new() { Id = "owned", Request = Guid.NewGuid().ToString(), Text = "next" }, "phone", default);
        Assert.Equal((AnswerOutcome.Busy, "inbox:unavailable"), (reply.Outcome, reply.Reason));

        Sql("PRAGMA user_version=99");
        Assert.Equal(InjectionStatus.NothingTyped, (await fence.InjectAsync(20, Keys())).Status);
        Assert.StartsWith("Inbox store unreadable", inbox.Attention);
    }

    void Sql(string text)
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={InboxStore.FileOf(root, "acct")};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = text;
        command.ExecuteNonQuery();
    }

    // The production layout once a keeper has drained: KeeperCommand's drain-locks folder sits beside the stores. It is not another
    // account's store, so a legacy session stays typed and only the owned one is fenced; a folder shaped as a store still refuses.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task The_keepers_drain_locks_folder_beside_the_stores_leaves_a_legacy_session_typed()
    {
        using var inbox = new HostInbox(root, () => account, () => DateTimeOffset.UtcNow);
        Assert.Null(inbox.OrCreate()!.SetOwner("owned", InputOwner.Legacy, InputOwner.Inbox));
        Directory.CreateDirectory(Path.Combine(root, "drain-locks"));
        var fence = Fence(inbox, new() { [10] = ["owned"], [20] = ["legacy"] });

        Assert.Equal((true, false), (inbox.Owns("owned"), inbox.Owns("legacy")));
        Assert.Equal(InjectionStatus.Typed, (await fence.InjectAsync(20, Keys())).Status);
        Assert.Equal(InjectionStatus.NothingTyped, (await fence.InjectAsync(10, Keys())).Status);
        Assert.Equal(["inject 20"], inner.Calls);

        Directory.CreateDirectory(Path.Combine(root, new string('A', 32)));
        Assert.Throws<InvalidOperationException>(() => inbox.Owns("legacy"));
        Assert.Equal(InjectionStatus.NothingTyped, (await fence.InjectAsync(20, Keys())).Status);
        Assert.Equal(["inject 20"], inner.Calls);
    }

    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_session_that_becomes_inbox_owned_while_its_typing_waits_for_the_slot_is_not_typed_into()
    {
        using var inbox = new HostInbox(root, () => account, () => DateTimeOffset.UtcNow);
        var store = inbox.OrCreate()!;
        var fence = Fence(inbox, new() { [10] = ["owned"] });
        inner.Waiting = () => store.SetOwner("owned", InputOwner.Legacy, InputOwner.Inbox);

        var typed = await fence.InjectAsync(10, Keys() with { Proceed = () => null });
        Assert.Equal((InjectionStatus.NothingTyped, InboxOwnedConsoleFence.Refusal), (typed.Status, typed.Detail));
        Assert.Empty(inner.Calls);
        Assert.Null(inner.Last!.Final); // a legacy plan reaches the worker without a Final it did not have

        var final = Keys() with { Final = () => null };
        inner.Waiting = null;
        await fence.InjectAsync(20, final);
        Assert.Null(inner.Last!.Final!());
        Assert.Equal(["inject 20"], inner.Calls);
    }

    InboxOwnedConsoleFence Fence(HostInbox inbox, Dictionary<int, string[]> bound) =>
        new(inner, pid => bound.GetValueOrDefault(pid, []), Owners(inbox), logged.Add);

    InboxInputOwnership Owners(HostInbox inbox) => new(inbox.Owns, logged.Add);

    static KeyPlan Keys() => new([new KeySend("hi", true, 0, 0)]);

    sealed class Recorder : IConsoleInjector
    {
        public readonly List<string> Calls = [];

        public Action? Waiting;
        public KeyPlan? Last;

        // As the worker does: the plan's Proceed is asked once the typing slot is held, which may have meant a wait behind another delivery.
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            Waiting?.Invoke();
            Last = plan;
            if (plan.Proceed?.Invoke() is { } stop) { return Task.FromResult(new InjectionResult(InjectionStatus.NothingTyped, stop)); }
            Calls.Add($"inject {processId}");
            return Task.FromResult(new InjectionResult(InjectionStatus.Typed, ""));
        }

        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default)
        { Calls.Add($"read {processId}"); return Task.FromResult(new ConsoleScreen(["row"], null)); }

        public Task<ConsoleWidth> WidenAsync(int processId, DateTimeOffset createdAt, int columns, CancellationToken cancellationToken = default)
        { Calls.Add($"widen {processId}"); return Task.FromResult(new ConsoleWidth(columns, null, false)); }

        public Task<ConsoleWidth> SizeForLaunchAsync(int processId, DateTimeOffset createdAt, int columns, CancellationToken cancellationToken = default)
        { Calls.Add($"size {processId}"); return Task.FromResult(new ConsoleWidth(columns, null, false)); }
    }
}
