using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.App.Core.FleetView;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Fleet F2a (#7651): the Fleet page's cards from this machine's host's fleet.list only, every page of one snapshot; a failed read keeps the
// machines with nothing confirmed; a card keeps the person's disclosure state and takes its machine's actions from its row.
[Trait("Category", "Network")]
public sealed class FleetCardsTests : IAsyncLifetime
{
    const string Here = "host-id", There = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", Away = "cccccccccccccccccccccccccccccccc";
    readonly FakeHost localHost = new();
    readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 15, 22, 0, 0, TimeSpan.Zero));
    readonly string cacheFile = Path.Combine(Path.GetTempPath(), "abuc-" + Guid.NewGuid().ToString("N")[..8] + ".json");
    HostConnection local = null!;
    MainViewModel main = null!;
    Func<JsonElement, object?> roster = _ => throw new HostErrorException("refused: not yet");
    Func<JsonElement, object?> canRun = _ => throw new HostErrorException("refused: unknown field canRun");
    readonly List<JsonElement> asked = [], askedCanRun = [];

    public async Task InitializeAsync()
    {
        localHost.On("fleet.list", d => d.TryGetProperty("canRun", out _) ? Record(askedCanRun, d, canRun) : Record(asked, d, roster));
        localHost.Start();
        local = localHost.Connect();
        var cards = new CardContext { Deliveries = new Deliveries(local, InlineDispatcher.Instance, clock), Folds = new FoldStore(null), Capabilities = () => local.Capabilities, Host = local, Time = clock };
        main = new MainViewModel(new Machine(Machine.LocalKey, local, cards, null), new UsageViewModel(clock, new UsageCache(cacheFile, clock))) { Time = clock };
        await Wait.UntilAsync(() => main.LocalMachineId == Here, "hello");
    }

    public async Task DisposeAsync()
    {
        await local.DisposeAsync();
        await localHost.DisposeAsync();
        File.Delete(cacheFile);
    }

    static object? Record(List<JsonElement> log, JsonElement d, Func<JsonElement, object?> reply)
    {
        log.Add(d.Clone());
        return reply(d);
    }

    static object Page(int index, int count, int rows, string? next, object[] sessions) => new
    {
        machines = new object[]
        {
            new { machine = Here, state = "online", machineName = "Studio", complete = true },
            new { machine = There, state = "online", machineName = "Lab", complete = true },
            new { machine = Away, state = "offline", machineName = "Laptop", complete = false, lastSeen = "2026-12-15T21:58:00Z" },
        },
        sessions,
        page = new { snapshot = "s1", index, count, rows, next },
    };

    static object S(string machine, int i) => new { machine, node = $"agent_bridge_{i:x16}", state = "idle", name = $"Task {i}", since = "2026-12-15T21:00:00Z", secondsInState = 60, machineOnline = true };

    [Fact]
    public async Task Cards_come_from_every_page_of_the_roster_and_a_failed_read_confirms_nothing()
    {
        roster = d => d.GetProperty("page").TryGetProperty("cursor", out _)
            ? Page(1, 2, 8, null, [.. Enumerable.Range(4, 5).Select(i => S(There, i))])
            : Page(0, 2, 8, "c1", [S(Here, 1), S(There, 2), S(There, 3)]);
        await main.ReadRosterAsync();
        Assert.Equal("content", asked[0].GetProperty("include").GetString());
        Assert.Equal("c1", asked[1].GetProperty("page").GetProperty("cursor").GetString());
        Assert.Equal("3 machines · 2 online", main.FleetPageSummary);
        Assert.Equal([("Lab", "Online", "7 sessions"), ("Studio", "Viewing", "1 session"), ("Laptop", "Offline", "Last seen 2m ago")],
            main.FleetCards.Select(c => (c.Name, c.State, c.Line2)));
        Assert.Equal("Offline · last seen 2m ago", main.FleetCards[2].HealthText);
        Assert.Same(main.MachineRows.Single(r => r.Key == Machine.LocalKey), main.FleetCards[1].Actions);

        // A read that fails keeps the same cards, with nothing confirmed and no rows.
        var lab = main.FleetCards[0];
        roster = _ => throw new HostErrorException("refused: fleet.list is for an agent connection that has passed agent.hello");
        await main.ReadRosterAsync();
        Assert.Same(lab, main.FleetCards[0]);
        Assert.Equal((FleetViewModel.NotConfirmed, FleetViewModel.NotConfirmed), (lab.Line2, lab.RunningLine));
        Assert.Empty(lab.RunningRows);
        Assert.Equal("Last seen 2m ago", main.FleetCards[2].Line2);
    }

    // Showing the page starts a read; a read asked for while it runs ends with it, never at once with no roster (the self-test's
    // "a card for every machine" waited on the read the page started, and on a slow runner got the old list beside the cards).
    [Fact]
    public async Task A_read_asked_for_while_one_runs_ends_when_that_read_does()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        localHost.OnAsync("fleet.list", async d =>
        {
            if (d.TryGetProperty("canRun", out _)) { throw new HostErrorException("refused: unknown field canRun"); }
            asked.Add(d.Clone());
            await gate.Task;
            return Page(0, 1, 1, null, [S(There, 1)]);
        });
        main.FleetShown = true;
        await Wait.UntilAsync(() => asked.Count == 1, "the page's read");
        var second = main.ReadRosterAsync();
        Assert.False(second.IsCompleted, "a read asked for while one runs ended before the roster came");
        gate.SetResult();
        await second;
        Assert.Equal(["Lab", "Studio", "Laptop"], main.FleetCards.Select(c => c.Name));
        Assert.True(main.FleetCardsShown);
        Assert.Single(asked);
    }

    // The shared read is no one caller's: the first caller giving up ends its own wait, not the read the others are waiting on.
    [Fact]
    public async Task A_caller_that_gives_up_does_not_cancel_the_shared_read()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        localHost.OnAsync("fleet.list", async d =>
        {
            if (d.TryGetProperty("canRun", out _)) { throw new HostErrorException("refused: unknown field canRun"); }
            asked.Add(d.Clone());
            await gate.Task;
            return Page(0, 1, 1, null, [S(There, 1)]);
        });
        using var first = new CancellationTokenSource();
        var firstRead = main.ReadRosterAsync(first.Token);
        await Wait.UntilAsync(() => asked.Count == 1, "the first read");
        var second = main.ReadRosterAsync();
        first.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstRead);
        Assert.False(second.IsCompleted, "the second caller's wait ended with the first caller's");
        gate.SetResult();
        await second;
        Assert.Equal(["Lab", "Studio", "Laptop"], main.FleetCards.Select(c => c.Name));
        Assert.Single(asked);
    }

    [Fact]
    public async Task Running_is_a_disclosure_closed_when_narrow_and_its_state_outlasts_a_refresh()
    {
        roster = _ => Page(0, 1, 7, null, [.. Enumerable.Range(1, 7).Select(i => S(There, i))]);
        main.FleetNarrow = true;
        await main.ReadRosterAsync();
        var lab = main.FleetCards.Single(c => c.Name == "Lab");
        Assert.Equal((false, 0, "Running, 7 sessions, collapsed"), (lab.RunningOpen, lab.RunningRows.Count, lab.RunningName));
        var epoch = lab.PreviewEpoch;
        lab.RunningOpen = true;
        Assert.Equal((5, "Show all 7"), (lab.RunningRows.Count, lab.ShowAllText));
        Assert.NotEqual(epoch, epoch = lab.PreviewEpoch);
        lab.ShowAll();
        Assert.Equal((7, (string?)null), (lab.RunningRows.Count, lab.ShowAllText));
        Assert.NotEqual(epoch, epoch = lab.PreviewEpoch);
        // Rule 14: a background refresh, even one with fewer rows or a failed read, never lets the preview resize.
        roster = _ => Page(0, 1, 2, null, [.. Enumerable.Range(1, 2).Select(i => S(There, i))]);
        await main.ReadRosterAsync();
        roster = _ => throw new HostErrorException("refused: not yet");
        await main.ReadRosterAsync();
        Assert.Equal(epoch, lab.PreviewEpoch);
        roster = _ => Page(0, 1, 7, null, [.. Enumerable.Range(1, 7).Select(i => S(There, i))]);
        await main.ReadRosterAsync();
        Assert.Same(lab, main.FleetCards.Single(c => c.Name == "Lab"));
        Assert.Equal((true, 7), (lab.RunningOpen, lab.RunningRows.Count));
    }

    // #7655 (rule 4): Can run from every page of fleet.list canRun, each agent as its host lists it; hidden where not reported; a failed
    // read keeps the last answer; closed by default when narrow.
    [Fact]
    public async Task Can_run_comes_from_every_canRun_page_and_a_failed_read_keeps_it()
    {
        roster = _ => Page(0, 1, 0, null, []);
        canRun = d => d.TryGetProperty("cursor", out _)
            ? new { machines = new object[] { new { machine = Away, agents = new object[] { new { id = "codex", models = new[] { "gpt-5" } } } } } }
            : (object)new
            {
                machines = new object[]
                {
                    new { machine = There, agents = new object[]
                    {
                        new { id = "copilot", models = new[] { "gpt-5", "claude-sonnet-4.5" }, efforts = new[] { "low", "high" }, contexts = Array.Empty<string>() },
                        new { id = "some-new-agent", models = Array.Empty<string>() },
                        new { id = 7 },
                    } },
                    new { machine = Here, agents = Array.Empty<object>() },
                    new { machine = 5, agents = Array.Empty<object>() },
                },
                next = There,
            };
        await main.ReadRosterAsync();
        Assert.Equal(["""{"canRun":true}""", $$"""{"canRun":true,"cursor":"{{There}}"}"""], askedCanRun.Select(a => a.GetRawText()));
        var lab = main.FleetCards.Single(c => c.Name == "Lab");
        Assert.Equal((true, "2 agents · 2 models", true), (lab.HasCanRun, lab.CanRunLine, lab.CanRunOpen));
        Assert.Equal([new FleetCanRunAgent("Copilot", "Models: gpt-5, claude-sonnet-4.5", "Efforts: low, high", null), new FleetCanRunAgent("some-new-agent", null, null, null)], lab.CanRunAgents);
        Assert.False(main.FleetCards.Single(c => c.Name == "Studio").HasCanRun);
        Assert.False(main.FleetCards.Single(c => c.Name == "Laptop").HasCanRun);

        canRun = _ => throw new HostErrorException("refused: unknown field canRun");
        main.FleetNarrow = true;
        await main.ReadRosterAsync();
        Assert.Same(lab, main.FleetCards.Single(c => c.Name == "Lab"));
        Assert.Equal("2 agents · 2 models", lab.CanRunLine);
        lab.CanRunOpen = false;
        Assert.Equal((0, "Can run, 2 agents · 2 models, collapsed"), (lab.CanRunAgents.Count, lab.CanRunName));
    }

    [Fact]
    public async Task Can_run_is_closed_on_a_narrow_page()
    {
        roster = _ => Page(0, 1, 0, null, []);
        canRun = _ => new { machines = new object[] { new { machine = There, agents = new object[] { new { id = "claude" } } } } };
        main.FleetNarrow = true;
        await main.ReadRosterAsync();
        var lab = main.FleetCards.Single(c => c.Name == "Lab");
        Assert.Equal((false, "1 agent", 0), (lab.CanRunOpen, lab.CanRunLine, lab.CanRunAgents.Count));
        lab.CanRunOpen = true;
        Assert.Equal("Claude", Assert.Single(lab.CanRunAgents).Name);
    }

    // Rule 14 (#7737 review): a refresh keeps the rows the page drew, so a focused row's button survives it; a changed row is replaced in
    // place, and the open preview reserves its five rows and Show all, so going from one session to five does not grow it.
    [Fact]
    public async Task A_refresh_keeps_the_drawn_rows_and_the_preview_reserves_its_place()
    {
        roster = _ => Page(0, 1, 2, null, [S(There, 1), S(There, 2)]);
        await main.ReadRosterAsync();
        var lab = main.FleetCards.Single(c => c.Name == "Lab");
        var rows = lab.RunningRows;
        var first = rows[0];
        Assert.Equal(FleetRunning.Preview + 1, lab.PreviewSlots);

        roster = _ => Page(0, 1, 4, null, [S(There, 1), S(There, 2), S(There, 3), new { machine = There, node = $"agent_bridge_{0:x16}", state = "waiting", name = "Asks" }]);
        await main.ReadRosterAsync();
        Assert.Same(rows, lab.RunningRows);
        Assert.Same(first, rows[1]);
        Assert.Equal(["Asks", "Task 1", "Task 2", "Task 3"], rows.Select(r => r.Title));

        roster = _ => Page(0, 1, 7, null, [.. Enumerable.Range(1, 7).Select(i => S(There, i))]);
        await main.ReadRosterAsync();
        Assert.Same(rows, lab.RunningRows);
        Assert.Equal((5, "Show all 7"), (rows.Count, lab.ShowAllText));
        lab.ShowAll();
        Assert.Equal((7, 0), (rows.Count, lab.PreviewSlots));
        lab.RunningOpen = false;
        Assert.Equal((0, 0), (rows.Count, lab.PreviewSlots));
    }

    // #7737 review: this app's connection makes an ordinary hello, so the host refuses fleet.list (FleetList.Authorize). The page keeps
    // its machine rows and their summary until a roster is read; once one has been, a refusal keeps the cards, nothing confirmed.
    [Fact]
    public async Task A_refused_roster_keeps_the_machine_rows_until_one_is_read()
    {
        roster = _ => throw new HostErrorException("refused: fleet.list is for an agent connection that has passed agent.hello");
        var raised = new List<string?>();
        main.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        await main.ReadRosterAsync();
        Assert.Single(asked);
        Assert.False(main.FleetCardsShown);
        Assert.Empty(main.FleetCards);
        Assert.NotEmpty(main.MachineRows);
        Assert.Equal(main.FleetSummary, main.FleetPageSummary);
        Assert.DoesNotContain(nameof(MainViewModel.FleetCardsShown), raised);

        var refused = roster;
        roster = _ => Page(0, 1, 1, null, [S(Here, 1)]);
        await main.ReadRosterAsync();
        Assert.True(main.FleetCardsShown);
        Assert.Contains(nameof(MainViewModel.FleetCardsShown), raised);
        Assert.Equal(3, main.FleetCards.Count);

        roster = refused;
        await main.ReadRosterAsync();
        Assert.True(main.FleetCardsShown);
        Assert.Equal(3, main.FleetCards.Count);
    }

    // Rule 5 (#7737 review): a Needs you row opens its session as the lane does (§6.1), by the roster's full session id; a row
    // without one, or in any other state, is not a link.
    [Fact]
    public async Task A_needs_you_row_opens_its_session_by_the_roster_session_id()
    {
        const string Id = "11111111-2222-3333-4444-555555555555", Other = "66666666-7777-8888-9999-aaaaaaaaaaaa";
        object Row(string id, string state, string name, bool withId) => withId
            ? new { machine = Here, node = "agent_bridge_" + id.Replace("-", "")[..16], sessionId = id, state, name }
            : new { machine = Here, node = "agent_bridge_" + id.Replace("-", "")[..16], state, name };
        roster = _ => Page(0, 1, 4, null, [Row(Id, "waiting", "Asks", true), Row(Other, "working", "Busy", true),
            Row("bbbbbbbb-2222-3333-4444-555555555555", "waiting", "No id", false),
            new { machine = Here, node = "agent_bridge_cccccccccccccccc", sessionId = Id, state = "waiting", name = "Wrong node" }]);
        await main.ReadRosterAsync();
        var studio = main.FleetCards.Single(c => c.Id == Here);
        Assert.Equal([("Asks", true), ("No id", false), ("Wrong node", false), ("Busy", false)],
            studio.RunningRows.Select(r => (r.Title, r.CanOpen)));

        await localHost.SendAsync(Events.SessionUpsert, Make.Session(Id));
        await Wait.UntilAsync(() => main.AllCards.Any(c => c.Id == Id), "session card");
        var opened = new List<string>();
        main.OpenRequested += c => opened.Add(c.Id);
        main.OpenFleetSession(studio, studio.RunningRows[1]);
        Assert.Empty(opened);
        main.OpenFleetSession(studio, studio.RunningRows[0]);
        Assert.Equal([Id], opened);
        Assert.Equal(Id, main.Selected?.Id);
        Assert.True(main.Selected!.WantsFocus);
    }

    // Rules 10 and 11: one column under 760 px, where Running starts closed; two from 760, three from 1100, four from 1500.
    [Theory]
    [InlineData(360, 1, true)]
    [InlineData(759, 1, true)]
    [InlineData(760, 2, false)]
    [InlineData(1099, 2, false)]
    [InlineData(1100, 3, false)]
    [InlineData(1499, 3, false)]
    [InlineData(1500, 4, false)]
    public void The_grid_takes_its_columns_from_the_page_width(double width, int columns, bool narrow) =>
        Assert.Equal((columns, narrow), (FleetLayout.Columns(width), FleetLayout.Narrow(width)));
}
