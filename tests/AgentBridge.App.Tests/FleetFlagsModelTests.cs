using AgentBridge.App.Core;
using AgentBridge.Protocol;
using Xunit;

// Settings > Fleet flags (#6873 slice 2): the person sets both switches through this host's person-only fleet.flags.set, and each
// host's row is what that host's own hello says it reads, never what was sent. Anything not plainly on shows off.
[Trait("Category", "Network")]
public sealed class FleetFlagsModelTests : IAsyncLifetime
{
    const string Origin = "0123456789abcdef0123456789abcdef";
    readonly FakeHost host = new();
    HostConnection connection = null!;

    public async Task InitializeAsync()
    {
        host.On(FleetFlagsRead.SetOp, d => new { v = 1, version = 7, messaging = d.GetProperty("messaging").GetString(), relay = d.GetProperty("relay").GetString() });
        host.Start();
        connection = host.Connect();
        await Wait.UntilAsync(() => connection.State == LinkState.Connected, "connected");
    }

    public async Task DisposeAsync() { await connection.DisposeAsync(); await host.DisposeAsync(); }

    static MachineInfo Said(FleetFlagsRead? read) => new("id", "PC", "windows", "0.1.0", FleetFlags: read);

    [Fact]
    public void Each_hosts_row_is_its_own_read_and_anything_unclear_is_off()
    {
        var model = new FleetFlagsModel(connection)
        {
            Hosts = () =>
            [
                ("Desk", Said(new("set", 3, "off", "on", Origin)), true),
                ("Laptop", Said(new("unreadable", 0, "off", "off")), true),
                ("Lab", Said(new("future", 9, "on", "on", Origin)), true),
                ("Old", Said(null), true),
                ("Away", Said(new("unset", 0, "on", "on")), false),
            ],
        };
        Assert.Equal(
        [
            "Desk: messaging off, relay on (version 3, set by 01234567)",
            "Laptop: messaging off, relay off (its record is unreadable, so both are off until a valid one is set)",
            "Lab: messaging off, relay off (version 9, set by 01234567)",
            "Old: does not say what it reads (a host from before this setting)",
            "Away: messaging on, relay on (never set) - not connected, last said",
        ], model.Rows);
    }

    // #7700 (Battery B5): the shown section redraws when a host's link or hello changes, not on a timer that finds nothing new.
    [Fact]
    public async Task A_hosts_link_change_tells_the_section_with_no_timer()
    {
        var main = new MainViewModel(connection, new CardContext { Deliveries = new Deliveries(connection, new LockedDispatcher()), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection }, new UsageViewModel());
        var model = new FleetFlagsModel(connection);
        model.Follow(main);
        Assert.DoesNotContain("not connected", Assert.Single(model.Rows));
        var changed = 0;
        model.Changed += () => Interlocked.Increment(ref changed);

        await host.StopAsync();
        await Wait.UntilAsync(() => Volatile.Read(ref changed) > 0 && connection.State != LinkState.Connected, "told of the dropped link");
        Assert.Null(model.Here);
        Assert.EndsWith(" - not connected, last said", Assert.Single(model.Rows));
    }

    [Fact]
    public async Task A_set_sends_both_switches_and_a_refusal_is_shown()
    {
        var model = new FleetFlagsModel(connection);
        await model.SetAsync(messaging: false, relay: true);
        var sent = Assert.Single(host.Sent(FleetFlagsRead.SetOp));
        Assert.Equal(("off", "on"), (sent.GetProperty("messaging").GetString(), sent.GetProperty("relay").GetString()));
        Assert.Equal("Set as version 7. Each host below says what it reads once it has it.", model.Notice);

        host.On(FleetFlagsRead.SetOp, _ => throw new InvalidOperationException("refused: person-only"));
        await model.SetAsync(messaging: true, relay: true);
        Assert.Contains("person-only", model.Notice);
    }
}
