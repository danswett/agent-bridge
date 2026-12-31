using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

public sealed partial class FleetNamesTests : IAsyncLifetime
{
    const string Id = "88888888-8888-4888-8888-888888888888";
    readonly Fixture fixture = new();
    readonly Callers callers = new();
    readonly Channel channel = new();
    SessionSource source = null!;
    SessionService service = null!;
    string PathToNames => Path.Combine(fixture.Root, "fleet-names.json");
    Dictionary<string, string> Saved() => JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(PathToNames))!;

    public async Task InitializeAsync()
    {
        fixture.CopilotSession(Id, 100, name: "Served session");
        fixture.Processes.Run(AgentKind.Copilot, 100);
        source = new SessionSource(fixture.Options(), fixture.Processes, TimeProvider.System);
        await source.RefreshAsync();
        service = MakeService();
    }

    SessionService MakeService(Func<bool>? restrictionsOff = null)
    {
        var titles = new SessionTitles(fixture.Root);
        source.DisplayTitle = titles.Get;
        return new(source, new MachineInfo("host", "Fixture", "windows", "0.1.0"))
        {
            SessionTitles = titles,
            FleetNames = new AgentBridge.Host.Fleet.FleetNames(fixture.Root),
            Time = fixture.Time,
            RestrictionsOff = restrictionsOff,
        };
    }

    async Task<JsonElement> CallAsync(object data)
    {
        var result = await LocalApi.Handler(service, Control(), callers, fleet: new FleetList(null, roster))(channel, "session.rename", JsonSerializer.SerializeToElement(data));
        if (result is null) { throw new InvalidOperationException("unknown op: session.rename"); }
        return JsonSerializer.SerializeToElement(result, ProtocolJson.Options);
    }

    HostControl Control() => new(new HostControlOptions
    {
        Profile = "test", Folder = fixture.Root, Version = "0.1.0",
        Machine = new("host", "Fixture", "windows", "0.1.0"), Running = new(false),
        SignIn = (_, _, _) => throw new NotSupportedException(), SignedIn = (_, _) => { },
        Stop = () => { }, Restart = () => { },
    });

    public async Task DisposeAsync() { await source.DisposeAsync(); fixture.Dispose(); }

    [Fact]
    public async Task A_headless_session_reads_as_its_fleet_name_and_a_console_one_keeps_its_own_title()
    {
        var owned = false;
        var names = new AgentBridge.Host.Fleet.FleetNames(fixture.Root);
        source.FleetTitle = names.HeadlessTitle(_ => owned);
        Assert.True(names.TryNameNew(source, Id, "SG Headless Pilot 4"));
        await source.RefreshAsync();
        Assert.Equal("Served session", source.Get(Id)!.Title);
        owned = true;
        names.Rename(source, JsonSerializer.SerializeToElement(new { id = Id, name = "SG Headless Pilot 5" }));
        await WaitForTitle("SG Headless Pilot 5");
        // Inbox-owned stays so: kept once seen. A cleared fleet name gives the agent's title back.
        owned = false;
        names.Rename(source, JsonSerializer.SerializeToElement(new { id = Id, name = "SG Headless Pilot 6" }));
        await WaitForTitle("SG Headless Pilot 6");
        names.Rename(source, JsonSerializer.SerializeToElement(new { id = Id, name = "" }));
        await WaitForTitle("Served session");
        Assert.Null(source.Get(Id)!.NamedTitle);

        async Task WaitForTitle(string title)
        {
            for (var i = 0; i < 200 && source.Get(Id)!.Title != title; i++) { await Task.Delay(10); }
            Assert.Equal(title, source.Get(Id)!.Title);
        }
    }

    // keeper.attention (#7646 PR 2): a headless session's keeper-raised Error attention shows as needing you, and goes when cleared.
    [Fact]
    public async Task A_keeper_raised_attention_shows_until_cleared()
    {
        Attention? raised = null;
        source.KeeperAttention = id => id == Id ? raised : null;
        raised = new Attention { Code = "keeper:acp-prompt-failed", Kind = AttentionKind.Error, Since = DateTimeOffset.UnixEpoch, Agent = AgentKind.Copilot, Message = "Prompts to this session keep failing." };
        await source.KeeperAttentionChangedAsync(Id);
        Assert.Equal(("keeper:acp-prompt-failed", NotificationClass.NeedsYou), (source.Get(Id)!.Attention?.Code, source.Get(Id)!.Class));
        raised = null;
        await source.KeeperAttentionChangedAsync(Id);
        Assert.Null(source.Get(Id)!.Attention);
    }

    // N8 (#8288 row 8): a headless form its keeper reports not open leaves the list; unknown is the event log's, never none.
    [Fact]
    public async Task A_headless_form_its_keeper_reports_closed_leaves_the_list_and_unknown_keeps_the_event_logs()
    {
        var events = Path.Combine(fixture.CopilotHome, "session-state", Id, "events.jsonl");
        Fixture.Append(events, Copilot.User("go", 5), Copilot.TurnStart(6), Copilot.ToolStart("q1", "ask_user", new { message = "Which?" }, 7));
        (bool, DateTimeOffset)? open = null;
        var asked = new List<(string, string)>();
        source.KeeperFormOpen = (id, question) => { asked.Add((id, question)); return open; };
        var after = DateTimeOffset.UtcNow.AddYears(1);
        await source.RefreshAsync();
        Assert.Equal((SessionStatus.Waiting, "q1"), (source.Get(Id)!.Status, source.Get(Id)!.Question?.Id));
        Assert.Contains((Id, "q1"), asked);
        open = (true, after);
        await source.KeeperQuestionChangedAsync(Id);
        Assert.Equal((SessionStatus.Waiting, "q1"), (source.Get(Id)!.Status, source.Get(Id)!.Question?.Id));
        // A report before the form was asked may not have seen it yet: the event log's stands.
        open = (false, DateTimeOffset.UnixEpoch);
        await source.KeeperQuestionChangedAsync(Id);
        Assert.Equal((SessionStatus.Waiting, "q1"), (source.Get(Id)!.Status, source.Get(Id)!.Question?.Id));
        open = (false, after);
        await source.KeeperQuestionChangedAsync(Id);
        var s = source.Get(Id)!;
        Assert.Equal((SessionStatus.Working, null, null), (s.Status, s.Question, s.WaitingOn));
        Assert.NotEqual(NotificationClass.NeedsYou, s.Class);
        open = null;
        await source.KeeperQuestionChangedAsync(Id);
        Assert.Equal((SessionStatus.Waiting, "q1"), (source.Get(Id)!.Status, source.Get(Id)!.Question?.Id));
    }

    // #10017 review: a form closed after its turn ended shows Idle from when the keeper first reported it closed, not from when it was asked
    // (SessionWatch would take a long-open form for a long-idle session); later reports of it closed leave that time.
    [Fact]
    public async Task A_headless_form_closed_after_its_turn_ended_is_idle_since_its_first_closed_report()
    {
        var events = Path.Combine(fixture.CopilotHome, "session-state", Id, "events.jsonl");
        Fixture.Append(events, Copilot.User("go", 5), Copilot.TurnStart(6), Copilot.ToolStart("q1", "ask_user", new { message = "Which?" }, 7), Copilot.TurnEnd(8));
        var closed = DateTimeOffset.UtcNow.AddYears(1);
        (bool, DateTimeOffset)? open = null;
        source.KeeperFormOpen = (_, _) => open;
        await source.RefreshAsync();
        Assert.Equal(SessionStatus.Waiting, source.Get(Id)!.Status);
        open = (false, closed);
        await source.KeeperQuestionChangedAsync(Id);
        Assert.Equal((SessionStatus.Idle, (DateTimeOffset?)closed), (source.Get(Id)!.Status, source.Get(Id)!.StatusSince));
        // #10017 CCR: Idle counts the ended turn, though the Waiting build it overlays did not.
        Assert.Equal(1, source.Get(Id)!.Activity.TurnCount);
        open = (false, closed.AddMinutes(1));
        await source.KeeperQuestionChangedAsync(Id);
        Assert.Equal((SessionStatus.Idle, (DateTimeOffset?)closed), (source.Get(Id)!.Status, source.Get(Id)!.StatusSince));
    }

    // #10017 Q37: a form closed mid-turn shows the turn Working, then Idle from when that turn ended, not from the close.
    [Fact]
    public async Task A_headless_form_closed_mid_turn_is_idle_since_its_turn_ended()
    {
        var events = Path.Combine(fixture.CopilotHome, "session-state", Id, "events.jsonl");
        Fixture.Append(events, Copilot.User("go", 5), Copilot.TurnStart(6), Copilot.ToolStart("q1", "ask_user", new { message = "Which?" }, 7));
        source.KeeperFormOpen = (_, _) => (false, Fixture.T0.AddSeconds(8));
        await source.RefreshAsync();
        Assert.Equal(SessionStatus.Working, source.Get(Id)!.Status);
        Fixture.Append(events, Copilot.TurnEnd(20));
        await source.RefreshAsync();
        Assert.Equal((SessionStatus.Idle, (DateTimeOffset?)Fixture.T0.AddSeconds(20)), (source.Get(Id)!.Status, source.Get(Id)!.StatusSince));
    }

    // #10017 CCR: a form its keeper reports closed sets only that form aside; a delegate's approval still pending is listed, and needs a person.
    [Fact]
    public async Task A_headless_form_its_keeper_reports_closed_leaves_a_delegates_pending_approval_listed()
    {
        var events = Path.Combine(fixture.CopilotHome, "session-state", Id, "events.jsonl");
        Fixture.Append(events, Copilot.User("delegate it", 1), Copilot.TurnStart(1), Copilot.Assistant("", 1, tools: ["t1"]),
            Copilot.ToolStart("t1", "task", new { name = "helper", description = "Help out", mode = "background", prompt = "Do the thing" }, 1),
            Copilot.SubagentStarted("t1", "a1", 1), Copilot.ToolDone("t1", 1), Copilot.User("Do the thing", 1, "a1"), Copilot.TurnStart(1, "a1"),
            Copilot.Assistant("Started it.", 2), Copilot.TurnEnd(2),
            Copilot.User("ask me", 10), Copilot.ToolStart("own", "ask_user", new { message = "Which?" }, 10),
            Copilot.ToolStart("c9", "powershell", new { command = "gh pr checks" }, 11, "a1"), Copilot.Permission("r1", "c9", Copilot.Prompts["commands"], 11));
        source.KeeperFormOpen = (_, question) => question == "own" ? (false, DateTimeOffset.UtcNow.AddYears(1)) : null;
        await source.RefreshAsync();
        var s = source.Get(Id)!;
        Assert.Equal((SessionStatus.Waiting, "a1", "a1"), (s.Status, s.Question?.Agent, s.WaitingOn));
        Assert.Equal(NotificationClass.NeedsYou, s.Class);
    }

    [Fact]
    public async Task A_session_its_Copilot_named_keeps_that_name_as_its_title()
    {
        var dir = Path.Combine(fixture.CopilotHome, "session-state", Id);
        File.AppendAllText(Path.Combine(dir, "workspace.yaml"), "user_named: true\n");
        await source.RefreshAsync();
        var names = new AgentBridge.Host.Fleet.FleetNames(fixture.Root);
        source.FleetTitle = names.HeadlessTitle(_ => true);
        Assert.True(names.TryNameNew(source, Id, "SG Headless Pilot 4"));
        await source.RefreshAsync();
        Assert.Equal(("Served session", "Served session"), (source.Get(Id)!.Title, source.Get(Id)!.NamedTitle));
    }

    [Fact]
    public async Task A_headless_session_whose_background_agent_holds_its_turn_open_reads_working()
    {
        var events = Path.Combine(fixture.CopilotHome, "session-state", Id, "events.jsonl");
        Fixture.Append(events, Copilot.User("delegate it", 5), Copilot.TurnStart(6), Copilot.Assistant("", 7, tools: ["t1"]),
            Copilot.ToolStart("t1", "task", new { name = "helper", description = "Help out", mode = "background" }, 7),
            Copilot.SubagentStarted("t1", "a1", 7), Copilot.ToolDone("t1", 8), Copilot.TurnEnd(8), Copilot.TurnStart(9),
            Copilot.User("the task prompt", 9, "a1"), Copilot.TurnStart(9, "a1"), Copilot.Assistant("Started it.", 10), Copilot.TurnEnd(11));
        var owned = false;
        source.Headless = _ => owned;
        await source.RefreshAsync();
        Assert.Equal((SessionStatus.Idle, 1), (source.Get(Id)!.Status, source.Get(Id)!.Activity.Background!.Agents));
        owned = true;
        await source.RefreshAsync();
        var s = source.Get(Id)!;
        Assert.Equal(SessionStatus.Working, s.Status);
        Assert.Equal(s.TurnStartedAt ?? s.StatusSince, s.StatusSince);
        owned = false;
        await source.RefreshAsync();
        Assert.Equal(SessionStatus.Idle, source.Get(Id)!.Status);
    }

    [Theory]
    [InlineData(CallerKind.App)]
    [InlineData(CallerKind.HostCli)]
    public async Task Fleet_names_are_person_set_host_state_not_session_titles(CallerKind kind)
    {
        callers.Current = new FixedCallerGuard(new Caller(kind, "person at the machine"));
        Assert.False(File.Exists(PathToNames));
        Assert.Null(await PublishedNameAsync());
        var result = await CallAsync(new { id = Id, name = "  SG Quality Lead  " });
        Assert.Equal("absent", result.GetProperty("duplicateStatus").GetString());
        Assert.Equal("SG Quality Lead", result.GetProperty("name").GetString());
        Assert.Equal("SG Quality Lead", await PublishedNameAsync());
        Assert.Equal("SG Quality Lead", Saved()[Id]);
        Assert.Equal("Served session", source.Get(Id)!.Title);
        Assert.DoesNotContain("Served session", File.ReadAllText(PathToNames), StringComparison.Ordinal);
        await CallAsync(new { id = Id, name = " " });
        Assert.Empty(Saved());
        Assert.Null(await PublishedNameAsync());
    }

    [Theory]
    [InlineData(CallerKind.Agent)]
    [InlineData(CallerKind.Other)]
    public async Task Fleet_name_changes_refuse_agents_and_untraced_callers_without_writing(CallerKind kind)
    {
        callers.Current = new FixedCallerGuard(new Caller(kind, "unapproved caller"));
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => CallAsync(new { id = Id, name = "SG Quality Lead" }));
        Assert.Contains("only the app or host command line", refused.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(PathToNames));
        Assert.Equal(0, roster.Reads);
    }

    [Fact]
    public async Task Fleet_name_changes_recheck_the_caller_on_an_already_open_pipe()
    {
        await CallAsync(new { id = Id, name = "Original" });
        callers.Current = new FreshAgentCaller();
        await Assert.ThrowsAsync<InvalidOperationException>(() => CallAsync(new { id = Id, name = "Replacement" }));
        Assert.Equal("Original", Saved()[Id]);
    }

    [Theory]
    [InlineData("SG_Quality.+()- 123", true)]
    [InlineData("A", true)]
    [InlineData("bad|name", false)]
    [InlineData("bad<name>", false)]
    [InlineData("bad\nname", false)]
    [InlineData("bad\tname", false)]
    [InlineData("caf\u00e9", false)]
    [InlineData("bad/name", false)]
    public async Task Fleet_name_filter_accepts_only_the_documented_ASCII_characters(string name, bool valid)
    {
        if (valid)
        {
            var result = await CallAsync(new { id = Id, name });
            Assert.Equal(name, result.GetProperty("name").GetString());
        }
        else
        {
            var refused = await Assert.ThrowsAsync<ArgumentException>(() => CallAsync(new { id = Id, name }));
            Assert.Contains("1 to 64", refused.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(PathToNames));
        }
    }

    [Theory]
    [InlineData(64)]
    [InlineData(65)]
    public async Task Fleet_name_filter_enforces_the_trimmed_length(int length)
    {
        var name = new string('A', length);
        if (length == 64) { await CallAsync(new { id = Id, name = " " + name + " " }); }
        else
        {
            var refused = await Assert.ThrowsAsync<ArgumentException>(() => CallAsync(new { id = Id, name }));
            Assert.Contains("1 to 64", refused.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("""{"name":"SG Quality Lead"}""", "needs an id and name")]
    [InlineData("""{"id":"missing","name":"SG Quality Lead"}""", "session is not listed")]
    [InlineData("""{"id":"$id","name":null}""", "needs an id and name")]
    [InlineData("""{"id":"$id","name":7}""", "needs an id and name")]
    public async Task Fleet_name_changes_refuse_missing_sessions_and_malformed_requests(string json, string reason)
    {
        var data = JsonSerializer.Deserialize<JsonElement>(json.Replace("$id", Id, StringComparison.Ordinal));
        var refused = await Assert.ThrowsAsync<ArgumentException>(() => CallAsync(data));
        Assert.Contains(reason, refused.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(PathToNames));
    }

    [Fact]
    public async Task Fleet_names_survive_a_host_restart_without_renaming_other_sessions()
    {
        await CallAsync(new { id = Id, name = "Original" });
        const string other = "99999999-9999-4999-8999-999999999999";
        fixture.CopilotSession(other, 101, name: "Another title");
        fixture.Processes.Run(AgentKind.Copilot, 101);
        await source.RefreshAsync();
        service = MakeService();
        await CallAsync(new { id = other, name = "Other" });
        Assert.Equal("Original", Saved()[Id]);
        Assert.Equal("Other", Saved()[other]);
        Assert.Equal(2, Saved().Count);
    }

    [Fact]
    public void App_config_edits_preserve_the_unknown_launch_name_off_switch()
    {
        var path = Path.Combine(fixture.Root, HostSettings.FileName);
        File.WriteAllText(path, """{"version":1,"fleetNames":{"launchRule":"off","future":true},"future":{"keep":7}}""");
        HostConfigFile.Patch(fixture.Root, remoteApproval: false, name: "Fixture", remoteFolderTrust: false);
        using var saved = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal("off", saved.RootElement.GetProperty("fleetNames").GetProperty("launchRule").GetString());
        Assert.True(saved.RootElement.GetProperty("fleetNames").GetProperty("future").GetBoolean());
        Assert.Equal(7, saved.RootElement.GetProperty("future").GetProperty("keep").GetInt32());
    }

    [Fact]
    public async Task Unreadable_host_name_state_is_not_treated_as_an_empty_store()
    {
        await CallAsync(new { id = Id, name = "Original" });
        File.WriteAllText(PathToNames, "{broken");
        Assert.Throws<JsonException>(() => MakeService());
        Assert.Equal("{broken", File.ReadAllText(PathToNames));
    }

    sealed class Callers : ICallerGuard
    {
        public ICallerGuard Current { get; set; } = new FixedCallerGuard(new Caller(CallerKind.App, "app"));
        public Caller Classify(IProtocolChannel channel, bool fresh = false) => Current.Classify(channel, fresh);
    }
    sealed class FreshAgentCaller : ICallerGuard
    {
        public Caller Classify(IProtocolChannel channel, bool fresh = false) =>
            new(fresh ? CallerKind.Agent : CallerKind.App, "caller now inside a session");
    }
    sealed class Channel : IProtocolChannel
    {
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "local";
        public bool IsOpen => true;
        public TaskCompletionSource Closing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Closed => Closing.Task;
        readonly System.Threading.Channels.Channel<Session> sessions = System.Threading.Channels.Channel.CreateUnbounded<Session>();
        // Every session event is queued, and an upsert from before a change can still be ahead of it (#7736): skip to the
        // expected title, failing if it does not arrive in 10 s.
        public async Task ReadSession(string? title)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var last = "(no event)";
            try { while ((last = (await sessions.Reader.ReadAsync(timeout.Token)).DisplayTitle) != title) { } }
            catch (OperationCanceledException) { Assert.Fail($"no session event titled {title ?? "(none)"} in 10 s; the last was {last ?? "(none)"}"); }
        }
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default)
        {
            if (data is Session session) { sessions.Writer.TryWrite(session); }
            return Task.FromResult(0L);
        }
    }
}
