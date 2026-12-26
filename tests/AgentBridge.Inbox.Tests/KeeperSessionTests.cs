using AgentBridge.Inbox.Launch;
using AgentBridge.Inbox.Store;
using Xunit;

// L3 of headless launch (inbox-contract §6, agreed with MESSAGING Dec 13 17:57): after ACP session/new, the keeper names its session with
// keeper.session. Only the keeper registered for that request may, and the session's input is inbox-owned from then on, persisted before
// anything is published or any prompt goes in.
public sealed class KeeperSessionTests : IDisposable
{
    readonly string root = Path.Combine(AppContext.BaseDirectory, "keeper-session-tests", Guid.NewGuid().ToString("N"));
    readonly DateTimeOffset now = new(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);
    readonly Guid request = Guid.NewGuid();
    const string Session = "6c3f8d2e-1b4a-4f5e-9a7b-2d1c0e9f8a76", Keeper = "4242:638000000000000000";
    InboxStore store = null!;
    HeadlessLaunch launch = null!;

    public void Dispose()
    {
        store.Dispose();
        if (Directory.Exists(root)) { Directory.Delete(root, true); }
    }

    sealed class Spawner : IKeeperSpawner
    {
        public Guid Nonce;
        public Task SpawnAsync(Guid requestId, Guid nonce, CancellationToken ct) { Nonce = nonce; return Task.CompletedTask; }
    }

    async Task<Guid> Registered(bool register = true)
    {
        store = OperatingSystem.IsWindows() ? InboxStore.Open(root, "acct", () => now) : InboxStore.Open(root, "acct", () => now, (key, _) => key);
        var spawner = new Spawner();
        launch = new HeadlessLaunch(store, spawner, () => now);
        await launch.LaunchAsync(request);
        if (register) { Assert.Null(launch.Register(request, spawner.Nonce, Keeper)); }
        return spawner.Nonce;
    }

    [Fact]
    public async Task The_registered_keeper_names_its_session_and_the_session_is_inbox_owned()
    {
        await Registered();

        Assert.Null(launch.CommitSession(request, Keeper, Session));
        Assert.Equal(InputOwner.Inbox, store.OwnerOf(Session));
        // The same keeper naming the same session again (a retry after a lost ack) is acked again.
        Assert.Null(launch.CommitSession(request, Keeper, Session));
    }

    // #9904 item 1: an ended launch is refused as ended, not reported as still starting.
    [Fact]
    public async Task An_ended_launch_reports_ended_not_starting()
    {
        await Registered();
        Assert.Null(launch.CommitSession(request, Keeper, Session));
        Assert.Equal(0, store.EndSession(request, Keeper));
        Assert.Equal(new LaunchReply(LaunchStatus.Refused, LaunchRow.EndedCode), launch.Status(request));
        Assert.Equal(new LaunchReply(LaunchStatus.Refused, LaunchRow.EndedCode), await launch.LaunchAsync(request));
    }

    [Fact]
    public async Task Only_the_registered_keeper_of_that_request_may_name_a_session()
    {
        var nonce = await Registered(register: false);
        Assert.Equal("not-registered", launch.CommitSession(request, Keeper, Session));
        Assert.Equal("unknown-request", launch.CommitSession(Guid.NewGuid(), Keeper, Session));

        Assert.Null(launch.Register(request, nonce, Keeper));
        Assert.Equal("wrong-keeper", launch.CommitSession(request, "4343:638000000000000000", Session));
        Assert.Equal(InputOwner.Legacy, store.OwnerOf(Session));
    }

    [Fact]
    public async Task A_session_already_inbox_owned_by_another_launch_is_refused()
    {
        await Registered();
        Assert.Null(store.SetOwner(Session, InputOwner.Legacy, InputOwner.Inbox));

        Assert.Equal("session-owned", launch.CommitSession(request, Keeper, Session));
    }

    // The launch row records the named session, so a live keeper reattaching after a host restart re-asserts its session and is acked again,
    // its registration replay still matches, and the session is found by its launch; another session for the launch is refused.
    [Fact]
    public async Task After_a_host_restart_the_keeper_re_asserts_its_session_and_its_registration_still_replays()
    {
        var nonce = await Registered();
        Assert.Null(launch.CommitSession(request, Keeper, Session));

        var restarted = new HeadlessLaunch(store, new Spawner(), () => now);
        Assert.Null(restarted.Register(request, nonce, Keeper));
        Assert.Null(restarted.CommitSession(request, Keeper, Session));
        Assert.Equal("session-named", restarted.CommitSession(request, Keeper, "0e7a2b1c-3d4f-4a5b-8c6d-7e8f9a0b1c2d"));
        Assert.Equal((Keeper, Session), (store.Launch(request)!.Keeper, store.Launch(request)!.Session));
        Assert.Equal(request, store.LaunchOf(Session));
        Assert.Null(store.LaunchOf("%"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a session id")]
    [InlineData("6C3F8D2E-1B4A-4F5E-9A7B-2D1C0E9F8A76")]
    public async Task Anything_but_a_canonical_session_id_is_refused(string session)
    {
        await Registered();
        Assert.Equal("bad-session", launch.CommitSession(request, Keeper, session));
    }
}
