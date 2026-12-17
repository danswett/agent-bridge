using AgentBridge.Inbox.Launch;
using AgentBridge.Inbox.Store;
using Xunit;

// L1 (inbox-contract §6, §7.6): keeper.register admits only the process the host spawned for the request and nonce, or an ack replay
// from the process whose identity the row holds.
public sealed class KeeperRegistrationTests : IDisposable
{
    readonly string root = Path.Combine(AppContext.BaseDirectory, "keeper-registration-tests", Guid.NewGuid().ToString("N"));
    readonly DateTimeOffset now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    readonly Guid request = Guid.NewGuid();
    readonly List<(Guid Request, Guid Nonce)> started = [];
    InboxStore? store;

    public void Dispose()
    {
        store?.Dispose();
        if (Directory.Exists(root)) { Directory.Delete(root, true); }
    }

    (HeadlessLaunch Launch, KeeperSpawner Spawner, KeeperRegistration Registration) Host(KeeperProcess process)
    {
        store?.Dispose();
        store = OperatingSystem.IsWindows() ? InboxStore.Open(root, "acct", () => now) : InboxStore.Open(root, "acct", () => now, (key, _) => key);
        var spawner = new KeeperSpawner((r, n, _) => { started.Add((r, n)); return Task.FromResult(process); });
        var launch = new HeadlessLaunch(store, spawner, () => now);
        return (launch, spawner, new KeeperRegistration(launch, spawner, store));
    }

    static readonly KeeperProcess Keeper = new(4242, new DateTimeOffset(2026, 12, 13, 11, 59, 0, TimeSpan.Zero));

    [Fact]
    public async Task Only_the_spawned_process_registers_and_its_identity_is_committed()
    {
        var (launch, _, registration) = Host(Keeper);
        await launch.LaunchAsync(request);
        var nonce = Assert.Single(started).Nonce;
        Assert.Equal(KeeperRegistration.NotSpawned, await registration.RegisterAsync(request, nonce, Keeper with { Pid = 4243 }));
        Assert.Equal(KeeperRegistration.NotSpawned, await registration.RegisterAsync(request, nonce, Keeper with { StartedAt = Keeper.StartedAt.AddSeconds(1) }));
        Assert.Equal(KeeperRegistration.NotSpawned, await registration.RegisterAsync(request, nonce, null));
        Assert.Equal(KeeperRegistration.NotSpawned, await registration.RegisterAsync(request, Guid.NewGuid(), Keeper));
        Assert.Null(await registration.RegisterAsync(request, nonce, Keeper));
        Assert.Equal(Keeper.Identity, store!.Launch(request)!.Keeper);
        Assert.Null(await registration.RegisterAsync(request, nonce, Keeper));
    }

    // The keeper can connect before Process.Start returns: its registration waits for the spawn and is admitted.
    [Fact]
    public async Task A_keeper_that_registers_while_its_spawn_is_still_starting_is_admitted()
    {
        store = OperatingSystem.IsWindows() ? InboxStore.Open(root, "acct", () => now) : InboxStore.Open(root, "acct", () => now, (key, _) => key);
        KeeperRegistration registration = null!;
        Task<string?>? early = null;
        var spawner = new KeeperSpawner(async (r, n, _) =>
        {
            early = registration.RegisterAsync(r, n, Keeper);
            await Task.Delay(50);
            return Keeper;
        });
        var launch = new HeadlessLaunch(store, spawner, () => now);
        registration = new KeeperRegistration(launch, spawner, store);
        await launch.LaunchAsync(request);
        Assert.Null(await early!);
        Assert.Equal(Keeper.Identity, store.Launch(request)!.Keeper);
    }

    // A late original whose row was given up after a restart (inbox-contract §7.6) is told so, not keeper-not-spawned, though nothing spawned it.
    [Fact]
    public async Task After_a_restart_a_given_up_row_refuses_its_late_original_as_given_up()
    {
        var (launch, _, _) = Host(Keeper);
        await launch.LaunchAsync(request);
        var nonce = Assert.Single(started).Nonce;
        var (_, _, registration) = Host(Keeper);
        Assert.True(store!.GiveUpStarting(request, nonce));
        Assert.Equal(LaunchRow.GiveUpCode, await registration.RegisterAsync(request, nonce, Keeper));
        Assert.Equal("", store.Launch(request)!.Keeper);
    }

    [Fact]
    public async Task After_a_restart_the_registered_keeper_is_acked_again_and_an_unregistered_one_is_refused()
    {
        var (launch, _, registration) = Host(Keeper);
        await launch.LaunchAsync(request);
        var nonce = Assert.Single(started).Nonce;
        Assert.Null(await registration.RegisterAsync(request, nonce, Keeper));
        var (_, _, restarted) = Host(Keeper);
        Assert.Null(await restarted.RegisterAsync(request, nonce, Keeper));
        Assert.Equal(KeeperRegistration.NotSpawned, await restarted.RegisterAsync(request, nonce, Keeper with { Pid = 5000 }));

        var other = Guid.NewGuid();
        var (launch2, _, registration2) = Host(Keeper);
        await launch2.LaunchAsync(other);
        var otherNonce = started[^1].Nonce;
        var (_, _, afterRestart) = Host(Keeper);
        Assert.Equal(KeeperRegistration.NotSpawned, await afterRestart.RegisterAsync(other, otherNonce, Keeper));
        Assert.Null(store!.Launch(other)!.Keeper);
    }
}