using System.Text.Json;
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
    int unchanged;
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
        host.On(LaunchProtocol.Options, d =>
        {
            Interlocked.Increment(ref asked);
            // As a host answers (#7697 H2): an ask naming the version it answered, nothing changed since, is answered unchanged.
            if (d.ValueKind == JsonValueKind.Object && d.TryGetProperty("ifVersion", out var held) && held.GetInt32() == version)
            {
                Interlocked.Increment(ref unchanged);
                return new LaunchOptionsUnchanged { Version = version };
            }
            return Options();
        });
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
    public async Task A_host_that_announces_its_changes_is_asked_in_full_only_when_a_notice_names_another_version_and_on_opening_only_whether_it_changed()
    {
        await StartAsync(announces: true);
        Assert.Equal((1, 0), (asked, unchanged));
        // Opened again with nothing changed: drawn at once from what it answered, and asked only whether that changed (#7697 H2: PATH,
        // git, folders and profiles change with no notice).
        await Reopen();
        await Wait.UntilAsync(() => (asked, unchanged) == (2, 1), "asked whether it changed");
        Assert.True(launch.ShowForm);

        // The same version again changes nothing; another, while the page is shown, is asked for at once and drawn.
        await host.SendAsync(LaunchProtocol.OptionsChanged, new LaunchOptionsChanged { Version = 1 });
        await Task.Delay(200);
        Assert.Equal(2, asked);
        (version, workspace) = (2, "relay");
        await host.SendAsync(LaunchProtocol.OptionsChanged, new LaunchOptionsChanged { Version = 2 });
        await Wait.UntilAsync(() => launch.Workspaces.Any(w => w.Value == "relay"), "the changed choices, without reopening");
        Assert.Equal((3, 1), (asked, unchanged));

        // A change while the page is not shown is asked for when it opens, once, in full.
        ui.Post(launch.Closed);
        version = 3;
        await host.SendAsync(LaunchProtocol.OptionsChanged, new LaunchOptionsChanged { Version = 3 });
        await Task.Delay(200);
        Assert.Equal(3, asked);
        ui.Post(launch.Opened);
        // Until the page has taken that answer, opening again would ride its read or ask in full (#10650 CI).
        await Wait.UntilAsync(() => asked == 4 && launch.CanReload, "asked once on opening, and drawn");
        Assert.Equal(1, unchanged);
        await Reopen();
        await Wait.UntilAsync(() => (asked, unchanged) == (5, 2), "asked whether it changed");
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

    [Fact]
    public async Task An_ask_names_the_version_held_from_this_link_only_and_an_unchanged_answer_keeps_what_is_held()
    {
        var cache = new LaunchOptionsCache();
        JsonElement sent = default;
        object answer = Options();
        Task<JsonElement> Call(object? data)
        {
            sent = JsonSerializer.SerializeToElement(data, ProtocolJson.Options);
            return Task.FromResult(JsonSerializer.SerializeToElement(answer, ProtocolJson.Options));
        }
        var first = await cache.ReadAsync(Call);
        Assert.Equal(JsonValueKind.Null, sent.ValueKind);
        answer = new LaunchOptionsUnchanged { Version = 1 };
        Assert.Same(first, await cache.ReadAsync(Call));
        Assert.Equal(1, sent.GetProperty("ifVersion").GetInt32());
        Assert.True(cache.Fresh(announces: true));
        // Unchanged for a version it was not asked about answers nothing.
        answer = new LaunchOptionsUnchanged { Version = 2 };
        await Assert.ThrowsAsync<JsonException>(() => cache.ReadAsync(Call));
        // A new link: its host has stamped nothing on it (and may have restarted), so asked in full.
        cache.Lost();
        answer = Options();
        await cache.ReadAsync(Call);
        Assert.Equal(JsonValueKind.Null, sent.ValueKind);
    }
}
