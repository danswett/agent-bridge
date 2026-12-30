using AgentBridge.App.Core;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// B2 (#7697): the Launch page draws from what the machine answered last and asks again only when that may be out of date. A host that
// announces its changes (launch.options.notice) is asked once, then only when a notice names another version; one that does not is asked
// each time the page opens, as before. Never polled.
[Trait("Category", "Network")]
public sealed class LaunchOptionsCacheTests : IAsyncLifetime
{
    readonly FakeHost host = new();
    readonly HoldingDispatcher ui = new();
    readonly FakeTimeProvider clock = new(Make.T0);
    HostConnection connection = null!;
    LaunchViewModel launch = null!;
    int asked;
    int version = 1;
    string workspace = "bridge";

    LaunchOptions Options() => new()
    {
        Agents = [new LaunchAgent { Id = "copilot", Label = "Copilot", Kind = AgentKind.Copilot }],
        Workspaces = [new LaunchWorkspace { Label = workspace, Path = @"C:\src\" + workspace }],
        Defaults = new LaunchDefaults { Agent = "copilot", Workspace = workspace, Permissions = LaunchProtocol.Ask },
        Version = version,
    };

    async Task StartAsync(bool announces)
    {
        host.Capabilities.Add(LaunchProtocol.Capability);
        if (announces) { host.Capabilities.Add(LaunchProtocol.Notice); }
        host.On(LaunchProtocol.Options, _ => { Interlocked.Increment(ref asked); return Options(); });
        host.Start();
        connection = host.Connect(ui);
        await Wait.UntilAsync(() => connection.State == LinkState.Connected, "connected");
        var main = new MainViewModel(connection, new CardContext { Deliveries = new Deliveries(connection, ui), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection }, new UsageViewModel()) { Time = clock };
        launch = new LaunchViewModel(main, ui);
        launch.Opened();
        await Wait.UntilAsync(() => launch.ShowForm, "the machine's choices");
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (connection is not null) { await connection.DisposeAsync(); }
        await host.DisposeAsync();
    }

    async Task Reopen()
    {
        ui.Post(() => { launch.Closed(); launch.Opened(); });
        await Task.Delay(200);
    }

    [Fact]
    public async Task A_host_that_announces_its_changes_is_asked_once_then_only_when_a_notice_names_another_version()
    {
        await StartAsync(announces: true);
        Assert.Equal(1, asked);
        // Opened again with nothing changed: drawn at once from what it answered, nothing asked.
        await Reopen();
        Assert.Equal(1, asked);
        Assert.True(launch.ShowForm);

        // The same version again changes nothing; another, while the page is shown, is asked for at once and drawn.
        await host.SendAsync(LaunchProtocol.OptionsChanged, new LaunchOptionsChanged { Version = 1 });
        await Task.Delay(200);
        Assert.Equal(1, asked);
        (version, workspace) = (2, "relay");
        await host.SendAsync(LaunchProtocol.OptionsChanged, new LaunchOptionsChanged { Version = 2 });
        await Wait.UntilAsync(() => launch.Workspaces.Any(w => w.Value == "relay"), "the changed choices, without reopening");
        Assert.Equal(2, asked);

        // A change while the page is not shown is asked for when it opens, once.
        ui.Post(launch.Closed);
        version = 3;
        await host.SendAsync(LaunchProtocol.OptionsChanged, new LaunchOptionsChanged { Version = 3 });
        await Task.Delay(200);
        Assert.Equal(2, asked);
        ui.Post(launch.Opened);
        await Wait.UntilAsync(() => asked == 3, "asked once on opening");
        await Reopen();
        Assert.Equal(3, asked);
    }

    // #7697 H3: nothing changing for ten minutes asks a host that announces its changes nothing, with the page shown or not.
    [Fact]
    public async Task Ten_idle_minutes_ask_a_host_that_announces_its_changes_nothing_with_the_page_open_or_closed()
    {
        await StartAsync(announces: true);
        Assert.Equal(1, asked);
        async Task IdleAsync()
        {
            for (var minute = 0; minute < 10; minute++)
            {
                clock.Advance(TimeSpan.FromMinutes(1));
                await Task.Delay(20);
            }
            await Task.Delay(200);
        }

        await IdleAsync();
        Assert.Equal(1, asked);
        ui.Post(launch.Closed);
        await IdleAsync();
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task A_failed_reload_is_asked_again_when_the_page_opens_never_drawn_from_the_older_answer()
    {
        await StartAsync(announces: true);
        Assert.Equal(1, asked);
        var failing = true;
        host.On(LaunchProtocol.Options, _ =>
        {
            Interlocked.Increment(ref asked);
            return failing ? throw new InvalidOperationException("launch.options could not be read") : Options();
        });
        ui.Post(() => _ = launch.RefreshAsync());
        await Wait.UntilAsync(() => asked == 2 && !launch.ShowForm && launch.ShowReload, "the failed reload, said so");

        // Opened again: asked again rather than restoring the older choices as fresh; while it still fails, the failure stays.
        await Reopen();
        await Wait.UntilAsync(() => asked == 3, "asked again on opening");
        await Task.Delay(200);
        Assert.False(launch.CanLaunch);
        failing = false;
        await Reopen();
        await Wait.UntilAsync(() => asked == 4 && launch.ShowForm, "the choices, once it answers");
    }

    [Fact]
    public async Task A_host_that_does_not_announce_its_changes_is_asked_each_time_the_page_opens_and_drawn_from_its_last_answer_meanwhile()
    {
        await StartAsync(announces: false);
        Assert.Equal(1, asked);
        ui.Post(() => { launch.Closed(); launch.Opened(); });
        Assert.True(launch.ShowForm);
        await Wait.UntilAsync(() => asked == 2, "asked again on opening");
    }

    [Fact]
    public void A_read_on_its_way_when_a_change_came_is_not_taken_for_fresh_and_a_dropped_link_is_asked_again()
    {
        var cache = new LaunchOptionsCache();
        var changes = 0;
        cache.Changed += () => changes++;
        Assert.False(cache.Fresh(announces: true));
        cache.Offer(Options(), cache.Generation);
        Assert.True(cache.Fresh(announces: true));
        Assert.False(cache.Fresh(announces: false));
        cache.Notice(2);
        cache.Offer(Options(), cache.Generation);
        Assert.False(cache.Fresh(announces: true));
        version = 2;
        cache.Offer(Options(), cache.Generation);
        Assert.True(cache.Fresh(announces: true));
        cache.Notice(2);
        Assert.Equal(1, changes);
        // A read asked before the link dropped is drawn but never trusted, even when it lands after.
        var asked = cache.Generation;
        cache.Lost();
        Assert.False(cache.Fresh(announces: true));
        Assert.NotNull(cache.Options);
        cache.Offer(Options(), asked);
        Assert.False(cache.Fresh(announces: true));
        cache.Offer(Options(), cache.Generation);
        Assert.True(cache.Fresh(announces: true));
        // A gap in the host's events may have dropped a notice: stale, and said so.
        asked = cache.Generation;
        cache.Gap();
        Assert.Equal((false, 2), (cache.Fresh(announces: true), changes));
        cache.Offer(Options(), asked);
        Assert.False(cache.Fresh(announces: true));
        // The notice the gap dropped named a newer version than the last one heard: a read after the gap is fresh.
        version = 3;
        cache.Offer(Options(), cache.Generation);
        Assert.True(cache.Fresh(announces: true));
    }
}
