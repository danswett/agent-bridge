using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Inbox.Store;
using AgentBridge.Transport.Tests;
using Xunit;

// L5 pilot (1): the persisted inputOwner is the ownership every legacy typing route consults.
public sealed class InboxInputOwnershipTests : IDisposable
{
    readonly string root = Path.Combine(AppContext.BaseDirectory, "input-ownership-tests", Guid.NewGuid().ToString("N"));
    readonly List<string> logged = [];

    public void Dispose() { if (Directory.Exists(root)) { Directory.Delete(root, true); } }

    [WindowsFact("the inbox store is DPAPI-sealed")]
    public void Only_a_session_the_gate_persists_as_inbox_owned_is_and_no_store_is_legacy()
    {
        using var store = InboxStore.Open(root, "acct", () => DateTimeOffset.UtcNow);
        var ownership = new InboxInputOwnership(() => store, logged.Add);
        Assert.False(ownership.InboxOwns("s1"));
        Assert.Null(store.SetOwner("s1", InputOwner.Legacy, InputOwner.Inbox));
        Assert.Equal((true, false), (ownership.InboxOwns("s1"), ownership.InboxOwns("s2")));
        Assert.False(new InboxInputOwnership(() => null, logged.Add).InboxOwns("s1"));
        Assert.Empty(logged);
    }

    [WindowsFact("the inbox store is DPAPI-sealed")]
    public void An_unreadable_store_refuses_legacy_typing_and_says_so_once_per_failure()
    {
        var broken = true;
        using var store = InboxStore.Open(root, "acct", () => DateTimeOffset.UtcNow);
        var ownership = new InboxInputOwnership(() => broken ? throw new IOException("locked") : store, logged.Add);
        Assert.True(ownership.InboxOwns("s1"));
        Assert.True(ownership.InboxOwns("s2"));
        Assert.Single(logged);
        broken = false;
        Assert.False(ownership.InboxOwns("s1"));
        broken = true;
        Assert.True(ownership.InboxOwns("s1"));
        Assert.Equal(2, logged.Count);
    }

    // Q13 P1: Read tells unreadable apart from owned, per call, so callers never report "still running" for a store they could not read.
    [Fact]
    public void Read_separates_an_unreadable_store_from_an_owned_session()
    {
        var broken = true;
        var ownership = new InboxInputOwnership(id => broken ? throw new IOException("locked") : id == "s1", logged.Add);
        Assert.Equal(new OwnershipRead(false, "IOException"), ownership.Read("s1"));
        Assert.True(ownership.InboxOwns("s1"));
        broken = false;
        Assert.Equal((new OwnershipRead(true, null), new OwnershipRead(false, null)), (ownership.Read("s1"), ownership.Read("s2")));
    }

    // #8484 review: HostInbox.Owns wraps a store failure, so the cause named is the inner one, not the wrapper.
    [Fact]
    public void Read_names_the_cause_a_wrapping_store_failure_carries()
    {
        var ownership = new InboxInputOwnership(_ => throw new InvalidOperationException("an inbox store cannot be read", new IOException("locked")), logged.Add);
        Assert.Equal(new OwnershipRead(false, "IOException"), ownership.Read("s1"));
        Assert.EndsWith(": IOException", Assert.Single(logged));
    }
}
