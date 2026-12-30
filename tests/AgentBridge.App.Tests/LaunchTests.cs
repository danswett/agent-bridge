using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// The Launch page (pwa/test/launch.spec.mjs): what a machine offers, every setting and the whole
// prompt sent, each press to one outcome, and the new session's card opened.
[Trait("Category", "Network")]
public sealed class LaunchTests : IAsyncLifetime
{
    readonly FakeHost host = new();
    readonly HoldingDispatcher ui = new();
    readonly List<JsonElement> launched = [];
    // The page's clock: when what keeps a machine busy can have ended (#122).
    readonly FakeTimeProvider clock = new(Make.T0);
    HostConnection connection = null!;
    MainViewModel main = null!;
    LaunchViewModel launch = null!;
    LaunchOptions options = Options();
    Func<JsonElement, object> outcome = r => new LaunchResult(LaunchOutcome.Started) { Session = "new-1", Launched = new LaunchedWith { Agent = "copilot", Permissions = "ask", Worktree = true } };
    int optionsAsked;
    // An outcome the host takes its time over, in place of outcome: held by awaiting (#511).
    Func<JsonElement, Task<object>>? held;

    static LaunchOptions Options() => new()
    {
        Agents =
        [
            new LaunchAgent { Id = "copilot", Label = "Copilot", Kind = AgentKind.Copilot, Models = ["gpt-6.1-sol", "claude-opus-5.5"], Efforts = ["low", "high"], Defaults = new LaunchTuning { Model = "gpt-6.1-sol" } },
            new LaunchAgent { Id = "codex", Label = "Codex", Kind = AgentKind.Codex, Models = ["gpt-6.1-sol"], NeedsPrompt = true },
            new LaunchAgent { Id = "someday", Label = "An agent from a newer host", Kind = AgentKind.Unknown },
        ],
        Workspaces = [new LaunchWorkspace { Label = "bridge", Path = @"C:\src\bridge", Isolate = true }],
        Resumable = [new ResumableSession { Id = "old-1", Agent = AgentKind.Copilot, Launcher = "copilot", Title = "Fix the flaky test", Workspace = "bridge" }],
        Defaults = new LaunchDefaults { Agent = "copilot", Workspace = "bridge", Permissions = LaunchProtocol.Ask },
    };

    public async Task InitializeAsync()
    {
        host.Capabilities.Add(LaunchProtocol.Capability);
        host.On(LaunchProtocol.Options, _ => { Interlocked.Increment(ref optionsAsked); return options; });
        host.OnAsync(LaunchProtocol.Launch, async data => { lock (launched) { launched.Add(data.Clone()); } return held is { } h ? await h(data) : outcome(data); });
        host.Start();
        connection = host.Connect(ui);
        await Wait.UntilAsync(() => connection.State == LinkState.Connected, "connected");
        main = new MainViewModel(connection, new CardContext { Deliveries = new Deliveries(connection, ui) { RetryDelay = TimeSpan.FromMilliseconds(100) }, Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection }, new UsageViewModel()) { Time = clock };
        launch = new LaunchViewModel(main, ui);
        launch.Opened();
        await Wait.UntilAsync(() => launch.ShowForm, "the machine's choices");
    }

    public async Task DisposeAsync()
    {
        await connection.DisposeAsync();
        await host.DisposeAsync();
    }

    static readonly string Long = "Read docs/design.md,\nthen implement the next slice. " + new string('x', 400);

    JsonElement[] Sent() { lock (launched) { return [.. launched]; } }

    static Choice Pick(IReadOnlyList<Choice> list, string value) => list.Single(c => c.Value == value);

    [Fact]
    public void A_launch_being_written_keeps_an_update_from_quitting_the_app()
    {
        Assert.False(launch.HasDraft);
        launch.Prompt = "Fix the flaky test";
        Assert.True(launch.HasDraft);
        launch.Prompt = "";
        launch.CoordinatorRole = "Quality";
        Assert.True(launch.HasDraft);
        launch.CoordinatorRole = "";
        Assert.False(launch.HasDraft);
        launch.FleetName = "SG Headless";
        Assert.True(launch.HasDraft);
        launch.FleetName = "";
        Assert.False(launch.HasDraft);
    }
    [Fact]
    public async Task A_launch_sends_every_setting_and_the_whole_prompt_then_opens_the_new_sessions_card()
    {
        var opened = new List<string>();
        main.OpenRequested += c => opened.Add(c.Id);
        Assert.Equal(["copilot", "codex"], launch.Agents.Select(a => a.Value));
        Assert.Equal(["", "gpt-6.1-sol", "claude-opus-5.5"], launch.Models.Select(m => m.Value));
        Assert.Equal("gpt-6.1-sol", launch.Model!.Value);
        Assert.Equal("bridge (new worktree)", launch.Workspace!.Label);
        Assert.False(launch.ShowContext);

        ui.Post(() =>
        {
            launch.Model = Pick(launch.Models, "claude-opus-5.5");
            launch.Effort = Pick(launch.Efforts, "high");
            launch.Permissions = Pick(launch.PermissionChoices, LaunchProtocol.AllowAll);
            launch.Prompt = Long;
            launch.Launch();
        });

        await Wait.UntilAsync(() => launch.State == "started", "started");
        var sent = Assert.Single(Sent());
        Assert.Equal(("copilot", "bridge", "claude-opus-5.5", "high", "allowAll"), (sent.GetProperty("agent").GetString(), sent.GetProperty("workspace").GetString(), sent.GetProperty("model").GetString(), sent.GetProperty("effort").GetString(), sent.GetProperty("permissions").GetString()));
        Assert.Equal(Long, sent.GetProperty("prompt").GetString());
        Assert.False(sent.TryGetProperty("context", out _));
        Assert.False(sent.TryGetProperty("resume", out _));
        Assert.Equal("Session started in a new worktree.", launch.StatusText);
        Assert.Equal("", launch.Prompt);
        Assert.True(launch.ShowOpen);

        // The card arrives after the outcome, and is opened then.
        await host.SendAsync(Events.SessionUpsert, Make.Session("new-1", updated: Make.T0.AddMinutes(10)));
        await Wait.UntilAsync(() => opened.Contains("new-1"), "the new session's card to open");
        // With keyboard focus, so the reply box takes it (ui.md 6.15 started, A4; #7719).
        Assert.True(TestUi.Read(() => main.Selected is { Id: "new-1", WantsFocus: true }));
    }

    // The Headless tick shows only while the host offers it, for a new Copilot session in a plain workspace: a new worktree hides it and is
    // launched as a console session. Owner decision (Dec 15): ticked by default, and ticked again after a launch starts.
    [Fact]
    public async Task The_headless_tick_is_ticked_by_default_follows_the_host_and_hides_for_a_new_worktree()
    {
        Assert.False(launch.ShowHeadless);
        Assert.True(launch.Headless);
        options = options with { Headless = true, Workspaces = [.. options.Workspaces, new LaunchWorkspace { Label = "plain", Path = @"C:\src\plain" }] };
        await launch.RefreshAsync();
        // Allow all first, so Codex and the new worktree below hide the tick on their own, not for Ask (#8558).
        ui.Post(() => { launch.Permissions = Pick(launch.PermissionChoices, LaunchProtocol.AllowAll); launch.Workspace = Pick(launch.Workspaces, "plain"); launch.Agent = Pick(launch.Agents, "codex"); });
        Assert.False(launch.ShowHeadless);
        Assert.False(launch.ShowHeadlessNeedsAllowAll);
        ui.Post(() => { launch.Agent = Pick(launch.Agents, "copilot"); launch.Workspace = Pick(launch.Workspaces, "bridge"); });
        Assert.False(launch.ShowHeadless); // the first workspace is a new worktree
        Assert.False(launch.ShowHeadlessNeedsAllowAll);
        Assert.Null(launch.Settings().Headless);

        Assert.True(launch.ShowEffort); // a console launch into the new worktree keeps its effort

        var changed = new List<string?>();
        launch.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        ui.Post(() => { launch.Workspace = Pick(launch.Workspaces, "plain"); launch.Permissions = Pick(launch.PermissionChoices, LaunchProtocol.AllowAll); launch.Effort = Pick(launch.Efforts, "high"); });
        Assert.Contains(nameof(launch.ShowHeadless), changed);
        // Ticked, the effort stays shown and is sent: a headless start applies it as a console one does (#8288, #8424).
        Assert.True(launch.ShowEffort);
        Assert.Equal("high", launch.Settings().Effort);
        ui.Post(() => launch.Headless = false);
        Assert.True(launch.ShowEffort);
        Assert.Equal("high", launch.Settings().Effort);
        ui.Post(() => { launch.Headless = true; launch.Prompt = "go"; launch.Launch(); });
        await Wait.UntilAsync(() => launch.State == "started", "started");
        var sent = Assert.Single(Sent());
        Assert.True(sent.GetProperty("headless").GetBoolean());
        Assert.Equal("high", sent.GetProperty("effort").GetString());
        Assert.Equal("plain", sent.GetProperty("workspace").GetString());
        Assert.True(launch.Headless);
        ui.Post(() => launch.Resume = Pick(launch.Resumes, "old-1"));
        Assert.False(launch.ShowHeadless);
        Assert.Null(launch.Settings().Headless);
    }

    // L1b: while the person's agents.headless.forms is off, the host says headlessForms false; the form says so beside a ticked Headless tick,
    // since such a session's forms are cancelled. Unticked, or a console launch, the hint hides; forms on (absent) shows none.
    [Fact]
    public async Task A_ticked_headless_tick_says_forms_are_off_while_the_host_says_so()
    {
        options = options with { Headless = true, Workspaces = [new LaunchWorkspace { Label = "plain", Path = @"C:\src\plain" }] };
        await launch.RefreshAsync();
        ui.Post(() => { launch.Agent = Pick(launch.Agents, "copilot"); launch.Permissions = Pick(launch.PermissionChoices, LaunchProtocol.AllowAll); });
        Assert.True(launch.ShowHeadless);
        Assert.False(launch.ShowFormsOff);

        options = options with { HeadlessForms = false };
        await launch.RefreshAsync();
        ui.Post(() => { launch.Agent = Pick(launch.Agents, "copilot"); launch.Permissions = Pick(launch.PermissionChoices, LaunchProtocol.AllowAll); });
        Assert.True(launch.ShowFormsOff);
        var changed = new List<string?>();
        launch.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        ui.Post(() => launch.Headless = false);
        Assert.False(launch.ShowFormsOff);
        Assert.Contains(nameof(launch.ShowFormsOff), changed);
        ui.Post(() => launch.Headless = true);
        Assert.True(launch.ShowFormsOff);
        ui.Post(() => launch.Agent = Pick(launch.Agents, "codex"));
        Assert.False(launch.ShowFormsOff);
    }

    // #8558: a headless session cannot answer permission prompts yet, so the host refuses a headless Ask launch (#8539). With Ask picked the
    // tick hides, says it needs Allow all, and nothing headless is sent; Allow all shows it again, ticked.
    [Fact]
    public async Task With_ask_picked_the_headless_tick_hides_and_says_it_needs_allow_all()
    {
        options = options with { Headless = true, HeadlessPermissions = LaunchProtocol.AllowAll, Workspaces = [.. options.Workspaces, new LaunchWorkspace { Label = "plain", Path = @"C:\src\plain" }] };
        await launch.RefreshAsync();
        ui.Post(() => { launch.Agent = Pick(launch.Agents, "copilot"); launch.Workspace = Pick(launch.Workspaces, "plain"); });
        ui.Post(() => launch.Permissions = Pick(launch.PermissionChoices, LaunchProtocol.Ask));
        Assert.Equal(LaunchProtocol.Ask, launch.Permissions!.Value);
        Assert.False(launch.ShowHeadless);
        Assert.True(launch.ShowHeadlessNeedsAllowAll);
        Assert.Null(launch.Settings().Headless);
        Assert.True(launch.ShowEffort);

        var changed = new List<string?>();
        launch.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        ui.Post(() => launch.Permissions = Pick(launch.PermissionChoices, LaunchProtocol.AllowAll));
        Assert.Contains(nameof(launch.ShowHeadless), changed);
        Assert.Contains(nameof(launch.ShowHeadlessNeedsAllowAll), changed);
        Assert.True(launch.ShowHeadless);
        Assert.False(launch.ShowHeadlessNeedsAllowAll);
        Assert.True(launch.Settings().Headless);
    }

    // #8558: the needed permissions are the machine's (launch.options headlessPermissions), as the PWA reads them; a host that names none
    // (older than #8625) holds the tick to nothing, so it shows with Ask as it did before.
    [Fact]
    public async Task The_headless_tick_follows_the_permissions_the_machine_names()
    {
        options = options with { Headless = true, Workspaces = [.. options.Workspaces, new LaunchWorkspace { Label = "plain", Path = @"C:\src\plain" }] };
        await launch.RefreshAsync();
        ui.Post(() => { launch.Agent = Pick(launch.Agents, "copilot"); launch.Workspace = Pick(launch.Workspaces, "plain"); launch.Permissions = Pick(launch.PermissionChoices, LaunchProtocol.Ask); });
        Assert.Equal(LaunchProtocol.Ask, launch.Permissions!.Value);
        Assert.True(launch.ShowHeadless);
        Assert.False(launch.ShowHeadlessNeedsAllowAll);
        Assert.True(launch.Settings().Headless);
    }

    // #7218 gpt F2: a headless session takes no agent launch scope (the host refuses one). With both host switches on, Headless (ticked by
    // default, Dec 15) hides the default-ticked May start agents and sends no agentScope; unticking Headless shows it again, still ticked.
    [Fact]
    public async Task Headless_hides_may_start_agents_and_sends_no_agent_scope_when_both_switches_are_on()
    {
        options = options with { Headless = true, AgentLaunch = true, Workspaces = [.. options.Workspaces, new LaunchWorkspace { Label = "plain", Path = @"C:\src\plain" }] };
        await launch.RefreshAsync();
        var changed = new List<string?>();
        launch.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        ui.Post(() => { launch.Agent = Pick(launch.Agents, "copilot"); launch.Workspace = Pick(launch.Workspaces, "plain"); launch.Permissions = Pick(launch.PermissionChoices, LaunchProtocol.AllowAll); });
        Assert.True(launch.Headless);
        Assert.False(launch.ShowMayStartAgents);
        Assert.True(launch.MayStartAgents);

        ui.Post(() => launch.Headless = false);
        Assert.Contains(nameof(launch.ShowMayStartAgents), changed);
        Assert.True(launch.ShowMayStartAgents);
        Assert.True(launch.MayStartAgents);

        ui.Post(() => { launch.Headless = true; launch.Prompt = "go"; launch.Launch(); });
        await Wait.UntilAsync(() => launch.State == "started", "started");
        var sent = Assert.Single(Sent());
        Assert.True(sent.GetProperty("headless").GetBoolean());
        Assert.False(sent.TryGetProperty("agentScope", out var scope) && scope.ValueKind != System.Text.Json.JsonValueKind.Null);
    }

    // #2777: the "May start agents" tick: shown only when the host says its agent launch switch is on, sends the scope only when ticked on a new
    // session. Owner ruling (Dec 14): ticked by default, and ticked again after each launch; the person may untick it for one launch.
    [Fact]
    public async Task The_may_start_agents_tick_follows_the_machine_switch_is_ticked_by_default_and_sends_the_scope_only_when_ticked()
    {
        async Task LaunchAndRefreshAsync(string prompt)
        {
            var count = Sent().Length + 1;
            var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
            {
                if (e.PropertyName == nameof(launch.CanReload) && launch.CanReload && launch.State == "started" && Sent().Length == count) { refreshed.TrySetResult(); }
            }
            launch.PropertyChanged += Changed;
            try
            {
                ui.Post(() => { launch.Prompt = prompt; launch.Launch(); });
                // Receiving the request is not its outcome or the reload it starts. Opened skips a reload while one is still running.
                await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally { launch.PropertyChanged -= Changed; }
        }

        Assert.False(launch.ShowMayStartAgents);
        options = options with { AgentLaunch = true };
        await launch.RefreshAsync();
        Assert.True(launch.ShowMayStartAgents);
        Assert.True(launch.MayStartAgents);
        await LaunchAndRefreshAsync("go");
        Assert.Equal("read+reply+launch", Assert.Single(Sent()).GetProperty("agentScope").GetString());
        Assert.True(launch.MayStartAgents);
        ui.Post(() => launch.MayStartAgents = false);
        await LaunchAndRefreshAsync("again");
        Assert.False(Sent().Last().TryGetProperty("agentScope", out _));
        Assert.True(launch.MayStartAgents);   // ticked again for the next new launch
        options = options with { AgentLaunch = null };
        await launch.RefreshAsync();
        Assert.False(launch.ShowMayStartAgents);
        await LaunchAndRefreshAsync("third");
        Assert.False(Sent().Last().TryGetProperty("agentScope", out _));   // hidden means not sent, even if it was ticked before
    }

    [Theory]
    [InlineData(LaunchOutcome.Started)]
    [InlineData(LaunchOutcome.Unconfirmed)]
    public async Task A_Codex_launch_sends_no_scope_and_the_next_Copilot_launch_is_ticked_by_default(LaunchOutcome result)
    {
        options = options with { AgentLaunch = true };
        ui.Post(launch.Opened);
        await Wait.UntilAsync(() => launch.ShowMayStartAgents, "the Copilot tick");
        ui.Post(() => { launch.MayStartAgents = true; launch.Agent = Pick(launch.Agents, "codex"); });
        Assert.False(launch.ShowMayStartAgents);
        Assert.Null(launch.Settings().AgentScope);
        outcome = _ => new LaunchResult(result) { Session = "new-1" };
        ui.Post(() => { launch.Prompt = "go"; launch.Launch(); });
        await Wait.UntilAsync(() => launch.State == (result == LaunchOutcome.Started ? "started" : "unconfirmed"), "Codex outcome");
        Assert.False(Assert.Single(Sent()).TryGetProperty("agentScope", out _));
        ui.Post(() => launch.Agent = Pick(launch.Agents, "copilot"));
        Assert.True(launch.ShowMayStartAgents);
        Assert.True(launch.MayStartAgents);
        Assert.Equal(AgentProtocol.ScopeReadReplyLaunch, launch.Settings().AgentScope);
        ui.Post(() => { launch.Prompt = "again"; launch.Launch(); });
        await Wait.UntilAsync(() => Sent().Length == 2, "next Copilot launch");
        Assert.Equal(AgentProtocol.ScopeReadReplyLaunch, Sent()[1].GetProperty("agentScope").GetString());
    }

    [Fact]
    public async Task An_unconfirmed_unticked_launch_ticks_again_without_changing_its_saved_payload_or_next_prompt()
    {
        options = options with { AgentLaunch = true };
        ui.Post(launch.Opened);
        await Wait.UntilAsync(() => launch.ShowMayStartAgents, "the tick");
        outcome = _ => new LaunchResult(LaunchOutcome.Unconfirmed) { Session = "new-1" };
        ui.Post(() => { launch.MayStartAgents = false; launch.Prompt = "first"; launch.Launch(); launch.Prompt = "next"; });
        await Wait.UntilAsync(() => launch.State == "unconfirmed", "unconfirmed");
        Assert.True(launch.MayStartAgents);
        Assert.Equal("next", launch.Prompt);
        var saved = Assert.IsType<LaunchRequest>(main.AllMachines.Single().Deliveries.Get("launch")!.Payload);
        Assert.Null(saved.AgentScope);
        ui.Post(launch.Launch);
        await Wait.UntilAsync(() => Sent().Length == 2, "next launch");
        Assert.Equal(AgentProtocol.ScopeReadReplyLaunch, Sent()[1].GetProperty("agentScope").GetString());
    }

    // #4318: the Role box. A coordinator role a person types goes with a NEW session only; blank is not sent.
    [Fact]
    public async Task A_typed_coordinator_role_is_sent_with_a_new_session_and_blank_is_not()
    {
        ui.Post(() => { launch.CoordinatorRole = "quality-lead"; launch.Prompt = "go"; launch.Launch(); });
        await Wait.UntilAsync(() => launch.State == "started", "started");
        Assert.Equal("quality-lead", Assert.Single(Sent()).GetProperty("coordinatorRole").GetString());
        await Wait.UntilAsync(() => launch.CoordinatorRole == "" && launch.Prompt == "", "the role cleared like the prompt, so a second launch never makes another coordinator unasked");
        ui.Post(() => { launch.CoordinatorRole = "  "; launch.Prompt = "again"; launch.Launch(); });
        await Wait.UntilAsync(() => Sent().Count() == 2, "second launch");
        Assert.False(Sent().Last().TryGetProperty("coordinatorRole", out _));
    }

    // The Fleet name box: a typed name goes with a new session and clears once it started; blank sends nothing; one the host would refuse,
    // a space at either end among them (ui.md 6.15 rule 5), is said under the box and not sent.
    [Fact]
    public async Task A_typed_fleet_name_is_sent_with_a_new_session_and_blank_or_invalid_is_not()
    {
        ui.Post(() => { launch.FleetName = "SG (bad) name!"; launch.Prompt = "go"; launch.Launch(); });
        Assert.Contains("fleet name", TestUi.Read(() => launch.Problem));
        Assert.Empty(Sent());
        ui.Post(() => { launch.FleetName = " SG Headless 1 "; launch.Launch(); });
        Assert.Equal("a fleet name has no space at either end.", TestUi.Read(() => launch.FleetNameError));
        Assert.Contains("no space at either end", TestUi.Read(() => launch.Problem));
        Assert.Empty(Sent());
        ui.Post(() => { launch.FleetName = "SG Headless 1"; launch.Launch(); });
        await Wait.UntilAsync(() => launch.State == "started", "started");
        Assert.Equal("SG Headless 1", Assert.Single(Sent()).GetProperty("fleetName").GetString());
        await Wait.UntilAsync(() => launch.FleetName == "Copilot bridge", "the name sent replaced by a fresh suggestion, so a second launch is not refused as a duplicate");
        ui.Post(() => { launch.FleetName = ""; launch.Prompt = "again"; launch.Launch(); });
        await Wait.UntilAsync(() => Sent().Count() == 2, "second launch");
        Assert.False(Sent().Last().TryGetProperty("fleetName", out _));
        ui.Post(() => launch.Resume = Pick(launch.Resumes, "old-1"));
        Assert.False(TestUi.Read(() => launch.ShowFleetName));
    }

    // ui.md 6.15 rule 5 (#7713): this machine's roster, as the Fleet page last read it (no read of its own). Online rows are live; a row
    // from a machine gone offline is a stale copy, never a live session.
    async Task RosterLists(params (string Name, bool Online)[] rows)
    {
        var sessions = rows.Select((r, i) => new { machine = "m1", node = $"agent_bridge_{i + 1:x16}", state = "idle", name = r.Name, since = "2026-12-15T21:00:00Z", machineOnline = r.Online }).ToArray();
        host.On("fleet.list", _ => new { machines = new object[] { new { machine = "m1", state = "online", machineName = "Studio", complete = true } }, sessions });
        await main.ReadRosterAsync();
    }

    [Fact]
    public async Task The_fleet_name_is_suggested_from_the_agent_and_workspace_past_a_live_roster_name()
    {
        Assert.Equal("Copilot bridge", TestUi.Read(() => launch.FleetName));
        Assert.False(TestUi.Read(() => launch.HasDraft)); // a suggestion is not a draft
        await RosterLists(("Copilot bridge", true), ("copilot bridge 2", true), ("Copilot bridge 2", false));

        // The roster arriving keeps the box as it is, and says the name is taken, under the box; Launch sends nothing.
        Assert.Equal("Copilot bridge", TestUi.Read(() => launch.FleetName));
        await Wait.UntilAsync(() => launch.FleetNameError.Contains("already named Copilot bridge"), "the duplicate said under the box");
        ui.Post(() => { launch.Prompt = "go"; launch.Launch(); });
        Assert.Contains("already named", TestUi.Read(() => launch.Problem));
        Assert.Empty(Sent());

        // Another agent and back: a fresh suggestion past the live name. Names match as the host's do (ordinal), and a stale copy is no session.
        ui.Post(() => { launch.Agent = Pick(launch.Agents, "codex"); launch.Agent = Pick(launch.Agents, "copilot"); });
        Assert.Equal("Copilot bridge 2", TestUi.Read(() => launch.FleetName));
        Assert.Equal("", TestUi.Read(() => launch.FleetNameError));
        ui.Post(launch.Launch);
        await Wait.UntilAsync(() => launch.State == "started", "started");
        Assert.Equal("Copilot bridge 2", Assert.Single(Sent()).GetProperty("fleetName").GetString());
        // The name sent is that session's before the roster lists it: the next suggestion goes past it.
        await Wait.UntilAsync(() => launch.FleetName == "Copilot bridge 3", "a fresh suggestion past the name just taken");
    }

    // #9752: a machine whose fleet names are off shows no box and says why; nothing is suggested or sent. Older hosts say nothing: on.
    [Fact]
    public async Task A_machine_with_fleet_names_off_hides_the_box_says_so_and_sends_none()
    {
        Assert.True(TestUi.Read(() => launch.ShowFleetName));
        Assert.Equal("", TestUi.Read(() => launch.FleetNamesOffText));
        options = options with { FleetNames = false };
        await launch.RefreshAsync();
        Assert.False(TestUi.Read(() => launch.ShowFleetName));
        Assert.Equal("Fleet names are off on Test PC.", TestUi.Read(() => launch.FleetNamesOffText));
        ui.Post(() => { launch.Prompt = "go"; launch.Launch(); });
        await Wait.UntilAsync(() => launch.State == "started", "started");
        Assert.False(Assert.Single(Sent()).TryGetProperty("fleetName", out _));
        options = options with { FleetNames = true };
        await launch.RefreshAsync();
        Assert.True(TestUi.Read(() => launch.ShowFleetName));
        Assert.Equal("", TestUi.Read(() => launch.FleetNamesOffText));
    }

    // A name this page sent is taken until the roster lists it; from then the roster alone says, so once that session ends the name is free.
    [Fact]
    public async Task A_sent_fleet_name_is_free_again_once_the_roster_has_listed_it_and_dropped_it()
    {
        ui.Post(() => { launch.FleetName = "SG Gone"; launch.Prompt = "go"; launch.Launch(); });
        await Wait.UntilAsync(() => launch.State == "started", "started");
        ui.Post(() => launch.FleetName = "SG Gone");
        await Wait.UntilAsync(() => launch.FleetNameError.Contains("already named SG Gone"), "the name sent is taken before the roster lists it");

        // The box stays blank while the roster lists and drops the session: the roster's reads free the name, not the box's check.
        ui.Post(() => launch.FleetName = "");
        await RosterLists(("SG Gone", true));
        await RosterLists();
        ui.Post(() => launch.FleetName = "SG Gone");
        Assert.Equal("", TestUi.Read(() => launch.FleetNameError));
        ui.Post(() => { launch.Prompt = "again"; launch.Launch(); });
        await Wait.UntilAsync(() => Sent().Count() == 2, "second launch");
        Assert.Equal("SG Gone", Sent().Last().GetProperty("fleetName").GetString());
    }

    [Fact]
    public async Task An_edited_or_cleared_fleet_name_survives_redraws_and_blank_sends_none()
    {
        ui.Post(() => launch.FleetName = "SG Mine");
        await RosterLists(("Copilot bridge", true));
        await launch.RefreshAsync();
        ui.Post(() => { launch.Agent = Pick(launch.Agents, "codex"); launch.Agent = Pick(launch.Agents, "copilot"); });
        Assert.Equal("SG Mine", TestUi.Read(() => launch.FleetName));
        Assert.True(TestUi.Read(() => launch.HasDraft));

        ui.Post(() => launch.FleetName = "");
        await launch.RefreshAsync();
        ui.Post(() => { launch.Agent = Pick(launch.Agents, "codex"); launch.Agent = Pick(launch.Agents, "copilot"); });
        Assert.Equal("", TestUi.Read(() => launch.FleetName));
        ui.Post(() => { launch.Prompt = "go"; launch.Launch(); });
        await Wait.UntilAsync(() => launch.State == "started", "started");
        Assert.False(Assert.Single(Sent()).TryGetProperty("fleetName", out _));
        // The launch took the clear, as it takes a name: the box, still blank, is suggested again.
        await Wait.UntilAsync(() => launch.FleetName == "Copilot bridge 2", "a fresh suggestion after the blank launch");
        Assert.False(TestUi.Read(() => launch.HasDraft));

        // Typed after the launch went, before it started: that stays.
        held = async _ => { await Task.Delay(200); return outcome(default); };
        ui.Post(() => { launch.FleetName = ""; launch.Prompt = "again"; launch.Launch(); });
        ui.Post(() => launch.FleetName = "SG Later");
        await Wait.UntilAsync(() => Sent().Length == 2 && launch.State == "started", "second started");
        Assert.Equal("SG Later", TestUi.Read(() => launch.FleetName));
    }

    // ui.md 6.15 rule 1 (#7719): More options is closed the first time; while closed, what in it differs from the machine's defaults
    // for the agent is named beside it, and the defaults themselves (Allow all among them, rule 4) are not.
    [Fact]
    public void More_options_names_what_differs_from_the_defaults_beside_it_while_closed()
    {
        Assert.True(launch.ShowMachines); // named with one machine
        Assert.False(launch.MoreOpen);
        Assert.Equal("", launch.MoreSummary);
        var changed = new List<string?>();
        launch.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        ui.Post(() =>
        {
            launch.Model = Pick(launch.Models, "claude-opus-5.5");
            launch.Permissions = Pick(launch.PermissionChoices, LaunchProtocol.Ask);
            launch.CoordinatorRole = "Quality";
        });
        Assert.Contains(nameof(LaunchViewModel.MoreSummary), changed);
        Assert.Equal("Model claude-opus-5.5 · Ask permission · Role Quality", launch.MoreSummary);
        Assert.True(launch.ShowMoreSummary);

        ui.Post(() => launch.Resume = Pick(launch.Resumes, "old-1"));
        Assert.Equal("Resume: Fix the flaky test · Model claude-opus-5.5 · Ask permission", launch.MoreSummary);
        ui.Post(() => launch.Model = Pick(launch.Models, "gpt-6.1-sol"));
        Assert.Equal("Resume: Fix the flaky test · Ask permission", launch.MoreSummary);

        ui.Post(launch.ResumeASession);
        Assert.True(launch.MoreOpen);
        Assert.False(launch.ShowMoreSummary);
        Assert.Equal("Resume: Fix the flaky test · Ask permission", launch.MoreDescription);

        Assert.Equal("Model A · and 2 more", LaunchViewModel.Shorten(["Model A", "Effort high", "Context long"], 22));
        Assert.Equal("3 choices differ from the defaults", LaunchViewModel.Shorten(["Resume: a very long title", "Effort high", "Context long"], 10));
    }

    // Open or closed is the app's, for every machine, kept in its settings.
    [Fact]
    public void More_options_open_or_closed_is_remembered_in_the_apps_settings()
    {
        var prefs = new AppPreferences();
        var first = new LaunchViewModel(main, ui) { Prefs = () => prefs, SavePrefs = p => prefs = p };
        Assert.False(first.MoreOpen);
        first.MoreOpen = true;
        Assert.True(prefs.LaunchMoreOpen);
        Assert.True(new LaunchViewModel(main, ui) { Prefs = () => prefs, SavePrefs = p => prefs = p }.MoreOpen);
        first.MoreOpen = false;
        Assert.False(prefs.LaunchMoreOpen);
    }

    // ui.md 6.15 rule 4 (#7711): what the person picks is remembered on the machine, tuning for each agent, and a page opened
    // later starts from it; Allow all when nothing is.
    [Fact]
    public async Task Launch_remembers_the_choices_picked_on_a_machine_and_each_agents_tuning()
    {
        var prefs = new AppPreferences();
        LaunchViewModel Page() => TestUi.Read(() => { var l = new LaunchViewModel(main, ui) { Prefs = () => prefs, SavePrefs = p => prefs = p }; l.Opened(); return l; });
        Assert.Equal(LaunchProtocol.AllowAll, launch.Permissions!.Value);
        var first = Page();
        await Wait.UntilAsync(() => first.ShowForm, "the choices");
        ui.Post(() =>
        {
            first.Model = Pick(first.Models, "claude-opus-5.5");
            first.Effort = Pick(first.Efforts, "high");
            first.Permissions = Pick(first.PermissionChoices, LaunchProtocol.Ask);
            first.Agent = Pick(first.Agents, "codex");
        });
        Assert.Equal("", first.Model!.Value); // Codex starts from its own default

        var again = Page();
        await Wait.UntilAsync(() => again.ShowForm, "the choices again");
        Assert.Equal(("codex", LaunchProtocol.Ask), (again.Agent!.Value, again.Permissions!.Value));
        ui.Post(() => again.Agent = Pick(again.Agents, "copilot"));
        Assert.Equal(("claude-opus-5.5", "high"), (again.Model!.Value, again.Effort!.Value));
        Assert.Equal("", again.ModelNote);
    }

    // #7720 (ui.md 6.15 rule 6): a profile is not an account. Profile has no control on the form, and a Profile an earlier app
    // remembered is neither offered nor sent, so the session gets the default the machine shows (the Dec 13 P0 was a silent switch).
    [Fact]
    public async Task A_profile_an_earlier_app_remembered_is_never_sent_and_is_dropped_when_the_agent_is_remembered_again()
    {
        options = options with
        {
            Agents = [new LaunchAgent { Id = "copilot", Label = "Copilot", Kind = AgentKind.Copilot, Profiles = ["work", "home"], Models = ["m1", "m2"], Defaults = new LaunchTuning { Profile = "home" } }],
        };
        await launch.RefreshAsync();
        var earlier = JsonSerializer.Deserialize<LaunchMemory>("""{"Agent":"copilot","Agents":{"copilot":{"Profile":"work"}}}""")!;
        var prefs = new AppPreferences { LaunchChoices = new Dictionary<string, LaunchMemory> { [Machine.LocalKey] = earlier } };
        var page = TestUi.Read(() => { var l = new LaunchViewModel(main, ui) { Prefs = () => prefs, SavePrefs = p => prefs = p }; l.Opened(); return l; });
        await Wait.UntilAsync(() => page.ShowForm, "the choices");
        Assert.Null(page.Settings().Profile);

        ui.Post(() => { page.Model = Pick(page.Models, "m2"); page.Launch(); });
        await Wait.UntilAsync(() => page.State == "started", "started");
        var sent = Assert.Single(Sent());
        Assert.False(sent.TryGetProperty("profile", out var p) && p.ValueKind != JsonValueKind.Null, $"sent a profile: {sent}");
        Assert.DoesNotContain("Profile", JsonSerializer.Serialize(prefs.LaunchChoices![Machine.LocalKey]), StringComparison.Ordinal);
    }

    // A remembered value no longer offered falls back to the default, says so once at its control, and is never sent.
    [Fact]
    public async Task A_remembered_choice_no_longer_offered_falls_back_with_a_note_and_is_never_sent()
    {
        var prefs = new AppPreferences
        {
            LaunchChoices = new Dictionary<string, LaunchMemory>
            {
                [Machine.LocalKey] = new() { Agent = "gone", AgentLabel = "Old agent", Workspace = "moved", Permissions = "askFirst", Agents = new Dictionary<string, LaunchAgentMemory> { ["copilot"] = new(Model: "retired-model", Effort: "low") } },
            },
        };
        var page = TestUi.Read(() => { var l = new LaunchViewModel(main, ui) { Prefs = () => prefs, SavePrefs = p => prefs = p }; l.Opened(); return l; });
        await Wait.UntilAsync(() => page.ShowForm, "the choices");
        Assert.Equal("Old agent is no longer offered on Test PC. Using the default.", page.AgentNote);
        Assert.Equal("moved is no longer offered on Test PC. Using the default.", page.WorkspaceNote);
        Assert.Equal("retired-model is no longer offered on Test PC. Using the default.", page.ModelNote);
        Assert.Equal("", page.EffortNote);
        Assert.Equal("askFirst is no longer offered on Test PC. Using the default.", page.PermissionsNote);
        var s = page.Settings();
        Assert.Equal(("copilot", "bridge", "gpt-6.1-sol", "low", LaunchProtocol.AllowAll), (s.Agent, s.Workspace, s.Model, s.Effort, s.Permissions));

        ui.Post(() => page.Model = Pick(page.Models, "claude-opus-5.5"));
        Assert.Equal("", page.ModelNote);
        Assert.Equal("Old agent is no longer offered on Test PC. Using the default.", page.AgentNote);
        Assert.Equal("claude-opus-5.5", prefs.LaunchChoices![Machine.LocalKey].Agents!["copilot"].Model);
        ui.Post(() => page.Permissions = Pick(page.PermissionChoices, LaunchProtocol.Ask));
        Assert.Equal("", page.PermissionsNote);
    }

    // ui.md 6.15 rules 3 and 4: checked every time the form is drawn, so a pick that survived an earlier draw and that a
    // later answer drops falls back with its note too.
    [Fact]
    public async Task A_pick_a_later_answer_no_longer_offers_falls_back_with_a_note()
    {
        options = options with { Workspaces = [.. options.Workspaces, new LaunchWorkspace { Label = "plain", Path = @"C:\src\plain" }] };
        await launch.RefreshAsync();
        ui.Post(() => { launch.Workspace = Pick(launch.Workspaces, "plain"); launch.Model = Pick(launch.Models, "claude-opus-5.5"); });
        await launch.RefreshAsync();
        Assert.Equal(("", ""), (launch.WorkspaceNote, launch.ModelNote));

        options = Options() with { Agents = [Options().Agents[0] with { Models = ["gpt-6.1-sol"] }, .. Options().Agents.Skip(1)] };
        await launch.RefreshAsync();
        Assert.Equal("plain is no longer offered on Test PC. Using the default.", launch.WorkspaceNote);
        Assert.Equal("claude-opus-5.5 is no longer offered on Test PC. Using the default.", launch.ModelNote);
        var s = launch.Settings();
        Assert.Equal(("bridge", "gpt-6.1-sol"), (s.Workspace, s.Model));
    }

    // #7952: an agent that stops offering a whole tuning axis still names the picked value that won't be sent.
    [Fact]
    public async Task A_pick_on_a_tuning_axis_the_agent_stops_offering_falls_back_with_a_note()
    {
        ui.Post(() => launch.Effort = Pick(launch.Efforts, "high"));
        options = Options() with { Agents = [Options().Agents[0] with { Efforts = [] }, .. Options().Agents.Skip(1)] };
        await launch.RefreshAsync();
        Assert.False(launch.ShowEffort);
        Assert.Equal("high is no longer offered on Test PC. Using the default.", launch.EffortNote);
        Assert.Null(launch.Settings().Effort);
    }

    [Fact]
    public async Task The_role_box_is_hidden_and_not_sent_when_resuming()
    {
        ui.Post(() => { launch.CoordinatorRole = "sre"; launch.Resume = Pick(launch.Resumes, "old-1"); });
        Assert.False(launch.ShowCoordinatorRole);
        ui.Post(launch.Launch);
        await Wait.UntilAsync(() => launch.State == "started", "started");
        Assert.False(Assert.Single(Sent()).TryGetProperty("coordinatorRole", out _));
    }

    // #1064: a resume the host holds back while its discovery is held is a wait, not a refusal.
    [Fact]
    public async Task A_resume_the_host_holds_back_while_its_discovery_is_held_says_it_waits_for_the_machine()
    {
        outcome = _ => new LaunchResult(LaunchOutcome.Busy, "Held: session discovery is waiting on an unrecognised copilot process (pid 4120)");
        ui.Post(() => launch.Resume = Pick(launch.Resumes, "old-1"));
        ui.Post(launch.Launch);

        await Wait.UntilAsync(() => launch.State == "busy", "busy");
        Assert.Equal("Test PC is still finding its sessions. Try Launch again in a moment.", launch.StatusText);
        Assert.Equal(Tone.Progress, launch.StatusTone);
    }

    [Fact]
    public async Task Resuming_reopens_a_session_in_its_own_folder_so_no_workspace_is_sent_and_it_leaves_the_list()
    {
        ui.Post(() => launch.Resume = Pick(launch.Resumes, "old-1"));
        Assert.False(launch.ShowWorkspace);
        Assert.Equal("A resumed session reopens in its own folder.", launch.Note);
        Assert.Equal(["copilot"], launch.Agents.Select(a => a.Value));
        options = options with { Resumable = [] };

        ui.Post(launch.Launch);

        await Wait.UntilAsync(() => launch.State == "started", "started");
        var sent = Assert.Single(Sent());
        Assert.Equal("old-1", sent.GetProperty("resume").GetString());
        Assert.False(sent.TryGetProperty("workspace", out _));
        await Wait.UntilAsync(() => launch.Resumes.Count == 1 && !launch.ShowResume, "the resumed session to leave the list");
        Assert.True(launch.ShowWorkspace);
    }

    [Fact]
    public void An_agent_that_starts_only_on_a_first_message_is_not_launched_without_one()
    {
        ui.Post(() => launch.Agent = Pick(launch.Agents, "codex"));
        Assert.Equal("Codex starts on a first message: what should it do?", launch.PromptPlaceholder);
        // The model picked for Copilot does not carry over to Codex.
        Assert.Equal("", launch.Model!.Value);

        ui.Post(launch.Launch);

        Assert.Equal("Not launched: Codex starts its session only on a first message; give it a prompt.", launch.Problem);
        Assert.Equal("", launch.StatusText);
        Assert.Empty(Sent());
    }

    [Fact]
    public async Task Busy_says_why_and_starts_nothing_and_the_next_press_is_a_new_launch()
    {
        outcome = _ => new LaunchResult(LaunchOutcome.Busy, "Claude in bridge is waiting for a person to answer whether to trust that folder");
        ui.Post(launch.Launch);
        await Wait.UntilAsync(() => launch.State == "busy", "busy");
        Assert.Equal("Not launched: Claude in bridge is waiting for a person to answer whether to trust that folder. Try again in a moment.", launch.StatusText);
        Assert.Equal(Tone.Warn, launch.StatusTone);

        outcome = _ => new LaunchResult(LaunchOutcome.Started) { Session = "new-2" };
        ui.Post(launch.Launch);
        await Wait.UntilAsync(() => launch.State == "started", "started");
        var requests = Sent().Select(s => s.GetProperty("request").GetString()).ToList();
        Assert.Equal(2, requests.Distinct().Count());
    }

    [Theory]
    [InlineData("Busy: Codex in X is waiting for a person to answer whether to trust that folder, so nothing was launched. Try again in a couple of minutes.", "Busy: Codex in X is waiting for a person to answer whether to trust that folder, so nothing was launched. Try again in a couple of minutes.")]
    [InlineData("Held: discovery is waiting. Try again in a minute or two.", "Held: discovery is waiting. Try again in a minute or two.")]
    [InlineData("the host is preparing a departure", "Not launched: the host is preparing a departure. Try again in a moment.")]
    [InlineData("Busy: another launch is running", "Busy: another launch is running. Try again in a moment.")]
    [InlineData("the host is busy. TRY AGAIN later!", "Not launched: the host is busy. TRY AGAIN later!")]
    [InlineData(null, "Not launched: the machine is busy with another launch. Try again in a moment.")]
    [InlineData("", "Not launched: the machine is busy with another launch. Try again in a moment.")]
    public async Task Busy_with_host_advice_is_not_repeated(string? reason, string expected)
    {
        outcome = _ => new LaunchResult(LaunchOutcome.Busy, reason);
        ui.Post(launch.Launch);

        await Wait.UntilAsync(() => launch.State == "busy", "busy");
        Assert.Equal(expected, launch.StatusText);
        Assert.Equal(Tone.Warn, launch.StatusTone);
    }

    // #7712: a refusal in the person's words, read from the host's reason or code.
    [Theory]
    [InlineData("no workspace is approved on this machine; approve a folder first", null, "Not launched: no approved folder on Test PC.")]
    [InlineData("model not offered by Test PC: 'gpt-x' for Copilot; it offers a, b", null, "Not launched: Test PC doesn't offer gpt-x.")]
    [InlineData("Unknown effort 'max' for Copilot; it offers low", null, "Not launched: Test PC doesn't offer max.")]
    [InlineData("launching is turned off on this machine", "kill-switch", "Test PC isn't taking launches: launching is turned off on this machine.")]
    [InlineData("agent launch is off on this machine (agents.launch.enabled), so a launch cannot give the session the agent launch scope", "kill-switch",
        "Not launched: agent launch is off on this machine (agents.launch.enabled), so a launch cannot give the session the agent launch scope.")]
    [InlineData("Unknown profile 'Bob's work' - this machine has default", null, "Not launched: Test PC doesn't offer Bob's work.")]
    [InlineData("profile not offered by Test PC: 'Bob's work'; it offers default", null, "Not launched: Test PC doesn't offer Bob's work.")]
    [InlineData("the prompt names a file", "bad-argument", "Not launched: the prompt names a file.")]
    [InlineData(null, null, "Not launched: Test PC gave no reason. Nothing was started.")]
    public async Task A_refusal_says_what_to_do_next(string? reason, string? code, string expected)
    {
        outcome = _ => new LaunchResult(LaunchOutcome.Refused, reason) { Code = code };
        ui.Post(launch.Launch);

        await Wait.UntilAsync(() => launch.State == "refused", "refused");
        Assert.Equal(expected, launch.StatusText);
        Assert.Equal(Tone.Bad, launch.StatusTone);
    }

    [Fact]
    public async Task A_refusal_naming_a_choice_no_longer_offered_reads_the_choices_again_and_focuses_that_picker()
    {
        string? focused = null;
        launch.FocusRequested += f => focused = f;
        var listed = Volatile.Read(ref optionsAsked);
        outcome = _ => new LaunchResult(LaunchOutcome.Refused, "model not offered by Test PC: 'gpt-x' for Copilot; it offers a");
        ui.Post(launch.Launch);

        await Wait.UntilAsync(() => focused is not null && Volatile.Read(ref optionsAsked) > listed, "focus and a fresh listing");
        Assert.Equal("model", focused);
        Assert.True(launch.MoreOpen);
    }

    // #7967: a machine name holding ": '" is taken off by the name shown; without it the value is in doubt and the host's words stay.
    [Fact]
    public void A_not_offered_reason_from_a_machine_whose_name_holds_quotes_reads_the_value_by_that_name()
    {
        const string reason = "model not offered by Desk: 'Work': 'gpt-x' for Copilot; it offers gpt-y";
        Assert.Equal((LaunchViewModel.Refusal.NotOffered, "model", "gpt-x"), LaunchViewModel.Classify(reason, null, "Desk: 'Work'"));
        Assert.Equal((LaunchViewModel.Refusal.Other, (string?)null, (string?)null), LaunchViewModel.Classify(reason, null, "Other PC"));
        Assert.Equal((LaunchViewModel.Refusal.NotOffered, "profile", "Bob's work"), LaunchViewModel.Classify("profile not offered by Test PC: 'Bob's work'; it offers default", null, null));
    }

    [Fact]
    public async Task A_refusal_focuses_its_picker_only_once_the_choices_read_again_are_applied()
    {
        string? focused = null;
        launch.FocusRequested += f => focused = f;
        var listed = Volatile.Read(ref optionsAsked);
        var release = new TaskCompletionSource();
        host.OnAsync(LaunchProtocol.Options, async _ => { Interlocked.Increment(ref optionsAsked); await FakeHost.Until(release.Task); return options; });
        outcome = _ => new LaunchResult(LaunchOutcome.Refused, "model not offered by Test PC: 'gpt-x' for Copilot; it offers a");
        ui.Post(launch.Launch);

        await Wait.UntilAsync(() => launch.State == "refused" && Volatile.Read(ref optionsAsked) > listed, "refused and listing again");
        await Task.Delay(200);
        Assert.Null(focused);
        release.SetResult();
        await Wait.UntilAsync(() => focused is not null, "focus after the listing");
        Assert.Equal("model", focused);
        Assert.True(launch.MoreOpen);
    }

    [Fact]
    public async Task A_refusal_that_arrives_after_the_page_is_left_neither_opens_nor_focuses_anything()
    {
        string? focused = null;
        launch.FocusRequested += f => focused = f;
        var gate = new TaskCompletionSource();
        held = async _ => { await gate.Task; return new LaunchResult(LaunchOutcome.Refused, "model not offered by Test PC: 'gpt-x' for Copilot; it offers a"); };
        ui.Post(launch.Launch);
        await Wait.UntilAsync(() => Sent().Length > 0, "sent");
        ui.Post(launch.Closed);
        gate.SetResult();

        await Wait.UntilAsync(() => launch.State == "refused", "refused");
        Assert.Equal((null, false), (focused, launch.MoreOpen));
    }

    [Fact]
    public async Task A_failed_start_names_the_agent_and_a_missing_program_says_what_was_not_found()
    {
        outcome = _ => new LaunchResult(LaunchOutcome.Failed, "not found") { Code = "executableNotFound" };
        ui.Post(launch.Launch);

        await Wait.UntilAsync(() => launch.State == "failed", "failed");
        Assert.Matches("^Couldn't start [A-Z][^:]*: Test PC couldn't find a program it needs to start it\\.", launch.StatusText);
    }

    // Chief S54 (Dec 18, owner P1): plain words in place of the code, and the session to open; a host from before sends the code alone.
    [Theory]
    [InlineData(true, "This session is still running headless. Open it instead.")]
    // #8484 review: an older host sent the code alone for a stale row or an unreadable store too, so it does not say the session runs.
    [InlineData(false, "Couldn't resume this session. If it's still in the session list, open it from there.")]
    public async Task A_resume_of_a_session_still_running_headless_says_so_and_offers_to_open_it(bool current, string expected)
    {
        outcome = _ => current
            ? new LaunchResult(LaunchOutcome.Refused, "This session is still running headless. Open it instead.") { Code = "unsupported:console-retired", Session = "headless-1" }
            : new LaunchResult(LaunchOutcome.Refused, "unsupported:console-retired");
        ui.Post(launch.Launch);

        await Wait.UntilAsync(() => launch.State == "refused", "refused");
        Assert.Equal((expected, Tone.Warn, current), (launch.StatusText, launch.StatusTone, launch.ShowOpen));
        // #10338 review: a refusal is said assertively (ui.md 9.1), though its tone stays a warning.
        Assert.True(launch.StatusUrgent);
    }

    // #8484 review: the refusal means the Resume list was stale, so the choices reload and the session drops off it.
    [Fact]
    public async Task A_still_headless_refusal_reloads_the_choices()
    {
        await Wait.UntilAsync(() => Volatile.Read(ref optionsAsked) > 0 && launch.CanReload, "first choices");
        var asked = Volatile.Read(ref optionsAsked);
        outcome = _ => new LaunchResult(LaunchOutcome.Refused, "This session is still running headless. Open it instead.") { Code = "unsupported:console-retired", Session = "headless-1" };
        ui.Post(launch.Launch);

        await Wait.UntilAsync(() => launch.State == "refused", "refused");
        await Wait.UntilAsync(() => Volatile.Read(ref optionsAsked) > asked, "choices reloaded");
    }

    // #8484 review: any refused resume may mean the list offered a session it should not have (an unreadable store, a stale keeper row).
    [Fact]
    public async Task A_refused_resume_reloads_the_choices()
    {
        await Wait.UntilAsync(() => Volatile.Read(ref optionsAsked) > 0 && launch.CanReload, "first choices");
        var asked = Volatile.Read(ref optionsAsked);
        outcome = _ => new LaunchResult(LaunchOutcome.Refused, "Can't check running sessions: IOException");
        ui.Post(() => { launch.Resume = Pick(launch.Resumes, "old-1"); launch.Launch(); });

        await Wait.UntilAsync(() => launch.State == "refused", "refused");
        await Wait.UntilAsync(() => Volatile.Read(ref optionsAsked) > asked, "choices reloaded");
    }

    // Copilot review (#8484): the session a refused resume named, gone from the reloaded list, is not quietly swapped for New session
    // with its first message still there: Launch sends nothing until New session or another session is picked.
    [Fact]
    public async Task A_refused_resume_whose_session_leaves_the_list_waits_for_a_pick_before_launching_again()
    {
        await Wait.UntilAsync(() => Volatile.Read(ref optionsAsked) > 0 && launch.CanReload, "first choices");
        outcome = _ => new LaunchResult(LaunchOutcome.Refused, "This session is still running headless. Open it instead.") { Code = "unsupported:console-retired", Session = "headless-1" };
        options = options with { Resumable = [] };
        ui.Post(() => { launch.Prompt = "Carry on with the flaky test"; launch.Resume = Pick(launch.Resumes, "old-1"); launch.Launch(); });
        await Wait.UntilAsync(() => launch.State == "refused", "refused");
        await Wait.UntilAsync(() => launch.Resumes.Count == 1, "the session gone from the list");

        Assert.Null(launch.Resume);
        ui.Post(launch.Launch);
        await Wait.UntilAsync(() => launch.Problem.Length > 0, "not launched");
        Assert.Equal("Not launched: the session picked to resume is no longer offered; pick New session or another session to resume.", launch.Problem);
        Assert.Single(Sent());

        outcome = _ => new LaunchResult(LaunchOutcome.Started) { Session = "new-1" };
        ui.Post(() => { launch.Resume = Pick(launch.Resumes, ""); launch.Launch(); });
        await Wait.UntilAsync(() => launch.State == "started", "started");
        Assert.Equal("Carry on with the flaky test", Sent()[1].GetProperty("prompt").GetString());
    }

    // #8484 review: Reload choices can drop the session while its resume is still on its way. The pick is held from the press, not
    // only from the refusal, so the refusal arriving after it still leaves Resume unpicked.
    [Fact]
    public async Task A_resume_whose_session_leaves_a_list_reloaded_before_its_refusal_waits_for_a_pick()
    {
        await Wait.UntilAsync(() => Volatile.Read(ref optionsAsked) > 0 && launch.CanReload, "first choices");
        var gate = new TaskCompletionSource();
        held = async _ =>
        {
            await FakeHost.Until(gate.Task);
            return new LaunchResult(LaunchOutcome.Refused, "This session is still running headless. Open it instead.") { Code = "unsupported:console-retired", Session = "headless-1" };
        };
        ui.Post(() => { launch.Prompt = "Carry on with the flaky test"; launch.Resume = Pick(launch.Resumes, "old-1"); launch.Launch(); });
        await Wait.UntilAsync(() => Sent().Length == 1, "sent");
        options = options with { Resumable = [] };
        await launch.RefreshAsync();
        Assert.Null(launch.Resume);

        gate.SetResult();
        await Wait.UntilAsync(() => launch.State == "refused", "refused");
        ui.Post(launch.Launch);
        await Wait.UntilAsync(() => launch.Problem.Length > 0, "not launched");
        Assert.Equal("Not launched: the session picked to resume is no longer offered; pick New session or another session to resume.", launch.Problem);
        Assert.Single(Sent());
    }

    // A resume that started has left the list for that reason: the next launch is New session again, not held.
    [Fact]
    public async Task A_resume_that_started_after_its_session_left_a_reloaded_list_does_not_hold_the_next_launch()
    {
        await Wait.UntilAsync(() => Volatile.Read(ref optionsAsked) > 0 && launch.CanReload, "first choices");
        var gate = new TaskCompletionSource();
        held = async _ => { await FakeHost.Until(gate.Task); return new LaunchResult(LaunchOutcome.Started) { Session = "old-1" }; };
        ui.Post(() => { launch.Resume = Pick(launch.Resumes, "old-1"); launch.Launch(); });
        await Wait.UntilAsync(() => Sent().Length == 1, "sent");
        options = options with { Resumable = [] };
        await launch.RefreshAsync();

        gate.SetResult();
        await Wait.UntilAsync(() => launch.State == "started", "started");
        await Wait.UntilAsync(() => launch.Resume?.Value == "", "New session");
        held = null;
        outcome = _ => new LaunchResult(LaunchOutcome.Started) { Session = "new-1" };
        ui.Post(launch.Launch);
        await Wait.UntilAsync(() => Sent().Length == 2, "launched");
        Assert.Equal("", launch.Problem);
    }

    [Fact]
    public async Task A_launch_whose_response_is_lost_is_sent_again_with_the_same_request_and_starts_once()
    {
        var gate = new TaskCompletionSource();
        var first = true;
        held = async _ =>
        {
            // Held until the pipe has closed, so this first outcome is surely lost.
            if (first) { first = false; gate.SetResult(); await host.UntilClosed(); }
            return new LaunchResult(LaunchOutcome.Started) { Session = "new-1" };
        };
        ui.Post(launch.Launch);
        await gate.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await host.StopAsync();
        host.Start();

        await Wait.UntilAsync(() => launch.State == "started", "started");
        var requests = Sent().Select(s => s.GetProperty("request").GetString()).ToList();
        Assert.True(requests.Count >= 2);
        Assert.Single(requests.Distinct());
    }

    [Fact]
    public async Task A_resent_launch_that_comes_back_busy_was_not_launched_and_says_so()
    {
        var gate = new TaskCompletionSource();
        var first = true;
        held = async _ =>
        {
            if (first) { first = false; gate.SetResult(); await host.UntilClosed(); return new LaunchResult(LaunchOutcome.Started) { Session = "never-seen" }; }
            return new LaunchResult(LaunchOutcome.Busy, "Busy: Copilot in bridge is waiting for a person to answer whether to trust that folder");
        };
        ui.Post(launch.Launch);
        await gate.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await host.StopAsync();
        host.Start();

        await Wait.UntilAsync(() => launch.State == "busy", "busy");
        Assert.Equal(2, Sent().Length);
    }

    [Fact]
    public async Task An_outcome_this_app_does_not_know_reads_as_unconfirmed()
    {
        outcome = _ => new { outcome = "queued" };
        ui.Post(launch.Launch);

        await Wait.UntilAsync(() => launch.State == "unconfirmed", "unconfirmed");
        Assert.Equal("Not confirmed whether the session started. Check Test PC before launching again.", launch.StatusText);
    }

    [Fact]
    public async Task A_prompt_typed_while_a_launch_is_on_its_way_is_kept_when_it_starts()
    {
        var gate = new TaskCompletionSource();
        held = async _ => { await FakeHost.Until(gate.Task); return new LaunchResult(LaunchOutcome.Started) { Session = "new-1" }; };
        ui.Post(() => { launch.Prompt = "First."; launch.Launch(); });
        await Wait.UntilAsync(() => Sent().Length == 1, "the launch to go");

        ui.Post(() => launch.Prompt = "Next.");
        gate.SetResult();

        await Wait.UntilAsync(() => launch.State == "started", "started");
        Assert.Equal("Next.", launch.Prompt);
    }

    [Fact]
    public async Task The_choices_are_fetched_only_once_the_page_is_opened()
    {
        var asked = optionsAsked;
        var unseen = new LaunchViewModel(main, ui);
        // A fetch would have been written as it was made: once the host has everything sent
        // before this, none was.
        await connection.CallAsync(FakeHost.Barrier);
        Assert.Equal(asked, optionsAsked);

        // B2 (#7697): drawn at once from what the machine answered last, then asked once, as this host announces no changes.
        unseen.Opened();
        Assert.True(unseen.ShowForm);
        await Wait.UntilAsync(() => optionsAsked == asked + 1, "asked once the page opened");
    }

    [Fact]
    public void A_prompt_too_long_once_sent_is_not_launched()
    {
        ui.Post(() => { launch.Prompt = new string('\\', 11000); launch.Launch(); });

        Assert.StartsWith("Not launched: the prompt is too long once sent", launch.Problem);
        Assert.Empty(Sent());
    }

    [Fact]
    public async Task A_reload_that_fails_says_so_rather_than_keeping_old_choices()
    {
        host.On(LaunchProtocol.Options, _ => throw new InvalidOperationException("the catalog could not be read"));
        await launch.RefreshAsync();

        Assert.False(launch.ShowForm);
        Assert.StartsWith("Couldn't get the choices from Test PC", launch.Note);
        Assert.True(launch.ShowReload);
    }

    [Theory]
    [InlineData(false, "deadline")]
    [InlineData(true, @"C:\private\unknown-reason")]
    public async Task Incomplete_resume_choices_show_a_quiet_notice_even_when_no_sessions_were_checked(bool empty, string reason)
    {
        options = options with { Resumable = empty ? [] : options.Resumable, ResumableIncomplete = new(7, reason) };
        await launch.RefreshAsync();

        Assert.True(launch.ShowResumeIncomplete);
        Assert.Equal("Some sessions weren't checked in time. Reload choices to try again.", launch.ResumeIncompleteText);
        Assert.True(launch.ShowReload && launch.CanReload);
        Assert.Equal("Reload choices", launch.ReloadText);
    }

    [Fact]
    public async Task An_unreadable_ownership_store_says_running_sessions_could_not_be_checked()
    {
        options = options with { Resumable = [], ResumableIncomplete = new(2, "unreadable: IOException") };
        await launch.RefreshAsync();

        Assert.True(launch.ShowResumeIncomplete);
        Assert.Equal("Can't check running sessions: IOException. Reload choices to try again.", launch.ResumeIncompleteText);
        // #8484 review: a cause that is not a bare type name may carry a path or message, so it is never shown.
        Assert.Equal(LaunchViewModel.ResumeIncomplete("deadline"), LaunchViewModel.ResumeIncomplete(@"unreadable: C:\Users\me\inbox.db is locked"));
        // #8484 review: a bare type name of any length is shown, as the host sends it uncut.
        var longName = string.Concat(Enumerable.Repeat("Long", 30)) + "Exception";
        Assert.Equal($"Can't check running sessions: {longName}. Reload choices to try again.", LaunchViewModel.ResumeIncomplete($"unreadable: {longName}"));
    }

    [Fact]
    public async Task A_clean_reload_clears_the_incomplete_resume_notice_and_notifies_the_view()
    {
        options = options with { ResumableIncomplete = new(1, "deadline") };
        await launch.RefreshAsync();
        Assert.True(launch.ShowResumeIncomplete);
        var cleared = false;
        launch.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LaunchViewModel.ShowResumeIncomplete) && !launch.ShowResumeIncomplete) { cleared = true; }
        };
        options = options with { ResumableIncomplete = null };

        await launch.RefreshAsync();

        Assert.False(launch.ShowResumeIncomplete);
        Assert.True(cleared);
        Assert.True(launch.ShowForm);
    }

    [Fact]
    public void A_host_that_does_not_send_resume_omissions_shows_no_incomplete_notice()
    {
        Assert.False(launch.ShowResumeIncomplete);
        Assert.True(launch.ShowForm);
    }

    [Fact]
    public async Task Try_again_after_a_failed_send_shows_what_became_of_it_not_an_older_error()
    {
        options = options with { AgentLaunch = true };
        ui.Post(launch.Opened);
        await Wait.UntilAsync(() => launch.ShowMayStartAgents, "the tick");
        ui.Post(() => launch.MayStartAgents = true);
        var fail = true;
        outcome = _ => fail ? throw new InvalidOperationException("the launcher could not be found") : new LaunchResult(LaunchOutcome.Started) { Session = "new-1" };
        ui.Post(launch.Launch);
        await Wait.UntilAsync(() => launch.ShowResend, "the failure");
        Assert.True(launch.MayStartAgents);
        var original = Assert.Single(Sent());
        Assert.Equal(AgentProtocol.ScopeReadReplyLaunch, original.GetProperty("agentScope").GetString());
        ui.Post(() => { launch.Agent = Pick(launch.Agents, "codex"); launch.Prompt = ""; launch.Launch(); });
        // Said apart: the failure, and what Try again would send, stay as they were.
        Assert.StartsWith("Not launched: Codex", launch.Problem);
        Assert.Contains("Try again sends that same launch to Test PC: copilot in bridge, allow all.", launch.StatusText);

        fail = false;
        ui.Post(launch.Resend);

        await Wait.UntilAsync(() => launch.State == "started", "started");
        Assert.StartsWith("Session started", TestUi.Read(() => launch.StatusText));
        Assert.Equal(original.GetRawText(), Sent()[1].GetRawText());
        ui.Post(() => { launch.Agent = Pick(launch.Agents, "copilot"); launch.Prompt = "next"; launch.Launch(); });
        await Wait.UntilAsync(() => Sent().Length == 3, "next launch");
        Assert.Equal(AgentProtocol.ScopeReadReplyLaunch, Sent()[2].GetProperty("agentScope").GetString());
    }

    // gpt-6.1-sol review: an earlier launch's late outcome does not tick again a box the person unticked for the next launch.
    [Fact]
    public async Task A_late_outcome_keeps_an_untick_made_after_its_launch_went()
    {
        options = options with { AgentLaunch = true };
        ui.Post(launch.Opened);
        await Wait.UntilAsync(() => launch.ShowMayStartAgents, "the tick");
        ui.Hold();
        launch.Prompt = "first";
        launch.Launch();
        await Wait.UntilAsync(() => Sent().Length == 1, "the first launch");
        launch.MayStartAgents = false;
        ui.Release();
        await Wait.UntilAsync(() => launch.State == "started", "started");
        Assert.False(launch.MayStartAgents);
        ui.Post(() => { launch.Prompt = "next"; launch.Launch(); });
        await Wait.UntilAsync(() => Sent().Length == 2, "the next launch");
        Assert.False(Sent()[1].TryGetProperty("agentScope", out _));
    }

    [Fact]
    public async Task A_failed_send_keeps_the_persons_untick()
    {
        options = options with { AgentLaunch = true };
        ui.Post(launch.Opened);
        await Wait.UntilAsync(() => launch.ShowMayStartAgents, "the tick");
        outcome = _ => throw new InvalidOperationException("the launcher could not be found");
        ui.Post(() => { launch.MayStartAgents = false; launch.Launch(); });
        await Wait.UntilAsync(() => launch.ShowResend, "the failure");
        Assert.False(launch.MayStartAgents);
        Assert.False(Assert.Single(Sent()).TryGetProperty("agentScope", out _));
    }

    // #7636 follow-up: a refused ticked launch (a full headless store, before the host's options catch up) leaves Headless unticked, so the
    // next press is typed; a start ticks it again.
    [Fact]
    public async Task A_refused_headless_launch_unticks_headless_so_the_next_press_is_typed()
    {
        options = options with { Headless = true, Workspaces = [.. options.Workspaces, new LaunchWorkspace { Label = "plain", Path = @"C:\src\plain" }] };
        await launch.RefreshAsync();
        ui.Post(() => { launch.Agent = Pick(launch.Agents, "copilot"); launch.Workspace = Pick(launch.Workspaces, "plain"); launch.Permissions = Pick(launch.PermissionChoices, LaunchProtocol.AllowAll); });
        Assert.True(launch.ShowHeadless);
        outcome = _ => new LaunchResult(LaunchOutcome.Refused, "the headless launch store has no room");
        ui.Post(() => { launch.Prompt = "go"; launch.Launch(); });
        await Wait.UntilAsync(() => launch.State == "refused", "refused");
        Assert.False(launch.Headless);

        outcome = _ => new LaunchResult(LaunchOutcome.Started) { Session = "new-1" };
        ui.Post(launch.Launch);
        await Wait.UntilAsync(() => launch.State == "started", "started");
        Assert.False(Sent()[^1].TryGetProperty("headless", out _));
        Assert.True(launch.Headless);
    }

    [Fact]
    public async Task A_launch_the_machine_reports_failed_can_be_tried_again_as_a_new_request()
    {
        outcome = _ => new LaunchResult(LaunchOutcome.Failed, "the agent process exited at once");
        ui.Post(launch.Launch);
        await Wait.UntilAsync(() => launch.State == "failed", "failed");
        Assert.True(launch.ShowResend);

        outcome = _ => new LaunchResult(LaunchOutcome.Started) { Session = "new-1" };
        ui.Post(launch.Resend);

        await Wait.UntilAsync(() => launch.State == "started", "started");
        var requests = Sent().Select(s => s.GetProperty("request").GetString()).ToList();
        Assert.Equal(2, requests.Distinct().Count());
    }

    [Fact]
    public async Task Try_again_after_a_host_error_never_sends_the_launch_to_a_host_that_restarted_since()
    {
        outcome = _ => throw new InvalidOperationException("the launcher could not be found");
        ui.Post(launch.Launch);
        await Wait.UntilAsync(() => launch.ShowResend, "the failure");
        // The host may have started something before it failed; a new process would not know.
        await host.StopAsync();
        host.Status = FakeHost.StatusOf() with { ProcessId = 4343 };
        host.Start();
        await Wait.UntilAsync(() => connection.HostInstance?.StartsWith("4343@", StringComparison.Ordinal) == true && launch.ShowResend, "the restarted host");

        ui.Post(launch.Resend);

        await Wait.UntilAsync(() => launch.State == "unconfirmed", "unconfirmed");
        Assert.Single(Sent());
    }

    [Fact]
    public async Task A_launch_pressed_as_the_connection_drops_says_it_is_waiting_for_it()
    {
        // The page has not heard yet that the host went.
        ui.Hold();
        await host.StopAsync();
        await Wait.UntilAsync(() => host.Channels.All(c => !c.IsOpen), "the pipe to close");

        launch.Launch();

        Assert.Equal("waiting", launch.State);
        Assert.False(launch.StatusUrgent);
        Assert.StartsWith("Waiting for the connection", launch.StatusText);
        ui.Release();
    }

    [Fact]
    public async Task Context_goes_as_picked_and_starts_again_from_defaults_for_another_agent_and_no_profile_is_sent_even_when_offered()
    {
        options = options with
        {
            Agents =
            [
                new LaunchAgent { Id = "copilot", Label = "Copilot", Kind = AgentKind.Copilot, Profiles = ["work", "home"], Contexts = ["200k", "1m"], Defaults = new LaunchTuning { Profile = "home" } },
                new LaunchAgent { Id = "claude", Label = "Claude", Kind = AgentKind.Claude, Contexts = ["1m"] },
            ],
        };
        await launch.RefreshAsync();
        Assert.True(launch.ShowContext);

        ui.Post(() => launch.Context = Pick(launch.Contexts, "1m"));
        // Another agent: its own contexts from its default; and back, from Copilot's defaults.
        ui.Post(() => launch.Agent = Pick(launch.Agents, "claude"));
        Assert.Equal("", launch.Context!.Value);
        ui.Post(() => launch.Agent = Pick(launch.Agents, "copilot"));
        Assert.Equal("", launch.Context!.Value);
        Assert.DoesNotContain("Profile", launch.MoreSummary, StringComparison.Ordinal);

        ui.Post(() => { launch.Context = Pick(launch.Contexts, "200k"); launch.Launch(); });

        await Wait.UntilAsync(() => launch.State == "started", "started");
        var sent = Assert.Single(Sent());
        Assert.Equal(("copilot", "200k"), (sent.GetProperty("agent").GetString(), sent.GetProperty("context").GetString()));
        Assert.False(sent.TryGetProperty("profile", out var p) && p.ValueKind != JsonValueKind.Null, $"sent a profile: {sent}");
    }

    [Fact]
    public async Task The_status_is_announced_only_when_it_changes()
    {
        ui.Post(launch.Launch);
        await Wait.UntilAsync(() => launch.State == "started", "started");
        var raised = 0;
        launch.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(LaunchViewModel.StatusText)) { Interlocked.Increment(ref raised); } };

        // Choices read again, and the machine's status updated: nothing new to say. Once the
        // connection holds the status sent and no reload is on its way, all it led to is done.
        await launch.RefreshAsync();
        var before = TestUi.Read(() => connection.Status);
        await host.SendAsync(HostOps.StatusEvent, FakeHost.StatusOf());
        await Wait.UntilAsync(() => !ReferenceEquals(connection.Status, before) && launch.CanReload, "the status taken in");

        Assert.Equal(0, Volatile.Read(ref raised));
    }

    [Fact]
    public async Task This_machine_with_no_approved_folder_offers_Approve_a_folder_which_only_asks_for_Settings()
    {
        var asked = 0;
        launch.ApproveFolderRequested += () => asked++;
        launch.ApproveFolder();
        Assert.Equal(0, asked);

        options = options with { Workspaces = [], Resumable = [] };
        await launch.RefreshAsync();

        Assert.Equal("No approved folders on Test PC.", launch.Note);
        Assert.True(launch.NoteWarns && launch.ShowApproveFolder);
        ui.Post(launch.Launch);
        Assert.Equal("Not launched: no approved folder on Test PC; use Approve a folder.", launch.Problem);
        Assert.Empty(Sent());
        launch.ApproveFolder();
        Assert.Equal(1, asked);
        Assert.Empty(Sent());
    }

    [Fact]
    public async Task A_non_Windows_machine_keeps_its_local_workspace_approval_route()
    {
        await connection.DisposeAsync();
        host.On(Ops.Hello, _ => new HelloResult(1, new MachineInfo("host-id", "Test PC", "linux", "0.1.0"), [.. host.Capabilities]));
        connection = host.Connect(ui);
        await Wait.UntilAsync(() => connection.State == LinkState.Connected, "reconnected");
        main = new MainViewModel(connection, new CardContext { Deliveries = new Deliveries(connection, ui), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection }, new UsageViewModel());
        launch = new LaunchViewModel(main, ui);
        options = options with { Workspaces = [], Resumable = [] };
        launch.Opened();
        await launch.RefreshAsync();
        Assert.Equal("No approved folders on Test PC. At Test PC, run: agent-bridge-host workspace add <folder>.", launch.Note);
        Assert.False(launch.ShowApproveFolder);
    }

    [Fact]
    public async Task What_the_machine_says_is_busy_is_shown_before_any_press()
    {
        options = options with { Busy = Waiting };
        await launch.RefreshAsync();

        Assert.Equal($"Test PC is busy: {Waiting}", launch.Busy);
    }

    const string Waiting = "Claude in bridge is asking whether to trust its folder. New launches wait until it's answered.";

    static TrustQuestion Asking(DateTimeOffset at) => new()
    {
        Id = "q-1", Agent = "claude", Kind = AgentKind.Claude, Label = "Claude", Workspace = "bridge", Folder = @"C:\src\bridge", AskedAt = at, Answerable = false,
    };

    static LaunchResult AskingResult(TrustQuestion question) =>
        new(LaunchOutcome.Unconfirmed, "Claude started, and is asking whether to trust bridge. Only a person at the machine can answer that; the session appears here once they do")
        { Session = "new-1", Trust = question, Launched = new LaunchedWith { Agent = "claude", Permissions = "ask" } };

    // #122: the busy stood until the page was left, inviting a second press.
    [Fact]
    public async Task What_the_machine_says_is_busy_is_listed_again_once_its_two_minutes_have_passed()
    {
        options = options with { Busy = Waiting, Trust = [Asking(clock.GetUtcNow() - TimeSpan.FromSeconds(30))] };
        await launch.RefreshAsync();
        Assert.Equal($"Test PC is busy: {Waiting}", launch.Busy);
        options = options with { Busy = null, Trust = null };
        var asked = Volatile.Read(ref optionsAsked);

        // Asked 30 s ago, so busy for 90 s more: not listed again before then.
        clock.Advance(TimeSpan.FromSeconds(89));
        Assert.True(launch.CanReload);
        clock.Advance(TimeSpan.FromSeconds(2));

        await Wait.UntilAsync(() => launch.Busy == "", "the busy to go once its two minutes are up");
        Assert.Equal(asked + 1, Volatile.Read(ref optionsAsked));
    }

    [Fact]
    public async Task What_the_machine_says_is_busy_is_listed_again_when_a_session_registers()
    {
        options = options with { Busy = "Claude in bridge is asking whether to allow Bypass Permissions. New launches wait until it's answered." };
        await launch.RefreshAsync();
        Assert.NotEqual("", launch.Busy);
        options = options with { Busy = null };

        await host.SendAsync(Events.SessionUpsert, Make.Session("new-1", updated: Make.T0.AddMinutes(10)));

        await Wait.UntilAsync(() => launch.Busy == "", "the busy to go once a session registers");
    }

    // The #39 rehearsal's Claude: not confirmed while it asked about its folder, and registered
    // once a person answered at the machine.
    [Fact]
    public async Task A_launch_not_confirmed_while_its_agent_asks_about_the_folder_is_started_once_its_session_registers()
    {
        var opened = new List<string>();
        main.OpenRequested += c => opened.Add(c.Id);
        var question = Asking(clock.GetUtcNow());
        outcome = _ => AskingResult(question);
        options = options with { Busy = Waiting, Trust = [question], AgentLaunch = true };
        await launch.RefreshAsync();
        ui.Post(() => { launch.Prompt = Long; launch.Launch(); });
        await Wait.UntilAsync(() => launch.State == "unconfirmed" && launch.Busy != "", "not confirmed, with the machine busy");
        Assert.StartsWith("Not confirmed whether the session started", launch.StatusText);
        Assert.Equal(Long, launch.Prompt);
        ui.Post(() => launch.MayStartAgents = true);

        options = options with { Busy = null, Trust = null };
        await host.SendAsync(Events.SessionUpsert, Make.Session("new-1", updated: Make.T0.AddMinutes(10)) with { Agent = AgentKind.Claude });

        await Wait.UntilAsync(() => launch.State == "started", "started");
        Assert.Equal("Session started.", launch.StatusText);
        Assert.Equal(Tone.Ok, launch.StatusTone);
        Assert.Equal("", launch.Prompt);
        await Wait.UntilAsync(() => opened.Contains("new-1") && launch.Busy == "", "its card to open, and the busy to go");
        Assert.True(TestUi.Read(() => main.Selected is { Id: "new-1", WantsFocus: true }));
        Assert.Single(Sent());
        Assert.True(launch.MayStartAgents);
        ui.Post(() => { launch.Prompt = "next"; launch.Launch(); });
        await Wait.UntilAsync(() => Sent().Length == 2, "the next launch");
        Assert.Equal(AgentProtocol.ScopeReadReplyLaunch, Sent()[1].GetProperty("agentScope").GetString());
    }

    // Engineering's review of #891: a start seen minutes later, with the page left, says so on
    // the page but does not take the person away from what they are doing now.
    [Fact]
    public async Task A_launch_that_starts_late_while_the_page_is_not_shown_says_so_without_opening_its_card()
    {
        var opened = new List<string>();
        main.OpenRequested += c => opened.Add(c.Id);
        var question = Asking(clock.GetUtcNow());
        outcome = _ => AskingResult(question);
        options = options with { Busy = Waiting, Trust = [question] };
        ui.Post(() => { launch.Prompt = Long; launch.FleetName = "SG Late"; launch.Launch(); });
        await Wait.UntilAsync(() => launch.State == "unconfirmed", "not confirmed");
        ui.Post(launch.Closed);

        await host.SendAsync(Events.SessionUpsert, Make.Session("new-1", updated: Make.T0.AddMinutes(10)) with { Agent = AgentKind.Claude });

        await Wait.UntilAsync(() => launch.State == "started", "started");
        Assert.Equal("", launch.Prompt);
        Assert.Equal("Copilot bridge", launch.FleetName);
        // A card asked to open before it arrived opens as it arrives: once it is here, it would have.
        await Wait.UntilAsync(() => main.AllCards.Any(c => c.Id == "new-1"), "its card");
        Assert.Empty(opened);
    }

    // Followed no longer than the machine follows it: a session that appears after that is not
    // shown as this launch's start.
    [Fact]
    public async Task A_launch_not_confirmed_is_not_taken_as_started_by_a_session_that_appears_after_the_machine_stopped_following_it()
    {
        var opened = new List<string>();
        main.OpenRequested += c => opened.Add(c.Id);
        var question = Asking(clock.GetUtcNow());
        outcome = _ => AskingResult(question);
        ui.Post(() => { launch.Prompt = Long; launch.Launch(); });
        await Wait.UntilAsync(() => launch.State == "unconfirmed", "not confirmed");

        clock.Advance(TimeSpan.FromMinutes(31));
        await host.SendAsync(Events.SessionUpsert, Make.Session("new-1", updated: Make.T0.AddMinutes(31)) with { Agent = AgentKind.Claude });
        await Wait.UntilAsync(() => connection.Sessions.Get("new-1") is not null, "its session listed");

        Assert.Equal("unconfirmed", launch.State);
        Assert.Equal(Long, launch.Prompt);
        Assert.Empty(opened);
    }

    // A busy still there once the newest question's two minutes are up here is not that question's
    // (a Bypass Permissions busy beside an older folder question): listed again once soon, then
    // after two minutes, not every few seconds.
    [Fact]
    public async Task A_busy_that_outlasts_its_listed_question_is_not_listed_again_every_few_seconds()
    {
        options = options with { Busy = Waiting, Trust = [Asking(clock.GetUtcNow() - TimeSpan.FromMinutes(3))] };
        await launch.RefreshAsync();
        var asked = Volatile.Read(ref optionsAsked);

        clock.Advance(TimeSpan.FromSeconds(6));
        await Wait.UntilAsync(() => Volatile.Read(ref optionsAsked) == asked + 1 && launch.CanReload, "listed again once soon");
        clock.Advance(TimeSpan.FromSeconds(60));
        // The fake clock runs a timer that is due inside Advance, and a listing it started was
        // written then: once the host has everything sent before this, none was.
        await connection.CallAsync(FakeHost.Barrier);
        Assert.Equal(asked + 1, Volatile.Read(ref optionsAsked));

        clock.Advance(TimeSpan.FromSeconds(62));
        await Wait.UntilAsync(() => Volatile.Read(ref optionsAsked) == asked + 2, "listed again after two minutes");
    }

    // A Copilot registers before its window is ready: neither its session appearing nor its
    // question leaving the listing (a window that could not be read, or no longer followed) says
    // it got past the question.
    [Fact]
    public async Task A_copilot_that_registers_while_asking_about_its_folder_is_not_taken_as_started()
    {
        var question = Asking(clock.GetUtcNow()) with { Agent = "copilot", Kind = AgentKind.Copilot, Label = "Copilot" };
        outcome = _ => AskingResult(question);
        options = options with { Busy = Waiting, Trust = [question] };
        ui.Post(() => { launch.Prompt = Long; launch.Launch(); });
        await Wait.UntilAsync(() => launch.State == "unconfirmed" && launch.Busy != "", "not confirmed, with the machine busy");
        options = options with { Busy = null, Trust = null };
        var asked = Volatile.Read(ref optionsAsked);

        await host.SendAsync(Events.SessionUpsert, Make.Session("new-1", updated: Make.T0.AddMinutes(10)));
        await Wait.UntilAsync(() => Volatile.Read(ref optionsAsked) > asked && launch.CanReload && launch.Busy == "", "the machine listed again");

        Assert.Equal("unconfirmed", launch.State);
        Assert.Equal(Long, launch.Prompt);
    }

    // A clock here ahead of the machine's: its two minutes are already up, so it is listed again
    // soon rather than after two more.
    [Fact]
    public async Task What_the_machine_still_says_is_busy_after_its_two_minutes_here_is_listed_again_soon()
    {
        options = options with { Busy = Waiting, Trust = [Asking(clock.GetUtcNow() - TimeSpan.FromMinutes(3))] };
        await launch.RefreshAsync();
        Assert.NotEqual("", launch.Busy);
        options = options with { Busy = null, Trust = null };

        clock.Advance(TimeSpan.FromSeconds(6));

        await Wait.UntilAsync(() => launch.Busy == "", "the busy to go");
    }

    // A Copilot whose session had not appeared in time registers before its window is ready:
    // its appearing later says nothing about a question in that window.
    [Fact]
    public async Task A_copilot_not_confirmed_without_a_question_stays_not_confirmed_when_its_session_appears()
    {
        outcome = _ => new LaunchResult(LaunchOutcome.Unconfirmed, "Copilot started in bridge (pid 42), but its session had not appeared after 60 s; it may still be starting, so check its window") { Session = "new-1" };
        ui.Post(() => { launch.Prompt = Long; launch.Launch(); });
        await Wait.UntilAsync(() => launch.State == "unconfirmed", "not confirmed");

        await host.SendAsync(Events.SessionUpsert, Make.Session("new-1", updated: Make.T0.AddMinutes(1)));
        await Wait.UntilAsync(() => connection.Sessions.Get("new-1") is not null, "its session listed");
        await host.SendAsync(Events.SessionUpsert, Make.Session("new-1", updated: Make.T0.AddMinutes(2)));
        await Wait.UntilAsync(() => connection.Sessions.Get("new-1")?.UpdatedAt == Make.T0.AddMinutes(2), "it updated");

        Assert.Equal("unconfirmed", launch.State);
        Assert.Equal(Long, launch.Prompt);
    }

    // Copilot registers before its window is ready: that it is listed says nothing about a
    // question in that window, however often it updates.
    [Fact]
    public async Task A_launch_not_confirmed_whose_session_was_already_listed_stays_not_confirmed()
    {
        await host.SendAsync(Events.SessionUpsert, Make.Session("new-1", updated: Make.T0));
        await Wait.UntilAsync(() => connection.Sessions.Get("new-1") is not null, "the session listed");
        outcome = _ => new LaunchResult(LaunchOutcome.Unconfirmed, "Copilot started in bridge, but its window was not seen ready, so whether it is waiting on a question there is not known; check its window") { Session = "new-1" };
        ui.Post(() => { launch.Prompt = Long; launch.Launch(); });
        await Wait.UntilAsync(() => launch.State == "unconfirmed", "not confirmed");

        await host.SendAsync(Events.SessionUpsert, Make.Session("new-1", updated: Make.T0.AddMinutes(1)));
        await host.SendAsync(Events.SessionUpsert, Make.Session("other", updated: Make.T0.AddMinutes(1)));
        await Wait.UntilAsync(() => connection.Sessions.Get("other") is not null, "a later session");

        Assert.Equal("unconfirmed", launch.State);
        Assert.Equal(Long, launch.Prompt);
    }

    [Fact]
    public async Task A_machine_that_cannot_launch_stays_named_and_says_why()
    {
        Assert.True(launch.Available);
        host.Capabilities.Remove(LaunchProtocol.Capability);
        await host.StopAsync();
        host.Start();

        await Wait.UntilAsync(() => launch.Machines is [{ Why: "Can't take launches" }], "the reason");
        // Launch stays reachable to say why (#7942).
        Assert.True(launch.Available);
        Assert.True(launch.ShowMachines);
        Assert.False(launch.CanLaunch);
    }

    [Fact]
    public async Task Approve_a_folder_is_not_offered_once_the_machine_cannot_launch()
    {
        var asked = 0;
        launch.ApproveFolderRequested += () => asked++;
        options = options with { Workspaces = [], Resumable = [] };
        await launch.RefreshAsync();
        Assert.True(launch.ShowApproveFolder);

        host.Capabilities.Remove(LaunchProtocol.Capability);
        await host.StopAsync();
        host.Start();
        await Wait.UntilAsync(() => launch.Machines is [{ Why: "Can't take launches" }], "the reason");

        Assert.False(launch.ShowApproveFolder);
        launch.ApproveFolder();
        Assert.Equal(0, asked);
    }
}

// Launching on another machine of the account: its own choices, and the launch goes to it.
[Trait("Category", "Network")]
public sealed class RemoteLaunchTests : IAsyncLifetime
{
    readonly FakeHost localHost = new();
    readonly FakeHost remoteHost = new();
    // A third machine, which launches nothing here but hands its sessions on (#7708).
    readonly FakeHost laptopHost = new();
    readonly LockedDispatcher ui = new();
    // The other machine's deliveries' notices, which a test can hold as a busy UI thread would.
    readonly HoldingDispatcher remoteUi = new();
    readonly FleetTests.FakeFleetLink link = new();
    // The fleet's clock: a machine that left goes once it has been gone Fleet.OfflineKeep (#269).
    readonly FakeTimeProvider clock = new(Make.T0);
    HostConnection local = null!;
    MainViewModel main = null!;
    Fleet fleet = null!;

    public async Task InitializeAsync()
    {
        foreach (var (h, label) in new[] { (localHost, "here"), (remoteHost, "there") })
        {
            h.Capabilities.Add(LaunchProtocol.Capability);
            // Both announce their changes (B2), so a held answer stays fresh across a switch.
            h.Capabilities.Add(LaunchProtocol.Notice);
            h.On(LaunchProtocol.Options, _ => new LaunchOptions
            {
                Agents = [new LaunchAgent { Id = "claude", Label = "Claude", Kind = AgentKind.Claude }],
                Workspaces = [new LaunchWorkspace { Label = label, Path = $"/{label}" }, new LaunchWorkspace { Label = $"{label}-2", Path = $"/{label}-2" }],
                Defaults = new LaunchDefaults { Agent = "claude", Workspace = label, Permissions = LaunchProtocol.Ask },
                // launch.options.notice requires a versioned answer (v1-launch.md); these hosts never change, so 1.
                Version = 1,
            });
            h.On(LaunchProtocol.Launch, _ => new LaunchResult(LaunchOutcome.Started) { Session = $"{label}-new" });
        }
        remoteHost.On(Ops.Hello, _ => new HelloResult(1, new MachineInfo("remote-id", "Build server", "linux", "0.1.0"),
            [Capabilities.SessionsRead, Capabilities.SessionsAnswer, UsageProtocol.Capability, LaunchProtocol.Capability, LaunchProtocol.Notice, TransferProtocol.Capability]));
        laptopHost.On(Ops.Hello, _ => new HelloResult(1, new MachineInfo(LaptopId, "Laptop", "windows", "0.1.0"), [Capabilities.SessionsRead, TransferProtocol.ServeCapability]));
        laptopHost.On(LaunchProtocol.Options, _ => LaptopOptions());
        localHost.Start();
        remoteHost.Start();
        laptopHost.Start();
        link.Endpoints["remote-id"] = remoteHost.Endpoint;
        link.Endpoints[LaptopId] = laptopHost.Endpoint;
        link.Endpoints["host-id"] = localHost.Endpoint;
        link.Always.Add(("host-id", "Test PC"));
        local = localHost.Connect(ui);
        await Wait.UntilAsync(() => local.State == LinkState.Connected, "this machine's host");
        main = new MainViewModel(Build(Machine.LocalKey, local), new UsageViewModel()) { Time = clock };
        fleet = new Fleet(link, main, ui, h => Build(h.Id, new HostConnection(ct => link.OpenAsync(h.Id, ct), ui) { RetryDelay = TimeSpan.FromMilliseconds(100) }, remoteUi), clock);
        link.Set(FleetState.Connected, ("remote-id", "Build server"));
    }

    Machine Build(string key, HostConnection c, IUiDispatcher? deliveries = null) =>
        new(key, c, new CardContext { Deliveries = new Deliveries(c, deliveries ?? ui), Folds = new FoldStore(null), Capabilities = () => c.Capabilities, Host = c });

    public async Task DisposeAsync()
    {
        await fleet.DisposeAsync();
        await local.DisposeAsync();
        await localHost.DisposeAsync();
        await remoteHost.DisposeAsync();
        await laptopHost.DisposeAsync();
    }

    [Fact]
    public async Task Another_machine_offers_its_own_choices_and_a_launch_there_goes_to_its_host_only()
    {
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        Assert.Equal(["Test PC (this machine)", "Build server"], launch.Machines.Select(m => m.Label));
        Assert.Equal("here", launch.Workspace!.Value);

        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Workspace?.Value == "there", "the other machine's choices");
        Assert.Equal("Start a session on Build server", launch.Title);
        ui.Post(launch.Launch);

        await Wait.UntilAsync(() => launch.State == "started", "started");
        Assert.Equal("there", Assert.Single(remoteHost.Sent(LaunchProtocol.Launch)).GetProperty("workspace").GetString());
        Assert.Empty(localHost.Sent(LaunchProtocol.Launch));
    }

    // #7710 (L6) done-when 4: switching back to a machine draws its held choices at once and, while they are fresh, does not ask it again.
    [Fact]
    public async Task Switching_back_to_a_machine_draws_its_held_choices_without_asking_it_again()
    {
        // The page's own posts, held during the switch so its refresh cannot draw the held choice for it.
        var pageUi = new HoldingDispatcher();
        var launch = LaunchPage.Open(main, pageUi);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm && launch.Workspace?.Value == "here" && launch.CanReload, "both machines");
        // Counted before the first switch away, so the first switch back cannot hide an extra request.
        var asked = localHost.Sent(LaunchProtocol.Options).Count;
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Workspace?.Value == "there" && launch.CanReload, "the other machine's choices");
        Assert.Single(remoteHost.Sent(LaunchProtocol.Options));
        await SwitchHeldAsync(0, "here", "here,here-2", "this machine's choices");
        Assert.Equal(asked, localHost.Sent(LaunchProtocol.Options).Count);
        await SwitchHeldAsync(1, "there", "there,there-2", "back on the other machine");
        Assert.Single(remoteHost.Sent(LaunchProtocol.Options));
        ui.Post(() => launch.SelectedMachine = launch.Machines[0]);
        await Wait.UntilAsync(() => launch.Workspace?.Value == "here" && launch.CanReload, "back on this machine");
        Assert.Equal(asked, localHost.Sent(LaunchProtocol.Options).Count);

        // Every draw during a switch back shows the held choice: no empty or stale frame. The UI draws only
        // once the setter returns, so the frame after it and every change after that are the draws.
        async Task SwitchHeldAsync(int to, string workspace, string workspaces, string what)
        {
            var draws = new List<(bool Form, bool Picker, string? Workspace, string Workspaces)>();
            var drawing = false;
            void Draw(object? s, System.ComponentModel.PropertyChangedEventArgs e)
            {
                if (drawing) draws.Add((launch.ShowForm, launch.ShowWorkspace, launch.Workspace?.Value, string.Join(",", launch.Workspaces.Select(w => w.Value))));
            }
            var switched = new TaskCompletionSource();
            pageUi.Hold();
            ui.Post(() =>
            {
                launch.PropertyChanged += Draw;
                launch.SelectedMachine = launch.Machines[to];
                drawing = true;
                Draw(null, new(null));
                switched.SetResult();
            });
            await switched.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // The refresh is held, so this frame is the switch's own draw.
            Assert.Equal((true, true, workspace, workspaces), Assert.Single(draws));
            pageUi.Release();
            await Wait.UntilAsync(() => launch.CanReload, what);
            ui.Post(() => launch.PropertyChanged -= Draw);
            Assert.All(draws, d => Assert.Equal((true, true, workspace, workspaces), d));
        }
    }
    [Fact]
    public async Task The_machines_are_this_one_first_then_those_that_can_launch_then_the_rest_by_name_each_saying_why()
    {
        var launch = LaunchPage.Open(main, ui);
        link.Set(FleetState.Connected, ("remote-id", "Build server"), ("able-id", "able"));
        ui.Post(() => main.SetOffline([new("zeta-id", "Zeta", "host", Make.T0.AddHours(-3)), new("alpha-id", "alpha box", "host", Make.T0.AddMinutes(-5))],
            (_, _) => Task.FromResult<string?>(null), clock));

        await Wait.UntilAsync(() => launch.Machines.Count == 5 && launch.Machines.Count(m => m.Why is null) == 2, "every machine");
        Assert.Equal(["Test PC (this machine)", "Build server", "able", "alpha box", "Zeta"], launch.Machines.Select(m => m.Label));
        Assert.Equal([null, null, "Connecting", $"Offline · last seen {Words.Ago(Make.T0.AddMinutes(-5), Make.T0)}", $"Offline · last seen {Words.Ago(Make.T0.AddHours(-3), Make.T0)}"],
            launch.Machines.Select(m => m.Why));

        // Listed is not choosable: picking one that cannot launch changes nothing.
        var picked = new TaskCompletionSource();
        ui.Post(() => { launch.SelectedMachine = launch.Machines[2]; launch.SelectedMachine = launch.Machines[4]; picked.SetResult(); });
        await picked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(Machine.LocalKey, launch.SelectedMachine?.Value);
        Assert.True(launch.ShowForm);
    }

    [Fact]
    public async Task Switching_machines_clears_the_incomplete_resume_notice_before_the_new_choices_arrive()
    {
        localHost.On(LaunchProtocol.Options, _ => new LaunchOptions { Defaults = new() { Permissions = LaunchProtocol.Ask }, ResumableIncomplete = new(1, "deadline") });
        var waiting = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        remoteHost.OnAsync(LaunchProtocol.Options, async _ =>
        {
            waiting.TrySetResult();
            await FakeHost.Until(release.Task);
            return new LaunchOptions { Defaults = new() { Permissions = LaunchProtocol.Ask } };
        });
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        Assert.True(launch.ShowResumeIncomplete);

        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(launch.ShowResumeIncomplete);
        Assert.False(launch.ShowForm);
        release.SetResult();

        await Wait.UntilAsync(() => launch.ShowForm, "the other machine's choices");
        Assert.False(launch.ShowResumeIncomplete);
    }

    // #7952: switching away and back keeps a pick's checking and its note, so a later answer that drops it still says so.
    [Fact]
    public async Task A_pick_kept_across_a_machine_switch_still_falls_back_with_its_note()
    {
        var two = true;
        localHost.On(LaunchProtocol.Options, _ => new LaunchOptions
        {
            Agents = [new LaunchAgent { Id = "claude", Label = "Claude", Kind = AgentKind.Claude }],
            Workspaces = two ? [new LaunchWorkspace { Label = "here", Path = "/here" }, new LaunchWorkspace { Label = "here-2", Path = "/here-2" }] : [new LaunchWorkspace { Label = "here", Path = "/here" }],
            Defaults = new LaunchDefaults { Agent = "claude", Workspace = "here", Permissions = LaunchProtocol.Ask },
        });
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        async Task AwayAndBack()
        {
            ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
            await Wait.UntilAsync(() => launch.Workspace?.Value == "there", "the other machine's choices");
            ui.Post(() => launch.SelectedMachine = launch.Machines[0]);
            await Wait.UntilAsync(() => launch.Workspace?.Value is "here" or "here-2", "this machine's choices");
        }
        ui.Post(() => launch.Workspace = launch.Workspaces.Single(w => w.Value == "here-2"));
        await AwayAndBack();
        Assert.Equal("here-2", launch.Workspace!.Value);

        two = false;
        await launch.RefreshAsync();
        Assert.StartsWith("here-2 is no longer offered on ", launch.WorkspaceNote);
        await AwayAndBack();
        Assert.StartsWith("here-2 is no longer offered on ", launch.WorkspaceNote);
    }

    [Fact]
    public async Task A_launch_still_opens_its_session_after_switching_to_another_machine()
    {
        var gate = new TaskCompletionSource();
        remoteHost.OnAsync(LaunchProtocol.Launch, async _ => { await FakeHost.Until(gate.Task); return new LaunchResult(LaunchOutcome.Started) { Session = "there-new" }; });
        var opened = new List<string>();
        main.OpenRequested += c => opened.Add(c.Id);
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Workspace?.Value == "there", "the other machine's choices");
        ui.Post(() => { launch.Prompt = "Go."; launch.Launch(); });
        await Wait.UntilAsync(() => remoteHost.Sent(LaunchProtocol.Launch).Count == 1, "the launch to go");

        ui.Post(() => launch.SelectedMachine = launch.Machines[0]);
        await Wait.UntilAsync(() => launch.Workspace?.Value == "here", "this machine's choices");
        gate.SetResult();
        await remoteHost.SendAsync(Events.SessionUpsert, Make.Session("there-new", updated: Make.T0.AddMinutes(10)));

        await Wait.UntilAsync(() => opened.Contains("there-new"), "the other machine's new session to open");
        Assert.Equal("", launch.Prompt);
        // What became of it is shown whichever machine is picked now.
        Assert.Equal("Session started.", launch.StatusText);
    }

    // #1008: a machine that takes this app's yes to Claude's Bypass Permissions warning has it asked here, with Claude and Allow all
    // only: No sends nothing, and Yes goes with the launch signed for that launch's own request.
    async Task<LaunchViewModel> BypassForm()
    {
        remoteHost.On(LaunchProtocol.Options, _ => new LaunchOptions
        {
            Agents = [new LaunchAgent { Id = "claude", Label = "Claude", Kind = AgentKind.Claude }, new LaunchAgent { Id = "copilot", Label = "Copilot", Kind = AgentKind.Copilot }],
            Workspaces = [new LaunchWorkspace { Label = "there", Path = "/there" }],
            Defaults = new LaunchDefaults { Agent = "claude", Workspace = "there", Permissions = LaunchProtocol.AllowAll },
            Resumable = [new ResumableSession { Id = "old-c", Agent = AgentKind.Claude, Launcher = "claude", Title = "Carry on", Workspace = "there" }],
            Bypass = true,
        });
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        Assert.False(TestUi.Read(() => launch.AsksBypass));
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Workspace?.Value == "there" && launch.AsksBypass, "the other machine's choices");
        return launch;
    }

    [Fact]
    public async Task Claude_with_Allow_all_asks_its_bypass_warning_first_and_only_a_yes_goes_signed_for_the_launchs_request()
    {
        var launch = await BypassForm();
        ui.Post(() => launch.Agent = launch.Agents.Single(a => a.Value == "copilot"));
        await Wait.UntilAsync(() => !launch.AsksBypass, "not asked for another agent");
        ui.Post(() => { launch.Agent = launch.Agents.Single(a => a.Value == "claude"); launch.Permissions = launch.PermissionChoices.Single(c => c.Value == LaunchProtocol.Ask); });
        await Wait.UntilAsync(() => !launch.AsksBypass, "not asked without Allow all");
        ui.Post(() => launch.Permissions = launch.PermissionChoices.Single(c => c.Value == LaunchProtocol.AllowAll));
        await Wait.UntilAsync(() => launch.AsksBypass, "asked again");

        var asked = new List<string>();
        ui.Post(() => _ = launch.LaunchAsync(intro => { asked.Add(intro); return Task.FromResult(false); }));
        await Wait.UntilAsync(() => launch.Problem == "Not launched: Claude's Bypass Permissions warning was not accepted.", "No refused it");
        Assert.Equal("Claude on Build server starts with Allow all, and shows this warning first. Your answer here is its answer there:", Assert.Single(asked));
        Assert.Empty(remoteHost.Sent(LaunchProtocol.Launch));
        Assert.Empty(link.Bypassed);

        // A yes to a launch since changed is not a yes to the new one.
        ui.Post(() => _ = launch.LaunchAsync(_ => { launch.Prompt = "changed"; return Task.FromResult(true); }));
        await Wait.UntilAsync(() => launch.Problem == "Not launched: the launch changed while Claude's warning was open; press Launch again.", "refused");
        Assert.Empty(remoteHost.Sent(LaunchProtocol.Launch));

        ui.Post(() => _ = launch.LaunchAsync(_ => Task.FromResult(true)));
        await Wait.UntilAsync(() => launch.State == "started", "started");
        var sent = Assert.Single(remoteHost.Sent(LaunchProtocol.Launch));
        var request = sent.GetProperty("request").GetString()!;
        Assert.Equal(("remote-id", request), Assert.Single(link.Bypassed, b => b.Request != Guid.Empty.ToString()));
        Assert.Equal($"bypass:{request}", sent.GetProperty("bypass").GetProperty("body").GetString());
    }

    // #9099: Try again sends the same request, and with it the yes first signed for it, not a second one.
    [Fact]
    public async Task Trying_a_launch_again_sends_the_yes_signed_for_its_request_once()
    {
        var calls = 0;
        remoteHost.On(LaunchProtocol.Launch, _ => Interlocked.Increment(ref calls) == 1
            ? throw new InvalidOperationException("the launcher could not be found")
            : new LaunchResult(LaunchOutcome.Started) { Session = "there-new" });
        var launch = await BypassForm();
        ui.Post(() => _ = launch.LaunchAsync(_ => Task.FromResult(true)));
        await Wait.UntilAsync(() => launch.ShowResend, "the failure");
        ui.Post(launch.Resend);
        await Wait.UntilAsync(() => launch.State == "started", "started");

        var sent = remoteHost.Sent(LaunchProtocol.Launch);
        Assert.Equal(2, sent.Count);
        var request = sent[0].GetProperty("request").GetString()!;
        Assert.Equal(request, sent[1].GetProperty("request").GetString());
        Assert.Equal(sent[0].GetProperty("bypass").GetRawText(), sent[1].GetProperty("bypass").GetRawText());
        Assert.Single(link.Bypassed, b => b.Request == request);
    }

    // #9103 review: Try again after a failed outcome is a new request, which gets a yes signed for it, never the last request's.
    [Fact]
    public async Task Trying_again_after_a_failed_launch_signs_a_new_yes_for_the_new_request()
    {
        var calls = 0;
        remoteHost.On(LaunchProtocol.Launch, _ => Interlocked.Increment(ref calls) == 1
            ? new LaunchResult(LaunchOutcome.Failed) { Reason = "the agent did not start" }
            : new LaunchResult(LaunchOutcome.Started) { Session = "there-new" });
        var launch = await BypassForm();
        ui.Post(() => _ = launch.LaunchAsync(_ => Task.FromResult(true)));
        await Wait.UntilAsync(() => launch.ShowResend, "the failure");
        ui.Post(launch.Resend);
        await Wait.UntilAsync(() => launch.State == "started", "started");

        var sent = remoteHost.Sent(LaunchProtocol.Launch);
        Assert.Equal(2, sent.Count);
        var (first, second) = (sent[0].GetProperty("request").GetString()!, sent[1].GetProperty("request").GetString()!);
        Assert.NotEqual(first, second);
        Assert.Equal($"bypass:{second}", sent[1].GetProperty("bypass").GetProperty("body").GetString());
        Assert.Single(link.Bypassed, b => b.Request == first);
        Assert.Single(link.Bypassed, b => b.Request == second);
    }

    // v1-launch.md: the warning is asked before a new Claude launch only, as the PWA's asksBypass; a resumed session is not asked.
    [Fact]
    public async Task A_resumed_Claude_session_is_not_asked_the_bypass_warning()
    {
        var launch = await BypassForm();
        ui.Post(() => launch.Resume = launch.Resumes.Single(c => c.Value == "old-c"));
        await Wait.UntilAsync(() => launch.Settings().Resume == "old-c", "resume picked");
        Assert.False(TestUi.Read(() => launch.AsksBypass));
        ui.Post(() => launch.Resume = launch.Resumes.Single(c => c.Value == ""));
        await Wait.UntilAsync(() => launch.AsksBypass, "a new launch is asked again");
    }

    [Fact]
    public async Task A_yes_that_cannot_be_signed_launches_nothing()
    {
        link.SignsBypass = false;
        var launch = await BypassForm();
        ui.Post(() => _ = launch.LaunchAsync(_ => Task.FromResult(true)));
        await Wait.UntilAsync(() => launch.Problem?.StartsWith("Not launched: couldn't sign the yes to Claude's warning for Build server", StringComparison.Ordinal) == true, "refused");
        Assert.Empty(remoteHost.Sent(LaunchProtocol.Launch));
    }

    [Fact]
    public async Task A_launch_that_failed_just_before_its_machine_left_says_so_and_another_can_go()
    {
        remoteHost.On(LaunchProtocol.Launch, _ => throw new InvalidOperationException("the launcher could not be found"));
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Workspace?.Value == "there", "the other machine's choices");
        // Its notices wait in the queue: the failure is in before the page hears of it.
        remoteUi.Hold();
        var remote = main.MachineOf("remote-id")!;
        ui.Post(launch.Launch);
        await Wait.UntilAsync(() => remote.Deliveries.Get("launch")?.State == DeliveryState.Failed, "the failure");

        link.Set(FleetState.Connected);
        clock.Advance(Fleet.OfflineKeep);

        await Wait.UntilAsync(() => launch.State == "failed", "the failure shown");
        Assert.StartsWith("Build server returned an error: ", launch.StatusText);
        Assert.Contains("The launch may have started", launch.StatusText);
        // A host error asks the person to check the machine: said assertively, though its tone stays a warning.
        Assert.Equal(Tone.Warn, launch.StatusTone);
        Assert.True(launch.StatusUrgent);
        await Wait.UntilAsync(() => launch.CanLaunch, "another launch to be possible");
        remoteUi.Release();
    }

    [Fact]
    public async Task A_machine_that_drops_out_for_a_moment_comes_back_with_what_was_picked_on_it()
    {
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Workspace?.Value == "there", "the other machine's choices");
        ui.Post(() => { launch.Workspace = launch.Workspaces.Single(w => w.Value == "there-2"); launch.Permissions = launch.PermissionChoices.Single(c => c.Value == LaunchProtocol.Ask); });

        link.Set(FleetState.Connected);
        await Wait.UntilAsync(() => launch.Machines[1].Why?.StartsWith("Offline · last seen") == true, "the machine to leave");
        // Still listed and still picked, with its reason: nothing can be sent to it (ui.md 6.15 rule 2).
        Assert.Equal(("remote-id", false), (launch.SelectedMachine!.Value, launch.CanLaunch));
        link.Set(FleetState.Connected, ("remote-id", "Build server"));

        await Wait.UntilAsync(() => launch.SelectedMachine?.Value == "remote-id" && launch.ShowForm, "the machine to come back");
        Assert.Equal(("there-2", LaunchProtocol.Ask), (launch.Workspace!.Value, launch.Permissions!.Value));
    }

    // One machine's remembered choices are never another's (rule 4).
    [Fact]
    public async Task What_is_remembered_on_one_machine_is_not_used_on_another()
    {
        var prefs = new AppPreferences();
        LaunchViewModel Page() => TestUi.Read(() => { var l = new LaunchViewModel(main, ui) { Prefs = () => prefs, SavePrefs = p => prefs = p }; l.Opened(); return l; });
        var launch = Page();
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Workspace?.Value == "there", "the other machine's choices");
        ui.Post(() => { launch.Workspace = launch.Workspaces.Single(w => w.Value == "there-2"); launch.Permissions = launch.PermissionChoices.Single(c => c.Value == LaunchProtocol.Ask); });

        var again = Page();
        await Wait.UntilAsync(() => again.ShowForm && again.Workspace is not null, "this machine's choices");
        Assert.Equal(("here", LaunchProtocol.AllowAll, ""), (again.Workspace!.Value, again.Permissions!.Value, again.WorkspaceNote));
        ui.Post(() => again.SelectedMachine = again.Machines[1]);
        await Wait.UntilAsync(() => again.Workspace?.Value?.StartsWith("there") == true, "the other machine's choices again");
        Assert.Equal(("there-2", LaunchProtocol.Ask), (again.Workspace!.Value, again.Permissions!.Value));
    }

    [Fact]
    public async Task What_was_picked_survives_a_failed_reload_and_the_machine_dropping_out_after_it()
    {
        var fail = false;
        remoteHost.On(LaunchProtocol.Options, _ => fail ? throw new InvalidOperationException("the catalog could not be read") : new LaunchOptions
        {
            Agents = [new LaunchAgent { Id = "claude", Label = "Claude", Kind = AgentKind.Claude }],
            Workspaces = [new LaunchWorkspace { Label = "there", Path = "/there" }, new LaunchWorkspace { Label = "there-2", Path = "/there-2" }],
            Defaults = new LaunchDefaults { Agent = "claude", Workspace = "there", Permissions = LaunchProtocol.Ask },
        });
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Workspace?.Value == "there", "the other machine's choices");
        ui.Post(() => launch.Workspace = launch.Workspaces.Single(w => w.Value == "there-2"));
        fail = true;
        await launch.RefreshAsync();
        Assert.False(launch.ShowForm);
        fail = false;

        link.Set(FleetState.Connected);
        await Wait.UntilAsync(() => launch.Machines[1].Why?.StartsWith("Offline · last seen") == true, "the machine to leave");
        link.Set(FleetState.Connected, ("remote-id", "Build server"));

        await Wait.UntilAsync(() => launch.SelectedMachine?.Value == "remote-id" && launch.ShowForm, "the machine to come back");
        Assert.Equal("there-2", launch.Workspace!.Value);
    }

    const string Brought = "0f3c4d5e-6a7b-4c8d-9e0f-a1b2c3d4e5f6";
    const string LaptopId = "3f9a2c71b0de4a5f8c6d7e8f9a0b1c2d";

    // The laptop online, from now on, as one more machine of the account: it launches nothing, but hands its sessions on.
    void Laptop()
    {
        link.Always.Add((LaptopId, "Laptop"));
        link.Set(link.State, [.. link.Hosts.Select(h => (h.Id, h.Name))]);
    }

    static LaunchOptions LaptopOptions(params ResumableSession[] sessions) => new()
    {
        Resumable = sessions.Length > 0 ? sessions : [new ResumableSession { Id = Brought, Agent = AgentKind.Claude, Launcher = "claude", Title = "Fix the flaky test" }],
        Defaults = new LaunchDefaults { Permissions = LaunchProtocol.Ask },
    };

    // The laptop's catalog held until released: a machine slow to answer.
    TaskCompletionSource Hold()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        laptopHost.OnAsync(LaunchProtocol.Options, async _ => { await FakeHost.Until(hold.Task); return LaptopOptions(); });
        return hold;
    }

    async Task LaptopOnlineAsync()
    {
        Laptop();
        await Wait.UntilAsync(() => main.MachineOf(LaptopId)?.Host.State == LinkState.Connected, "the laptop's link");
    }

    [Fact]
    public async Task Sessions_on_another_machine_come_newest_first_over_the_link_already_kept_to_it_with_no_channel_opened_to_look()
    {
        laptopHost.On(LaunchProtocol.Options, _ => LaptopOptions(
            new ResumableSession { Id = Brought, Agent = AgentKind.Claude, Launcher = "claude", Title = "Older", UpdatedAt = Make.T0 },
            new ResumableSession { Id = "1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d", Agent = AgentKind.Claude, Launcher = "claude", Title = "Newer", UpdatedAt = Make.T0.AddHours(1) }));
        await LaptopOnlineAsync();
        var opened = link.OpenedTo(LaptopId);
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");

        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);

        await Wait.UntilAsync(() => launch.Resumes.Count(r => r.Value.StartsWith('@')) == 2, "the laptop's sessions offered");
        Assert.Equal(["Newer \u00b7 on Laptop", "Older \u00b7 on Laptop"], launch.Resumes.Where(r => r.Value.StartsWith('@')).Select(r => r.Label));
        Assert.Equal(opened, link.OpenedTo(LaptopId));
        Assert.False(launch.ShowSourcesIncomplete);
    }

    [Fact]
    public async Task A_machine_that_does_not_answer_is_named_as_missing_and_a_session_picked_on_it_stays_picked()
    {
        var fail = false;
        laptopHost.On(LaunchProtocol.Options, _ => fail ? throw new InvalidOperationException("the catalog could not be read") : LaptopOptions());
        await LaptopOnlineAsync();
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value == $"@{LaptopId}/{Brought}"), "the laptop's session offered");
        ui.Post(() => launch.Resume = launch.Resumes.Single(r => r.Value == $"@{LaptopId}/{Brought}"));
        fail = true;

        await launch.RefreshAsync();

        await Wait.UntilAsync(() => launch.ShowSourcesIncomplete, "the laptop named as missing");
        Assert.Equal("Sessions on Laptop are not listed: it did not answer. Reload choices to try again.", launch.SourcesIncompleteText);
        Assert.Equal($"@{LaptopId}/{Brought}", launch.Resume!.Value);
    }

    // Copilot review (#8837): a machine whose kept link is still coming up is not named as not answering, and a session picked on
    // it stays picked; it is asked again once its link changes.
    [Fact]
    public async Task A_machine_whose_link_is_still_connecting_is_not_named_and_a_session_picked_on_it_stays_picked()
    {
        await LaptopOnlineAsync();
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value == $"@{LaptopId}/{Brought}"), "the laptop's session offered");
        ui.Post(() => launch.Resume = launch.Resumes.Single(r => r.Value == $"@{LaptopId}/{Brought}"));

        lock (link.Failing) { link.Failing.Add(LaptopId); }
        link.Drop(LaptopId);
        await Wait.UntilAsync(() => main.MachineOf(LaptopId)?.Host.State == LinkState.Connecting, "the laptop's link coming up again");
        await Wait.UntilAsync(() => TestUi.Read(() => launch.SourcesSettled), "the sources asked with the laptop connecting");

        Assert.False(launch.ShowSourcesIncomplete);
        Assert.Equal($"@{LaptopId}/{Brought}", launch.Resume!.Value);
    }

    // Copilot review (#8837): what the link is doing is read when the ask fails, not before it: a machine whose link drops and starts
    // coming up again while it is asked over a short channel is pending, not missing.
    [Fact]
    public async Task A_link_that_starts_coming_up_while_its_machine_is_asked_is_pending_not_named()
    {
        await LaptopOnlineAsync();
        link.Keyless.Add(LaptopId);
        var drop = false;
        link.Through = (id, ch) => id == LaptopId ? new DisposedOn(ch, Ops.Hello, () => drop, _ =>
        {
            if (drop) { return; }
            drop = true;
            lock (link.Failing) { link.Failing.Add(LaptopId); }
            link.Drop(LaptopId);
        }, until: () => Wait.UntilAsync(() => main.MachineOf(LaptopId)?.Host.State == LinkState.Connecting, "the laptop's link coming up again")) : ch;
        var laptop = main.MachineOf(LaptopId)!;

        var got = await Transfers.FromCachesAsync(main.Fleet!, [(LaptopId, laptop)], TimeSpan.FromSeconds(10), TimeProvider.System);

        Assert.True(drop);
        Assert.Empty(got.Missing);
        Assert.Equal([(LaptopId, laptop.Name)], got.Pending);
    }

    // Copilot review (#8837): a read that fails in a way the host never answered (its channel disposed under it) is a machine that failed too.
    [Fact]
    public async Task A_machine_whose_channel_is_disposed_under_the_read_is_named_as_missing()
    {
        var fail = false;
        link.Through = (id, ch) => id == LaptopId ? new DisposedOn(ch, LaunchProtocol.Options, () => fail) : ch;
        await LaptopOnlineAsync();
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value == $"@{LaptopId}/{Brought}"), "the laptop's session offered");
        fail = true;

        await launch.RefreshAsync();

        await Wait.UntilAsync(() => launch.ShowSourcesIncomplete, "the laptop named as missing");
        Assert.Equal("Sessions on Laptop are not listed: it did not answer. Reload choices to try again.", launch.SourcesIncompleteText);
    }

    sealed class DisposedOn(IClientChannel inner, string op, Func<bool> fail, Action<CancellationToken>? asked = null, Func<Task>? until = null) : IClientChannel
    {
        public string PeerId => inner.PeerId;
        public string PeerName => inner.PeerName;
        public string PeerKind => inner.PeerKind;
        public bool IsOpen => inner.IsOpen;
        public Task Closed => inner.Closed;
        public Exception? CloseReason => inner.CloseReason;
        public ChannelReader<ChannelEvent> Events => inner.Events;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => inner.SendEventAsync(name, data, ct);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
        public Task<(JsonElement Response, long EventsBefore)> RequestOrderedAsync(string name, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null) =>
            Asked(name, ct) && fail() ? Disposed<(JsonElement, long)>() : inner.RequestOrderedAsync(name, data, timeout, ct, progress);
        public Task<JsonElement> RequestAsync(string name, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null) =>
            Asked(name, ct) && fail() ? Disposed<JsonElement>() : inner.RequestAsync(name, data, timeout, ct, progress);
        bool Asked(string name, CancellationToken ct) { if (name != op) { return false; } asked?.Invoke(ct); return true; }
        async Task<T> Disposed<T>() { if (until is not null) { await until(); } throw new ObjectDisposedException("channel"); }
    }

    // Eng R7b, #7708: a machine that does not answer in time counts as one that failed, so the page says so rather than waiting on it.
    [Fact]
    public async Task A_machine_that_does_not_answer_by_the_deadline_is_named_as_missing()
    {
        var hold = Hold();
        await LaptopOnlineAsync();
        localHost.Capabilities.Add(TransferProtocol.ServeCapability);
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => laptopHost.Sent(LaunchProtocol.Options).Count > 0 && fleet.Loopback()!.Host.LaunchOptionsCache.Options is not null, "the laptop asked, this machine answered");
        Assert.False(launch.ShowSourcesIncomplete);

        clock.Advance(LaunchViewModel.SourcesDeadline);

        await Wait.UntilAsync(() => launch.ShowSourcesIncomplete, "the laptop named as missing");
        Assert.Equal("Sessions on Laptop are not listed: it did not answer. Reload choices to try again.", launch.SourcesIncompleteText);
        hold.SetResult();
    }

    // Copilot review (#8837): a read that misses the deadline is cancelled, not left running to pile up behind later refreshes.
    [Fact]
    public async Task A_read_that_misses_the_deadline_is_cancelled()
    {
        var hold = Hold();
        // The latest read: an ask made before this machine's own link was up ends (the held answer comes after FakeHost.Patience) and is asked again.
        var reads = new System.Collections.Concurrent.ConcurrentQueue<CancellationToken>();
        link.Through = (id, ch) => id == LaptopId ? new DisposedOn(ch, LaunchProtocol.Options, () => false, reads.Enqueue) : ch;
        await LaptopOnlineAsync();
        localHost.Capabilities.Add(TransferProtocol.ServeCapability);
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => !reads.IsEmpty && fleet.Loopback()!.Host.LaunchOptionsCache.Options is not null, "the laptop asked, this machine answered");
        var ct = reads.Last();
        Assert.False(ct.IsCancellationRequested);

        clock.Advance(LaunchViewModel.SourcesDeadline);

        await Wait.UntilAsync(() => launch.ShowSourcesIncomplete, "the laptop named as missing");
        Assert.True(ct.IsCancellationRequested);
        hold.SetResult();
    }
    // QL Q16, #7708: a link with no key to sign for, or one without TRANSFER.serve, is asked over a short channel under the same
    // deadline, as the PWA does (transferSourcesOf); one that cannot answer there is named, never left out quietly.
    [Fact]
    public async Task A_machine_whose_link_has_no_key_is_asked_over_a_short_channel_and_named_when_that_cannot_answer()
    {
        await LaptopOnlineAsync();
        link.Keyless.Add(LaptopId);
        var opened = link.OpenedTo(LaptopId);
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");

        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);

        await Wait.UntilAsync(() => launch.ShowSourcesIncomplete, "the laptop named as missing");
        Assert.Equal("Sessions on Laptop are not listed: it did not answer. Reload choices to try again.", launch.SourcesIncompleteText);
        Assert.DoesNotContain(launch.Resumes, r => r.Value.StartsWith('@'));
        Assert.True(link.OpenedTo(LaptopId) > opened);
    }

    [Fact]
    public async Task A_machine_whose_link_does_not_say_it_serves_is_asked_over_a_short_channel()
    {
        var serves = false;
        laptopHost.On(Ops.Hello, _ => new HelloResult(1, new MachineInfo(LaptopId, "Laptop", "windows", "0.1.0"),
            serves ? [Capabilities.SessionsRead, TransferProtocol.ServeCapability] : [Capabilities.SessionsRead]));
        await LaptopOnlineAsync();
        serves = true;
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");

        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);

        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value == $"@{LaptopId}/{Brought}"), "the laptop's session offered");
        Assert.False(launch.ShowSourcesIncomplete);
    }

    [Fact]
    public async Task A_machine_offline_is_named_as_not_listed()
    {
        await LaptopOnlineAsync();
        link.Always.Remove((LaptopId, "Laptop"));
        link.Set(FleetState.Connected, ("remote-id", "Build server"));
        await Wait.UntilAsync(() => main.MachineOf(LaptopId)?.Offline == true, "the laptop offline");
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count >= 2 && launch.ShowForm, "the machines");

        ui.Post(() => launch.SelectedMachine = launch.Machines.Single(x => x.Value == "remote-id"));

        await Wait.UntilAsync(() => launch.SourcesIncompleteText.Contains("Laptop"), "the laptop named");
    }

    // Copilot review (#8837): a machine on the relay's offline roster with no connection kept (gone Fleet.OfflineKeep) is named, and a
    // session picked on it stays picked rather than becoming "New session" without it having answered.
    [Fact]
    public async Task A_machine_let_go_from_the_offline_roster_is_named_and_a_session_picked_on_it_stays_picked()
    {
        await LaptopOnlineAsync();
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "the machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines.Single(x => x.Value == "remote-id"));
        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value == $"@{LaptopId}/{Brought}"), "the laptop's session offered");
        ui.Post(() => launch.Resume = launch.Resumes.Single(r => r.Value == $"@{LaptopId}/{Brought}"));

        link.Known = [new AgentBridge.Transport.KnownMachine(LaptopId, "Laptop", "host", Make.T0)];
        link.Always.Remove((LaptopId, "Laptop"));
        link.Set(FleetState.Connected, ("remote-id", "Build server"));
        clock.Advance(Fleet.OfflineKeep);
        link.Set(FleetState.Connected, ("remote-id", "Build server"));
        await Wait.UntilAsync(() => main.MachineOf(LaptopId) is null, "the laptop's connection let go");

        await Wait.UntilAsync(() => launch.SourcesIncompleteText.Contains("Laptop"), "the laptop named");
        Assert.Equal($"@{LaptopId}/{Brought}", launch.Resume!.Value);
    }

    // Copilot review (#8837): what has answered is offered while a slower machine is still being asked.
    [Fact]
    public async Task Sessions_one_machine_has_answered_are_offered_before_a_slower_one_answers()
    {
        var hold = Hold();
        await LaptopOnlineAsync();
        localHost.Capabilities.Add(TransferProtocol.ServeCapability);
        localHost.On(LaunchProtocol.Options, _ => new LaunchOptions
        {
            Agents = [new LaunchAgent { Id = "claude", Label = "Claude", Kind = AgentKind.Claude }],
            Workspaces = [new LaunchWorkspace { Label = "here", Path = "/here" }],
            Resumable = [new ResumableSession { Id = "5d4c3b2a-1f0e-4d9c-8b7a-6f5e4d3c2b1a", Agent = AgentKind.Claude, Launcher = "claude", Title = "Here" }],
            Defaults = new LaunchDefaults { Agent = "claude", Workspace = "here", Permissions = LaunchProtocol.Ask },
        });
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");

        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);

        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value.StartsWith("@") && r.Label.StartsWith("Here \u00b7 on ")), "this machine's session offered");
        Assert.False(launch.ShowSourcesIncomplete);
        hold.SetResult();
        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value == $"@{LaptopId}/{Brought}"), "the laptop's session offered too");
    }

    // Copilot review (#8837): the last asks finishing between the check and the wait (here, while progress is told) never leave
    // Task.WhenAny an empty set to throw on.
    [Fact]
    public async Task Asks_that_all_finish_while_progress_is_told_end_the_wait()
    {
        var last = new TaskCompletionSource();
        Task[] asks = [Task.CompletedTask, last.Task];
        var told = 0;
        await Transfers.SettleAsync(asks, () => { told++; last.TrySetResult(); }).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, told);
    }

    // One that does not serve offers nothing, whatever its key: it answered, so it is not named as one that failed.
    [Fact]
    public async Task A_machine_asked_over_a_short_channel_that_does_not_serve_offers_nothing_even_with_no_key()
    {
        laptopHost.On(Ops.Hello, _ => new HelloResult(1, new MachineInfo(LaptopId, "Laptop", "windows", "0.1.0"), [Capabilities.SessionsRead]));
        await using var ch = await LocalClient.ConnectAsync(laptopHost.Endpoint, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Null(await Transfers.AskAsync(ch, null, LaptopId, "Laptop", TimeSpan.FromSeconds(5), CancellationToken.None));
    }

    // One that serves but whose channel proved no key cannot be signed for: that is a failure to answer, never an empty offer.
    [Fact]
    public async Task A_serving_machine_asked_over_a_channel_that_proved_no_key_fails_rather_than_offering_nothing()
    {
        remoteHost.On(Ops.Hello, _ => new HelloResult(1, new MachineInfo(LaptopId, "Laptop", "windows", "0.1.0"), [Capabilities.SessionsRead, TransferProtocol.ServeCapability]));
        await using var ch = await LocalClient.ConnectAsync(remoteHost.Endpoint, TimeSpan.FromSeconds(5), CancellationToken.None);

        await Assert.ThrowsAsync<IOException>(() => Transfers.AskAsync(ch, null, LaptopId, "Laptop", TimeSpan.FromSeconds(5), CancellationToken.None));
    }

    [Fact]
    public async Task A_session_from_a_third_machine_is_brought_to_another_with_a_command_signed_for_the_machine_it_is_on()
    {
        Laptop();
        remoteHost.On(LaunchProtocol.Launch, _ => new LaunchResult(LaunchOutcome.Started)
        {
            Session = "there-new",
            Launched = new LaunchedWith { Agent = "claude", Permissions = LaunchProtocol.Ask, Workspace = "there-2", Transfer = new LaunchedTransfer { From = LaptopId, Session = Brought, Bytes = 4096 } },
        });
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value == $"@{LaptopId}/{Brought}"), "the other machine's session offered");

        ui.Post(() => launch.Resume = launch.Resumes.Single(r => r.Value == $"@{LaptopId}/{Brought}"));
        Assert.Equal("Fix the flaky test · on Laptop", launch.Resume!.Label);
        Assert.Equal(["claude"], launch.Agents.Select(a => a.Value));
        Assert.True(launch.ShowWorkspace);
        Assert.StartsWith("This copies the session's whole conversation, with its checkpoints and files, from Laptop to Build server", launch.Note);
        ui.Post(() => { launch.Workspace = launch.Workspaces.Single(w => w.Value == "there-2"); launch.Launch(); });

        await Wait.UntilAsync(() => launch.State == "started", "started");
        var sent = Assert.Single(remoteHost.Sent(LaunchProtocol.Launch));
        var transfer = sent.GetProperty("transfer");
        Assert.Equal((LaptopId, Brought, "body1"), (transfer.GetProperty("from").GetString(), transfer.GetProperty("session").GetString(), transfer.GetProperty("command").GetProperty("body").GetString()));
        Assert.Equal("there-2", sent.GetProperty("workspace").GetString());
        Assert.False(sent.TryGetProperty("resume", out _));
        // Signed for the machine the session is on, to go to the one launching it.
        Assert.Equal((LaptopId, Brought, "remote-id"), Assert.Single(link.Signed));
        var delivery = main.MachineOf("remote-id")!.Deliveries.Get("launch")!;
        Assert.Equal((Transfers.LaunchTimeout, Transfers.GiveUp), (delivery.Timeout, delivery.GiveUp));
        Assert.Equal("Session brought over and started. The original is still on its machine.", launch.StatusText);
    }

    [Fact]
    public async Task A_session_brought_to_this_machine_goes_to_its_host_through_the_relay_never_the_pipe()
    {
        Laptop();
        link.Endpoints["host-id"] = localHost.Endpoint;
        localHost.Capabilities.Add(TransferProtocol.Capability);
        link.Set(FleetState.Connected, ("remote-id", "Build server"), ("host-id", "Test PC"));
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value == $"@{LaptopId}/{Brought}"), "the other machine's session offered here");

        ui.Post(() => { launch.Resume = launch.Resumes.Single(r => r.Value == $"@{LaptopId}/{Brought}"); launch.Launch(); });

        await Wait.UntilAsync(() => launch.State == "started", "started");
        Assert.Equal((LaptopId, Brought, "host-id"), Assert.Single(link.Signed));
        Assert.NotNull(fleet.CurrentLoopback!.Deliveries.Get("launch"));
        Assert.Null(main.MachineOf(Machine.LocalKey)!.Deliveries.Get("launch"));
        Assert.Equal("here", Assert.Single(localHost.Sent(LaunchProtocol.Launch)).GetProperty("workspace").GetString());
    }

    [Fact]
    public async Task A_transfer_to_this_machine_still_on_its_way_when_the_account_changes_is_unconfirmed_not_left_waiting()
    {
        var gate = new TaskCompletionSource();
        Laptop();
        link.Endpoints["host-id"] = localHost.Endpoint;
        localHost.Capabilities.Add(TransferProtocol.Capability);
        localHost.OnAsync(LaunchProtocol.Launch, async _ => { await FakeHost.Until(gate.Task); return new LaunchResult(LaunchOutcome.Started) { Session = "here-new" }; });
        link.Set(FleetState.Connected, ("remote-id", "Build server"), ("host-id", "Test PC"));
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value == $"@{LaptopId}/{Brought}"), "the other machine's session offered here");
        ui.Post(() => { launch.Resume = launch.Resumes.Single(r => r.Value == $"@{LaptopId}/{Brought}"); launch.Launch(); });
        await Wait.UntilAsync(() => localHost.Sent(LaunchProtocol.Launch).Count == 1, "the launch to go");

        link.Switch();

        await Wait.UntilAsync(() => launch.State == "unconfirmed", "the launch to be unconfirmed");
        Assert.Equal("Not confirmed: the relay connection to this machine's bridge changed before it said whether the launch started. Check at this machine before launching again.", launch.StatusText);
        Assert.True(launch.CanLaunch);
        gate.SetResult();
    }

    [Fact]
    public async Task A_session_picked_from_another_machine_stays_picked_when_its_machine_answers_after_the_choices()
    {
        Laptop();
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value.StartsWith('@')), "the other machine's session offered");
        ui.Post(() => launch.Resume = launch.Resumes.Single(r => r.Value.StartsWith('@')));
        ui.Post(() => launch.SelectedMachine = launch.Machines[0]);
        await Wait.UntilAsync(() => launch.Workspace?.Value == "here", "this machine's choices");
        var hold = Hold();

        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.ShowForm && launch.Workspace?.Value == "there", "the choices, before the other machines answer");
        Assert.Equal($"@{LaptopId}/{Brought}", launch.Resume!.Value);
        ui.Post(launch.Launch);
        Assert.Equal("Not launched: the session picked on another machine is still being looked for; try again in a moment.", launch.Problem);
        Assert.Empty(remoteHost.Sent(LaunchProtocol.Launch));

        hold.SetResult();
        await Wait.UntilAsync(() => launch.Note.StartsWith("This copies", StringComparison.Ordinal), "the session found");
        ui.Post(launch.Launch);

        await Wait.UntilAsync(() => launch.State == "started", "started");
        Assert.Equal(Brought, Assert.Single(remoteHost.Sent(LaunchProtocol.Launch)).GetProperty("transfer").GetProperty("session").GetString());
    }

    [Fact]
    public async Task Try_again_after_a_transfer_the_machine_reports_failed_signs_a_new_command()
    {
        Laptop();
        remoteHost.On(LaunchProtocol.Launch, _ => new LaunchResult(LaunchOutcome.Failed) { Reason = "the agent did not start" });
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value.StartsWith('@')), "the other machine's session offered");
        ui.Post(() => { launch.Resume = launch.Resumes.Single(r => r.Value.StartsWith('@')); launch.Launch(); });
        await Wait.UntilAsync(() => launch.State == "failed" && launch.ShowResend, "the failure");

        ui.Post(launch.Resend);

        await Wait.UntilAsync(() => remoteHost.Sent(LaunchProtocol.Launch).Count == 2, "the second launch");
        Assert.Equal(["body1", "body2"], remoteHost.Sent(LaunchProtocol.Launch).Select(s => s.GetProperty("transfer").GetProperty("command").GetProperty("body").GetString()));
    }

    [Fact]
    public async Task Try_again_is_not_offered_through_a_loopback_an_account_switch_retired()
    {
        Laptop();
        link.Endpoints["host-id"] = localHost.Endpoint;
        localHost.Capabilities.Add(TransferProtocol.Capability);
        localHost.On(LaunchProtocol.Launch, _ => new LaunchResult(LaunchOutcome.Failed) { Reason = "the agent did not start" });
        link.Set(FleetState.Connected, ("remote-id", "Build server"), ("host-id", "Test PC"));
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value == $"@{LaptopId}/{Brought}"), "the other machine's session offered here");
        ui.Post(() => { launch.Resume = launch.Resumes.Single(r => r.Value == $"@{LaptopId}/{Brought}"); launch.Launch(); });
        await Wait.UntilAsync(() => launch.State == "failed" && launch.ShowResend, "the failure");

        link.Switch();

        await Wait.UntilAsync(() => !launch.ShowResend, "Try again to go with the loopback");
        Assert.Equal("failed", launch.State);
        Assert.True(launch.CanLaunch);
        ui.Post(launch.Resend);
        Assert.Single(localHost.Sent(LaunchProtocol.Launch));
    }

    // ui.md 6.15 rule 5 (#7713): the roster's names are the account's it was read for. Another account's, read before the switch or
    // answered after it, take no name in the box.
    [Fact]
    public async Task Fleet_names_from_another_accounts_roster_are_not_taken()
    {
        var release = new TaskCompletionSource();
        var hold = false;
        localHost.OnAsync("fleet.list", async _ =>
        {
            if (Volatile.Read(ref hold)) { await release.Task; }
            return (object)new { machines = new object[] { new { machine = "m1", state = "online", machineName = "Test PC", complete = true } },
                sessions = new[] { new { machine = "m1", node = "agent_bridge_0000000000000001", state = "idle", name = "Claude here", since = "2026-12-15T21:00:00Z", machineOnline = true } } };
        });
        await main.ReadRosterAsync();
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.ShowForm, "the form");
        ui.Post(() => launch.FleetName = "Claude here");
        Assert.Contains("already named Claude here", launch.FleetNameError);

        var before = fleet.Account;
        link.Switch();
        await Wait.UntilAsync(() => fleet.Account != before, "the switch noticed");
        Assert.Equal("", launch.FleetNameError);

        // A read asked before another switch and answered after it is the last account's too.
        Volatile.Write(ref hold, true);
        var reading = main.ReadRosterAsync();
        before = fleet.Account;
        link.Switch();
        await Wait.UntilAsync(() => fleet.Account != before, "the second switch noticed");
        Volatile.Write(ref hold, false);
        release.SetResult();
        await reading;
        Assert.Equal("", launch.FleetNameError);
        Assert.Empty(main.FleetCards); // nor its cards (#7771 review): not the last account's machines or update status
    }

    [Fact]
    public async Task A_transfer_is_measured_with_the_command_it_carries_so_a_prompt_that_fits_goes()
    {
        Laptop();
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value.StartsWith('@')), "the other machine's session offered");
        // Quotes count twice once sent: within the prompt limit, 100 bytes short of the request's
        // with the command the fake link signs (a placeholder's would be far longer).
        var bare = new LaunchRequest
        {
            Request = Guid.Empty.ToString(), Agent = "claude", Permissions = LaunchProtocol.Ask, Workspace = "there", Prompt = "",
            Transfer = new LaunchTransfer { From = LaptopId, Session = Brought, Command = new SignedCommand { Body = "body1", By = "by", Mac = "mac" } },
        };
        var prompt = new string('"', (LaunchProtocol.MaxRequest - JsonSerializer.SerializeToUtf8Bytes(bare, ProtocolJson.Options).Length - 100) / 2);

        ui.Post(() => { launch.Resume = launch.Resumes.Single(r => r.Value.StartsWith('@')); launch.Prompt = prompt; launch.Launch(); });

        Assert.Equal("", launch.Problem);
        await Wait.UntilAsync(() => launch.State == "started", "started");
        Assert.Equal(prompt, Assert.Single(remoteHost.Sent(LaunchProtocol.Launch)).GetProperty("prompt").GetString());
    }

    [Fact]
    public async Task Sessions_to_bring_here_are_found_once_the_relay_connects_after_the_page_opened()
    {
        Laptop();
        link.Endpoints["host-id"] = localHost.Endpoint;
        localHost.Capabilities.Add(TransferProtocol.Capability);
        link.Switch();
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.ShowForm, "this machine's choices");
        Assert.DoesNotContain(launch.Resumes, r => r.Value.StartsWith('@'));

        link.Set(FleetState.Connected, ("remote-id", "Build server"), ("host-id", "Test PC"));

        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value == $"@{LaptopId}/{Brought}"), "the other machine's session offered once connected");
    }

    [Fact]
    public async Task Sessions_to_bring_here_are_found_once_the_relay_is_back_for_the_same_account()
    {
        Laptop();
        link.Endpoints["host-id"] = localHost.Endpoint;
        localHost.Capabilities.Add(TransferProtocol.Capability);
        // Down for now, the same account: every machine stays as it was, and nothing is made.
        link.Set(FleetState.Connecting, ("remote-id", "Build server"), ("host-id", "Test PC"));
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.ShowForm, "this machine's choices");
        await Task.Delay(300);
        Assert.DoesNotContain(launch.Resumes, r => r.Value.StartsWith('@'));

        link.Set(FleetState.Connected, ("remote-id", "Build server"), ("host-id", "Test PC"));

        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value == $"@{LaptopId}/{Brought}"), "the other machine's session offered once the relay is back");
    }

    [Fact]
    public async Task A_session_picked_to_bring_over_stays_picked_through_a_relay_reconnect()
    {
        Laptop();
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value.StartsWith('@')), "the other machine's session offered");
        ui.Post(() => launch.Resume = launch.Resumes.Single(r => r.Value.StartsWith('@')));

        // Down for now, the same account: discovery is asked again, and answers nothing.
        link.Set(FleetState.Connecting, ("remote-id", "Build server"));
        await Task.Delay(300);
        Assert.Equal($"@{LaptopId}/{Brought}", launch.Resume!.Value);
        link.Set(FleetState.Connected, ("remote-id", "Build server"));
        await Task.Delay(300);

        Assert.Equal($"@{LaptopId}/{Brought}", launch.Resume!.Value);
        Assert.StartsWith("This copies", launch.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_session_picked_to_bring_over_stays_picked_when_the_relay_drops_while_discovery_is_asked()
    {
        Laptop();
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value.StartsWith('@')), "the other machine's session offered");
        ui.Post(() => launch.Resume = launch.Resumes.Single(r => r.Value.StartsWith('@')));
        var asked = laptopHost.Sent(LaunchProtocol.Options).Count;
        var hold = Hold();
        _ = launch.RefreshAsync();
        await Wait.UntilAsync(() => laptopHost.Sent(LaunchProtocol.Options).Count > asked, "discovery asked");

        // The relay drops while it is asked: its answer, given after, is not taken.
        link.Set(FleetState.Connecting, ("remote-id", "Build server"));
        hold.SetResult();
        await Task.Delay(300);
        Assert.Equal($"@{LaptopId}/{Brought}", launch.Resume!.Value);

        link.Set(FleetState.Connected, ("remote-id", "Build server"));
        await Task.Delay(300);
        Assert.Equal($"@{LaptopId}/{Brought}", launch.Resume!.Value);
    }

    [Fact]
    public async Task A_session_picked_to_bring_over_stays_picked_when_its_machine_fails_a_reload()
    {
        Laptop();
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value.StartsWith('@')), "the other machine's session offered");
        ui.Post(() => launch.Resume = launch.Resumes.Single(r => r.Value.StartsWith('@')));
        laptopHost.On(LaunchProtocol.Options, _ => throw new InvalidOperationException("busy"));
        var asked = laptopHost.Sent(LaunchProtocol.Options).Count;
        _ = launch.RefreshAsync(everywhere: true);
        await Wait.UntilAsync(() => laptopHost.Sent(LaunchProtocol.Options).Count > asked, "the laptop asked again");
        await Wait.UntilAsync(() => launch.SourcesSettled, "discovery settled");

        Assert.Equal($"@{LaptopId}/{Brought}", launch.Resume!.Value);
    }

    // Copilot review (#9498): back on a machine, a session picked there from another stays picked while that one does not answer.
    [Fact]
    public async Task A_session_picked_to_bring_over_stays_picked_on_coming_back_when_its_machine_fails()
    {
        Laptop();
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value.StartsWith('@')), "the other machine's session offered");
        ui.Post(() => launch.Resume = launch.Resumes.Single(r => r.Value.StartsWith('@')));
        await Wait.UntilAsync(() => launch.Resume?.Value == $"@{LaptopId}/{Brought}", "the session picked");
        ui.Post(() => launch.SelectedMachine = launch.Machines[0]);
        await Wait.UntilAsync(() => launch.SelectedMachine?.Value == launch.Machines[0].Value && launch.ShowForm, "this machine shown");
        laptopHost.On(LaunchProtocol.Options, _ => throw new InvalidOperationException("busy"));
        var asked = laptopHost.Sent(LaunchProtocol.Options).Count;

        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => laptopHost.Sent(LaunchProtocol.Options).Count > asked, "the laptop asked again");
        await Wait.UntilAsync(() => launch.SourcesSettled, "discovery settled");

        Assert.Equal($"@{LaptopId}/{Brought}", launch.Resume?.Value);
    }

    // Copilot review (#9498): a machine that comes to serve transfers (hello.changed) is asked for what it hands on.
    [Fact]
    public async Task A_machine_that_comes_to_serve_transfers_is_asked_for_its_sessions()
    {
        var serves = false;
        laptopHost.On(Ops.Hello, _ => new HelloResult(1, new MachineInfo(LaptopId, "Laptop", "windows", "0.1.0"),
            serves ? [Capabilities.SessionsRead, Capabilities.HelloChanged, TransferProtocol.ServeCapability] : [Capabilities.SessionsRead, Capabilities.HelloChanged]));
        await LaptopOnlineAsync();
        localHost.Capabilities.Add(TransferProtocol.ServeCapability);
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Workspace?.Value == "there", "the other machine's choices");
        await Wait.UntilAsync(() => launch.SourcesSettled, "discovery settled");
        var asked = laptopHost.Sent(LaunchProtocol.Options).Count;
        Assert.DoesNotContain(launch.Resumes, r => r.Value == $"@{LaptopId}/{Brought}");

        serves = true;
        await laptopHost.SendAsync(Events.HelloChanged, new { });

        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value == $"@{LaptopId}/{Brought}"), "the laptop's session offered");
        Assert.True(laptopHost.Sent(LaunchProtocol.Options).Count > asked);
    }

    // Copilot review (#9498): a notice from the machine shown is its own reload, not a reason to read every other machine again.
    [Fact]
    public async Task A_notice_from_the_machine_shown_does_not_read_the_others_again()
    {
        remoteHost.On(Ops.Hello, _ => new HelloResult(1, new MachineInfo("remote-id", "Build server", "linux", "0.1.0"),
            [Capabilities.SessionsRead, Capabilities.SessionsAnswer, UsageProtocol.Capability, LaunchProtocol.Capability, LaunchProtocol.Notice, TransferProtocol.Capability]));
        Laptop();
        localHost.Capabilities.Add(TransferProtocol.ServeCapability);
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value == $"@{LaptopId}/{Brought}"), "the laptop's session offered");
        await Wait.UntilAsync(() => launch.SourcesSettled, "discovery settled");
        var (there, laptop, here) = (remoteHost.Sent(LaunchProtocol.Options).Count, laptopHost.Sent(LaunchProtocol.Options).Count, localHost.Sent(LaunchProtocol.Options).Count);

        await remoteHost.SendAsync(LaunchProtocol.OptionsChanged, new LaunchOptionsChanged { Version = 99 });
        await Wait.UntilAsync(() => remoteHost.Sent(LaunchProtocol.Options).Count > there, "the machine shown asked again");
        await Wait.UntilAsync(() => launch.SourcesSettled, "discovery settled");

        Assert.Equal(laptop, laptopHost.Sent(LaunchProtocol.Options).Count);
        Assert.Equal(here, localHost.Sent(LaunchProtocol.Options).Count);
    }

    // Copilot review (#10378): with this machine shown, its loopback's notice is its own reload too, not a reason to read the others again.
    [Fact]
    public async Task A_notice_through_the_loopback_with_this_machine_shown_does_not_read_the_others_again()
    {
        Laptop();
        link.Endpoints["host-id"] = localHost.Endpoint;
        localHost.Capabilities.Add(TransferProtocol.Capability);
        localHost.Capabilities.Add(LaunchProtocol.Notice);
        link.Set(FleetState.Connected, ("remote-id", "Build server"), ("host-id", "Test PC"));
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value == $"@{LaptopId}/{Brought}"), "the laptop's session offered here");
        await Wait.UntilAsync(() => launch.SourcesSettled, "discovery settled");
        var (laptop, there, here) = (laptopHost.Sent(LaunchProtocol.Options).Count, remoteHost.Sent(LaunchProtocol.Options).Count, localHost.Sent(LaunchProtocol.Options).Count);

        await localHost.SendAsync(LaunchProtocol.OptionsChanged, new LaunchOptionsChanged { Version = 99 });
        await Wait.UntilAsync(() => localHost.Sent(LaunchProtocol.Options).Count > here, "the machine shown asked again");
        await Wait.UntilAsync(() => launch.SourcesSettled, "the notice handled");

        Assert.Equal(laptop, laptopHost.Sent(LaunchProtocol.Options).Count);
        Assert.Equal(there, remoteHost.Sent(LaunchProtocol.Options).Count);
    }

    // #9498 review: notices that keep coming while the others are read never keep their answer from being taken.
    [Fact]
    public async Task Notices_during_every_read_of_the_others_still_let_their_sessions_be_offered()
    {
        Laptop();
        link.Endpoints["host-id"] = localHost.Endpoint;
        localHost.Capabilities.Add(TransferProtocol.Capability);
        localHost.Capabilities.Add(LaunchProtocol.Notice);
        var version = 100;
        laptopHost.OnAsync(LaunchProtocol.Options, async _ =>
        {
            await localHost.SendAsync(LaunchProtocol.OptionsChanged, new LaunchOptionsChanged { Version = Interlocked.Increment(ref version) });
            await Task.Delay(100);
            return LaptopOptions();
        });
        link.Set(FleetState.Connected, ("remote-id", "Build server"), ("host-id", "Test PC"));
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) >= 2 && launch.ShowForm, "the machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);

        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value == $"@{LaptopId}/{Brought}"), "the laptop's session offered despite the notices");
    }

    // #9498 review: a refresh that no longer offers the picked transfer never quietly makes it New session.
    [Fact]
    public async Task A_picked_transfer_its_machine_no_longer_offers_waits_for_a_pick_instead_of_launching_new()
    {
        Laptop();
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value.StartsWith('@')), "the other machine's session offered");
        var picked = "";
        ui.Post(() => { launch.Prompt = "Carry on"; launch.Resume = launch.Resumes.Single(r => r.Value.StartsWith('@')); picked = launch.Resume!.Value; });
        const string Other = "1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d";
        laptopHost.On(LaunchProtocol.Options, _ => LaptopOptions(
            new ResumableSession { Id = Other, Agent = AgentKind.Claude, Launcher = "claude", Title = "Other" }));
        _ = launch.RefreshAsync(everywhere: true);
        // Until every machine has answered, a pick waits listed (Partly); the laptop's full answer drops it.
        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value == $"@{LaptopId}/{Other}") && launch.Resumes.All(r => r.Value != picked), "the new list");

        Assert.Null(launch.Resume);
        Assert.Contains("no longer offered", launch.Note);
        // Still gone after looking at another machine and coming back (GPT 8127959228).
        var back = false;
        ui.Post(() => { launch.SelectedMachine = launch.Machines[0]; launch.SelectedMachine = launch.Machines[1]; back = true; });
        await Wait.UntilAsync(() => back && launch.Resumes.Any(r => r.Value == $"@{LaptopId}/{Other}"), "back");
        Assert.Null(launch.Resume);
        ui.Post(launch.Launch);
        await Wait.UntilAsync(() => launch.Problem.Length > 0, "not launched");
        Assert.StartsWith("Not launched: the session picked to resume is no longer offered", launch.Problem);
        Assert.Empty(remoteHost.Sent(LaunchProtocol.Launch));
    }

    [Fact]
    public async Task Reload_asks_a_machine_again_even_when_its_cached_sessions_are_fresh()
    {
        laptopHost.On(Ops.Hello, _ => new HelloResult(1, new MachineInfo(LaptopId, "Laptop", "windows", "0.1.0"),
            [Capabilities.SessionsRead, TransferProtocol.ServeCapability, LaunchProtocol.Notice]));
        Laptop();
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value.StartsWith('@')), "the other machine's session offered");
        const string Newer = "1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d";
        laptopHost.On(LaunchProtocol.Options, _ => LaptopOptions(
            new ResumableSession { Id = Newer, Agent = AgentKind.Claude, Launcher = "claude", Title = "Newer" }));
        _ = launch.RefreshAsync(everywhere: true);
        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value == $"@{LaptopId}/{Newer}"), "the newer session offered");
    }

    [Fact]
    public async Task Discovery_asks_again_when_this_machines_host_comes_online_as_a_source_for_another()
    {
        link.Always.Remove(("host-id", "Test PC"));
        link.Set(FleetState.Connected, ("remote-id", "Build server"));
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Workspace?.Value == "there" && launch.SourcesIncompleteText.Contains(main.Local.Name), "the other machine's choices, this one named");
        await Task.Delay(300);
        var asked = localHost.Sent(LaunchProtocol.Options).Count;

        // This machine's own host appears on the relay: no machine is added, but it can be asked now, through its loopback.
        link.Endpoints["host-id"] = localHost.Endpoint;
        localHost.Capabilities.Add(TransferProtocol.ServeCapability);
        link.Set(FleetState.Connected, ("remote-id", "Build server"), ("host-id", "Test PC"));

        await Wait.UntilAsync(() => localHost.Sent(LaunchProtocol.Options).Count > asked, "discovery to ask again");
    }

    [Fact]
    public async Task Another_account_forgets_the_last_ones_sessions_and_an_answer_from_before_it_is_dropped()
    {
        Laptop();
        link.Endpoints["host-id"] = localHost.Endpoint;
        localHost.Capabilities.Add(TransferProtocol.Capability);
        link.Set(FleetState.Connected, ("remote-id", "Build server"), ("host-id", "Test PC"));
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Resumes.Any(r => r.Value == $"@{LaptopId}/{Brought}"), "the other machine's session offered here");
        ui.Post(() => launch.Resume = launch.Resumes.Single(r => r.Value == $"@{LaptopId}/{Brought}"));
        // A reload whose answer about the last account's machines is still on its way.
        var hold = Hold();
        _ = launch.RefreshAsync();
        await Task.Delay(300);

        link.Switch();

        await Wait.UntilAsync(() => !launch.Resumes.Any(r => r.Value.StartsWith('@')), "the last account's sessions to go");
        Assert.Equal("", launch.Resume?.Value ?? "");
        hold.SetResult();
        await Task.Delay(300);
        Assert.DoesNotContain(launch.Resumes, r => r.Value.StartsWith('@'));
    }
    [Fact]
    public async Task Approve_a_folder_goes_when_another_machine_is_picked_whose_choices_cannot_be_had()
    {
        localHost.On(LaunchProtocol.Options, _ => new LaunchOptions
        {
            Agents = [new LaunchAgent { Id = "claude", Label = "Claude", Kind = AgentKind.Claude }],
            Defaults = new LaunchDefaults { Agent = "claude", Permissions = LaunchProtocol.Ask },
        });
        remoteHost.On(LaunchProtocol.Options, _ => throw new InvalidOperationException("the host could not list them"));
        var asked = 0;
        var launch = LaunchPage.Open(main, ui);
        launch.ApproveFolderRequested += () => asked++;
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowApproveFolder, "this machine with no folder");

        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Note.StartsWith("Couldn't get the choices from Build server", StringComparison.Ordinal), "the other machine's failure");

        Assert.False(launch.ShowApproveFolder);
        TestUi.Read(() => { launch.ApproveFolder(); return true; });
        Assert.Equal(0, asked);
    }

    [Fact]
    public async Task A_picked_machine_still_on_the_offline_roster_stays_picked_after_its_connection_is_let_go()
    {
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => { launch.SelectedMachine = launch.Machines[1]; launch.Prompt = "for the build server"; });
        await Wait.UntilAsync(() => launch.Workspace?.Value == "there", "the other machine's choices");

        link.Known = [new AgentBridge.Transport.KnownMachine("remote-id", "Build server", "host", Make.T0)];
        link.Set(FleetState.Connected);
        clock.Advance(Fleet.OfflineKeep);
        await Wait.UntilAsync(() => main.MachineOf("remote-id") is null, "its connection let go");

        Assert.Equal(("remote-id", true, false), TestUi.Read(() => (launch.SelectedMachine?.Value, launch.SelectedMachine?.Disabled, launch.CanLaunch)));
        Assert.Equal("for the build server", launch.Prompt);
        ui.Post(launch.Launch);
        await Task.Delay(200);
        Assert.Empty(localHost.Sent(LaunchProtocol.Launch));

        link.Known = [];
        link.Set(FleetState.Connected, ("remote-id", "Build server"));
        await Wait.UntilAsync(() => launch.SelectedMachine?.Value == "remote-id" && launch.CanLaunch && launch.Workspace?.Value == "there", "the same machine back");
        ui.Post(launch.Launch);
        await Wait.UntilAsync(() => remoteHost.Sent(LaunchProtocol.Launch).Count == 1, "the launch to go to it");
        Assert.Empty(localHost.Sent(LaunchProtocol.Launch));
    }

    [Fact]
    public async Task A_machine_that_leaves_with_a_launch_on_its_way_says_the_launch_is_not_confirmed()
    {
        var gate = new TaskCompletionSource();
        remoteHost.OnAsync(LaunchProtocol.Launch, async _ => { await FakeHost.Until(gate.Task); return new LaunchResult(LaunchOutcome.Started) { Session = "there-new" }; });
        var launch = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => launch.Machines.Count(m => m.Why is null) == 2 && launch.ShowForm, "both machines");
        ui.Post(() => launch.SelectedMachine = launch.Machines[1]);
        await Wait.UntilAsync(() => launch.Workspace?.Value == "there", "the other machine's choices");
        ui.Post(launch.Launch);
        await Wait.UntilAsync(() => remoteHost.Sent(LaunchProtocol.Launch).Count == 1, "the launch to go");

        link.Set(FleetState.Connected);
        clock.Advance(Fleet.OfflineKeep);

        await Wait.UntilAsync(() => launch.StatusText.StartsWith("Not confirmed: Build server left", StringComparison.Ordinal), "the launch to be called unconfirmed");
        Assert.Equal(Tone.Warn, launch.StatusTone);
        await Wait.UntilAsync(() => launch.CanLaunch, "another launch to be possible");
        gate.SetResult();

        // It comes back: picked again, as it was picked by hand, and the warning stays until the next press.
        link.Set(FleetState.Connected, ("remote-id", "Build server"));
        await Wait.UntilAsync(() => launch.SelectedMachine?.Value == "remote-id" && launch.ShowForm, "the machine to come back");
        Assert.StartsWith("Not confirmed: Build server left", launch.StatusText);
    }
}

// The Launch page as the app opens it: made and opened on the UI thread. Made on the test thread,
// it read the machines while posted actions changed them, and the dictionary it filled was
// corrupted (#129).
static class LaunchPage
{
    public static LaunchViewModel Open(MainViewModel main, IUiDispatcher ui) => TestUi.Read(() =>
    {
        var launch = new LaunchViewModel(main, ui);
        launch.Opened();
        return launch;
    });
}
