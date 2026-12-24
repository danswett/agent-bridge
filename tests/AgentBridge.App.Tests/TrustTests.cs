using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

// A launched agent asking whether to trust its folder, on the Launch page (pwa/test/launch.spec.mjs,
// "a folder-trust question"): shown in full, answered with Trust or Quit through the relay with a
// command this app signs, and otherwise left for the machine with why.
[Trait("Category", "Network")]
public sealed class TrustTests : IAsyncLifetime
{
    const string Long = @"C:\Users\dana\repos\a-rather-long-folder-name-that-will-not-fit-on-one-line\and-a-subfolder\web";
    readonly FakeHost localHost = new();
    readonly FakeHost remoteHost = new();
    readonly LockedDispatcher ui = new();
    readonly FleetTests.FakeFleetLink link = new();
    HostConnection local = null!;
    MainViewModel main = null!;
    Fleet fleet = null!;
    volatile IReadOnlyList<TrustQuestion> remoteTrust = [Question()];
    volatile IReadOnlyList<TrustQuestion> localTrust = [];
    Func<JsonElement, object> answer = _ => new TrustAnswerResult(TrustAnswerOutcome.Started) { Session = "there-new" };
    string? remoteReadOnly;

    static TrustQuestion Question(bool answerable = true, string? atMachine = null) => new()
    {
        Id = "q-1", Agent = "codex", Kind = AgentKind.Codex, Label = "Codex", Workspace = "there", Folder = Long,
        Root = @"c:\users\dana\repos\a-rather-long-folder-name-that-will-not-fit-on-one-line",
        RootNote = "Note: You’re in a subdirectory of a Git project. Trusting will apply to the repository root:",
        Warning = "Trust this folder? Codex can read, edit, and run files here, subject to your permission settings.",
        AskedAt = Make.T0, Answerable = answerable, AtMachine = atMachine,
    };

    static LaunchOptions Options(string label, IReadOnlyList<TrustQuestion> trust) => new()
    {
        Agents = [new LaunchAgent { Id = "codex", Label = "Codex", Kind = AgentKind.Codex }],
        Workspaces = [new LaunchWorkspace { Label = label, Path = $"/{label}" }],
        Defaults = new LaunchDefaults { Agent = "codex", Workspace = label, Permissions = LaunchProtocol.Ask },
        Trust = trust.Count == 0 ? null : trust,
    };

    public async Task InitializeAsync()
    {
        localHost.Capabilities.Add(LaunchProtocol.Capability);
        localHost.Capabilities.Add(TrustProtocol.Capability);
        localHost.Capabilities.Add(HostOps.LaunchFolder);
        localHost.On(LaunchProtocol.Options, _ => Options("here", localTrust));
        remoteHost.On(LaunchProtocol.Options, _ => Options("there", remoteTrust));
        remoteHost.On(TrustProtocol.Answer, d => answer(d));
        remoteHost.On(Ops.Hello, _ => new HelloResult(1, new MachineInfo("remote-id", "Build server", "windows", "0.1.0") { ReadOnly = remoteReadOnly },
            remoteReadOnly is null
                ? [Capabilities.SessionsRead, Capabilities.SessionsAnswer, LaunchProtocol.Capability, TrustProtocol.Capability]
                : [Capabilities.SessionsRead]));
        localHost.Start();
        remoteHost.Start();
        link.Endpoints["remote-id"] = remoteHost.Endpoint;
        link.Endpoints["host-id"] = localHost.Endpoint;
        local = localHost.Connect(ui);
        await Wait.UntilAsync(() => local.State == LinkState.Connected && local.Status is not null, "this machine's host");
        main = new MainViewModel(Build(Machine.LocalKey, local), new UsageViewModel());
        fleet = new Fleet(link, main, ui, h => Build(h.Id, new HostConnection(ct => link.OpenAsync(h.Id, ct), ui) { RetryDelay = TimeSpan.FromMilliseconds(100), CapabilityRefresh = TimeSpan.FromMilliseconds(200) }));
    }

    Machine Build(string key, HostConnection c) =>
        new(key, c, new CardContext { Deliveries = new Deliveries(c, ui) { RetryDelay = TimeSpan.FromMilliseconds(100) }, Folds = new FoldStore(null), Capabilities = () => c.Capabilities, Host = c });

    public async Task DisposeAsync()
    {
        await fleet.DisposeAsync();
        await local.DisposeAsync();
        await localHost.DisposeAsync();
        await remoteHost.DisposeAsync();
    }

    async Task<(LaunchViewModel Page, TrustCard Card)> OnRemoteAsync()
    {
        link.Set(FleetState.Connected, ("remote-id", "Build server"), ("host-id", "Test PC"));
        var page = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => page.Machines.Count(m => !m.Disabled) == 2, "both machines");
        ui.Post(() => page.SelectedMachine = page.Machines.Single(m => m.Value == "remote-id"));
        await Wait.UntilAsync(() => page.TrustQuestions.Count == 1, "the question");
        return (page, page.TrustQuestions[0]);
    }

    [Fact]
    public async Task A_question_on_another_machine_is_shown_in_full_and_Trust_answers_it_with_a_command_signed_for_it_then_opens_the_session()
    {
        var opened = new List<string>();
        main.OpenRequested += c => opened.Add(c.Id);
        var (page, card) = await OnRemoteAsync();
        Assert.Equal("Codex on Build server is asking whether to trust a folder", card.Title);
        Assert.Equal(Long, card.Folder);
        Assert.Equal((true, Question().Root, Question().RootNote), (card.ShowRoot, card.Root, card.RootNote));
        Assert.Equal(Question().Warning, card.Warning);
        Assert.True(card.CanAnswer);
        Assert.False(card.ShowAtMachine);

        remoteTrust = [];
        ui.Post(card.Trust);

        await Wait.UntilAsync(() => card.State == "started", "started");
        var sent = Assert.Single(remoteHost.Sent(TrustProtocol.Answer));
        Assert.Equal(("q-1", "trust", "trust1"), (sent.GetProperty("question").GetString(), sent.GetProperty("choice").GetString(), sent.GetProperty("command").GetProperty("body").GetString()));
        // Signed by this app for that machine, question and choice, with the request it went as.
        var signed = Assert.Single(link.Trusted);
        Assert.Equal(("remote-id", "q-1", "trust"), (signed.Machine, signed.Question, signed.Choice));
        Assert.Equal(main.MachineOf("remote-id")!.Deliveries.Get("trust:q-1")!.Request, signed.Request);
        Assert.Equal("Trusted. Codex started.", card.StatusText);
        Assert.False(card.CanAnswer);
        // Its card arrives after the outcome, and is opened then.
        await remoteHost.SendAsync(Events.SessionUpsert, Make.Session("there-new", updated: Make.T0.AddMinutes(10)));
        // Only ever missed on Linux CI, and never reproduced elsewhere: what was seen is said, so
        // the next one names its cause (#101).
        await Wait.UntilAsync(() => opened.Contains("there-new"), "the new session's card to open", why: () =>
        {
            var there = main.MachineOf("remote-id");
            var trust = there?.Deliveries.Get("trust:q-1");
            bool listed;
            lock (remoteHost.Sessions) { listed = remoteHost.Sessions.Any(s => s.Id == "there-new"); }
            return $"the link {there?.Host.State}, {there?.Host.Sessions.Snapshots} snapshots begun (complete: {there?.Host.Sessions.Complete}), "
                + $"{remoteHost.Channels.Distinct().Count()} connections to its host; the session listed by its host {listed}, in the app's list {there?.Host.Sessions.Get("there-new") is not null}, "
                + $"a card {main.Sessions.Any(c => c.Id == "there-new")}, opened [{string.Join(", ", opened)}]; the answer {trust?.State} {trust?.Outcome}";
        });
        Assert.True(TestUi.Read(() => main.Selected is { Id: "there-new", WantsFocus: true }));
    }

    // A machine that answers before the press has handed its answer over: the call never waits, so
    // the outcome is in before Submit returns. It used to be dropped then, as the answer it belonged
    // to was not known yet, so the session never opened (#476, on most Linux CI runs).
    [Fact]
    public async Task A_Trust_answered_before_the_press_has_returned_still_opens_the_session_it_started()
    {
        link.Through = (id, ch) => id == "remote-id" ? new AnsweredAtOnce(ch, TrustProtocol.Answer) : ch;
        var opened = new List<string>();
        main.OpenRequested += c => opened.Add(c.Id);
        var (_, card) = await OnRemoteAsync();

        remoteTrust = [];
        ui.Post(card.Trust);

        Assert.Equal("started", TestUi.Read(() => card.State));
        await remoteHost.SendAsync(Events.SessionUpsert, Make.Session("there-new", updated: Make.T0.AddMinutes(10)));
        await Wait.UntilAsync(() => opened.Contains("there-new"), "the new session's card to open");
    }

    // A channel whose answer to atOnce is back before its call returns, as when the host answers faster
    // than the caller gets to wait. Waited for off the UI thread: the call's own continuations would
    // otherwise queue behind this very step.
    sealed class AnsweredAtOnce(IClientChannel inner, string atOnce) : IClientChannel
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
        public Task<(JsonElement Response, long EventsBefore)> RequestOrderedAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null) => inner.RequestOrderedAsync(op, data, timeout, ct, progress);

        public Task<JsonElement> RequestAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null)
        {
            if (op != atOnce) { return inner.RequestAsync(op, data, timeout, ct, progress); }
            try { return Task.FromResult(Task.Run(() => inner.RequestAsync(op, data, timeout, ct, progress)).GetAwaiter().GetResult()); }
            catch (Exception e) { return Task.FromException<JsonElement>(e); }
        }
    }

    [Fact]
    public async Task A_launch_that_starts_on_Trust_clears_its_prompt_and_a_question_it_did_not_meet_leaves_it()
    {
        remoteTrust = [];
        remoteHost.On(LaunchProtocol.Launch, _ =>
        {
            remoteTrust = [Question()];
            return new LaunchResult(LaunchOutcome.Unconfirmed, "Codex started, and is asking whether to trust there") { Trust = Question() };
        });
        link.Set(FleetState.Connected, ("remote-id", "Build server"), ("host-id", "Test PC"));
        var page = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => page.Machines.Count(m => !m.Disabled) == 2, "both machines");
        ui.Post(() => page.SelectedMachine = page.Machines.Single(m => m.Value == "remote-id"));
        await Wait.UntilAsync(() => page.CanLaunch, "the form");
        var suggested = TestUi.Read(() => page.FleetName);
        Assert.NotEqual("", suggested);
        ui.Post(() => { page.Prompt = "fix the build"; page.FleetName = "SG Trusted"; });
        ui.Post(page.Launch);
        await Wait.UntilAsync(() => page.TrustQuestions.Count == 1 && page.TrustQuestions[0].CanAnswer, "the question");

        remoteTrust = [];
        ui.Post(page.TrustQuestions[0].Trust);
        await Wait.UntilAsync(() => page.TrustQuestions.Count == 0 || page.TrustQuestions[0].State == "started", "started");
        await Wait.UntilAsync(() => page.Prompt == "" && page.FleetName == suggested, "the prompt and the name it went with cleared, the name for a fresh suggestion");
        // The launch's own status too, though Codex's session had no id to follow (#122).
        Assert.Equal(("started", "Session started."), (page.State, page.StatusText));

        // A question asked at the machine, answered here: what is being written stays.
        remoteTrust = [Question() with { Id = "q-2" }];
        answer = _ => new TrustAnswerResult(TrustAnswerOutcome.Started) { Session = "there-2" };
        ui.Post(() => page.Prompt = "add tests");
        await page.RefreshAsync();
        await Wait.UntilAsync(() => page.TrustQuestions.Any(q => q.Id == "q-2" && q.CanAnswer), "the other question");
        ui.Post(page.TrustQuestions.Single(q => q.Id == "q-2").Trust);
        await Wait.UntilAsync(() => page.TrustQuestions.Single(q => q.Id == "q-2").State == "started", "it started");
        Assert.Equal("add tests", page.Prompt);
    }

    [Fact]
    public async Task A_launch_pressed_again_and_busy_on_the_same_question_still_clears_the_prompt_the_first_one_sent()
    {
        remoteTrust = [];
        var launches = 0;
        remoteHost.On(LaunchProtocol.Launch, _ =>
        {
            remoteTrust = [Question()];
            return Interlocked.Increment(ref launches) == 1
                ? new LaunchResult(LaunchOutcome.Unconfirmed, "Codex started, and is asking whether to trust there") { Trust = Question() }
                : new LaunchResult(LaunchOutcome.Busy, "Codex in there is waiting for a person to answer whether to trust that folder") { Trust = Question() };
        });
        link.Set(FleetState.Connected, ("remote-id", "Build server"), ("host-id", "Test PC"));
        var page = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => page.Machines.Count(m => !m.Disabled) == 2, "both machines");
        ui.Post(() => page.SelectedMachine = page.Machines.Single(m => m.Value == "remote-id"));
        await Wait.UntilAsync(() => page.CanLaunch, "the form");
        ui.Post(() => page.Prompt = "fix the build");
        ui.Post(page.Launch);
        await Wait.UntilAsync(() => page.TrustQuestions.Count == 1 && page.TrustQuestions[0].CanAnswer, "the question");
        ui.Post(page.Launch);
        await Wait.UntilAsync(() => page.State == "busy", "busy");

        var card = page.TrustQuestions[0];
        remoteTrust = [];
        ui.Post(card.Trust);
        await Wait.UntilAsync(() => card.State == "started", "started");
        await Wait.UntilAsync(() => page.Prompt == "", "the prompt cleared");
    }

    [Fact]
    public async Task Trusting_the_question_a_busy_launch_names_leaves_the_prompt_it_did_not_send()
    {
        remoteTrust = [];
        remoteHost.On(LaunchProtocol.Launch, _ =>
        {
            remoteTrust = [Question()];
            return new LaunchResult(LaunchOutcome.Busy, "Codex in there is waiting for a person to answer whether to trust that folder") { Trust = Question() };
        });
        link.Set(FleetState.Connected, ("remote-id", "Build server"), ("host-id", "Test PC"));
        var page = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => page.Machines.Count(m => !m.Disabled) == 2, "both machines");
        ui.Post(() => page.SelectedMachine = page.Machines.Single(m => m.Value == "remote-id"));
        await Wait.UntilAsync(() => page.CanLaunch, "the form");
        ui.Post(() => page.Prompt = "fix the build");
        ui.Post(page.Launch);
        await Wait.UntilAsync(() => page.State == "busy" && page.TrustQuestions.Count == 1 && page.TrustQuestions[0].CanAnswer, "the question");

        var card = page.TrustQuestions[0];
        remoteTrust = [];
        ui.Post(card.Trust);
        await Wait.UntilAsync(() => card.State == "started", "started");
        // The answer reloads the page in the same turn; what the reload leads to is done once it is.
        await Wait.UntilAsync(() => page.CanReload, "the reload after the answer");
        Assert.Equal("fix the build", page.Prompt);
    }

    // Engineering's review of #891: launch A's question stays listed after its busy ends, and
    // launch B into the same folder asks one of its own. Answering A says nothing about B: B is
    // still not confirmed, and still followed until its own session registers.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Answering_another_launchs_question_about_the_same_folder_leaves_this_launch_followed(bool trust)
    {
        var a = Question();
        var b = Question() with { Id = "q-2", AskedAt = Make.T0.AddMinutes(3) };
        remoteTrust = [a];
        remoteHost.On(LaunchProtocol.Launch, _ =>
        {
            remoteTrust = [a, b];
            return new LaunchResult(LaunchOutcome.Unconfirmed, "Codex started, and is asking whether to trust there") { Session = "b-1", Trust = b };
        });
        answer = _ => trust
            ? new TrustAnswerResult(TrustAnswerOutcome.Started) { Session = "a-1" }
            : new TrustAnswerResult(TrustAnswerOutcome.Declined, "Codex was not trusted with there, and closed; nothing was launched");
        link.Set(FleetState.Connected, ("remote-id", "Build server"), ("host-id", "Test PC"));
        var page = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => page.Machines.Count(m => !m.Disabled) == 2, "both machines");
        ui.Post(() => page.SelectedMachine = page.Machines.Single(m => m.Value == "remote-id"));
        await Wait.UntilAsync(() => page.CanLaunch, "the form");
        ui.Post(() => page.Prompt = "fix the build");
        ui.Post(page.Launch);
        await Wait.UntilAsync(() => page.State == "unconfirmed" && page.TrustQuestions.Count == 2 && page.TrustQuestions.All(q => q.CanAnswer), "both questions");

        var card = page.TrustQuestions.Single(q => q.Id == "q-1");
        remoteTrust = [b];
        ui.Post(trust ? card.Trust : card.Quit);
        await Wait.UntilAsync(() => card.State == (trust ? "started" : "declined"), "A answered");
        await Wait.UntilAsync(() => page.CanReload, "the reload after the answer");
        Assert.Equal("unconfirmed", page.State);
        Assert.Equal("fix the build", page.Prompt);

        await remoteHost.SendAsync(Events.SessionUpsert, Make.Session("b-1") with { Agent = AgentKind.Codex });
        await Wait.UntilAsync(() => page.State == "started", "B started once its own session registered");
        Assert.Equal("", page.Prompt);
    }

    // #901: the machine asks the launch's question again under a new id between the launch's
    // outcome and the Trust pressed here. The answer is still that launch's, so its prompt goes:
    // left in the box, it invited a second press and a second session.
    [Fact]
    public async Task Trusting_a_followed_launchs_question_asked_again_under_a_new_id_clears_its_prompt()
    {
        var page = await LaunchAskedAgainAsync(session: "s-1");
        Assert.Equal("unconfirmed", page.State);
        answer = _ => new TrustAnswerResult(TrustAnswerOutcome.Started) { Session = "s-1" };

        var card = page.TrustQuestions.Single();
        remoteTrust = [];
        ui.Post(card.Trust);
        await Wait.UntilAsync(() => card.State == "started", "started");
        await Wait.UntilAsync(() => page.State == "started", "the launch started");
        Assert.Equal(("Session started.", ""), (page.StatusText, page.Prompt));
    }

    [Fact]
    public async Task Trusting_an_unfollowed_launchs_question_asked_again_under_a_new_id_clears_its_prompt()
    {
        var page = await LaunchAskedAgainAsync(session: null);
        var card = page.TrustQuestions.Single();
        remoteTrust = [];
        ui.Post(card.Trust);
        await Wait.UntilAsync(() => card.State == "started", "started");
        await Wait.UntilAsync(() => page.State == "started", "the launch started");
        Assert.Equal(("Session started.", ""), (page.StatusText, page.Prompt));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("s-1")]
    public async Task Trusting_a_previous_launch_keeps_the_tick_for_the_next_launch(string? session)
    {
        remoteHost.On(LaunchProtocol.Options, _ => Options("there", remoteTrust) with
        {
            AgentLaunch = true,
            Agents = [new LaunchAgent { Id = "copilot", Label = "Copilot", Kind = AgentKind.Copilot }],
            Defaults = new LaunchDefaults { Agent = "copilot", Workspace = "there", Permissions = LaunchProtocol.Ask },
        });
        var page = await LaunchAskedAgainAsync(session);
        await Wait.UntilAsync(() => page.State == "unconfirmed", "the initial outcome");
        ui.Post(() => page.MayStartAgents = true);
        var card = page.TrustQuestions.Single();
        remoteTrust = [];
        ui.Post(card.Trust);
        await Wait.UntilAsync(() => page.State == "started", "the previous launch started");
        Assert.True(page.MayStartAgents);
        ui.Post(() => { page.Prompt = "next"; page.Launch(); });
        await Wait.UntilAsync(() => remoteHost.Sent(LaunchProtocol.Launch).Count == 2, "the next launch");
        Assert.Equal(AgentProtocol.ScopeReadReplyLaunch, remoteHost.Sent(LaunchProtocol.Launch)[1].GetProperty("agentScope").GetString());
    }

    // A launch whose outcome names q-1, by the time the machine is listed again asked as q-1b:
    // the same folder, agent and time asked.
    async Task<LaunchViewModel> LaunchAskedAgainAsync(string? session)
    {
        remoteTrust = [];
        remoteHost.On(LaunchProtocol.Launch, _ =>
        {
            remoteTrust = [Question() with { Id = "q-1b" }];
            return new LaunchResult(LaunchOutcome.Unconfirmed, "Codex started, and is asking whether to trust there") { Session = session, Trust = Question() };
        });
        link.Set(FleetState.Connected, ("remote-id", "Build server"), ("host-id", "Test PC"));
        var page = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => page.Machines.Count(m => !m.Disabled) == 2, "both machines");
        ui.Post(() => page.SelectedMachine = page.Machines.Single(m => m.Value == "remote-id"));
        await Wait.UntilAsync(() => page.CanLaunch, "the form");
        ui.Post(() => page.Prompt = "fix the build");
        ui.Post(page.Launch);
        await Wait.UntilAsync(() => page.TrustQuestions is [{ Id: "q-1b", CanAnswer: true }], "the question asked again");
        return page;
    }

    [Fact]
    public async Task Quit_says_the_agent_was_not_trusted_and_closed()
    {
        answer = _ => new TrustAnswerResult(TrustAnswerOutcome.Declined, "Codex was not trusted with there, and closed; nothing was launched");
        var (_, card) = await OnRemoteAsync();
        ui.Post(card.Quit);
        await Wait.UntilAsync(() => card.State == "declined", "declined");
        Assert.Equal("quit", Assert.Single(remoteHost.Sent(TrustProtocol.Answer)).GetProperty("choice").GetString());
        Assert.Equal("Not trusted. Codex was not trusted with there, and closed; nothing was launched.", card.StatusText);
    }

    [Fact]
    public async Task Where_the_machine_does_not_allow_it_the_question_says_to_answer_at_the_machine_and_offers_no_buttons()
    {
        const string why = "Answer at the machine. To answer from your devices, turn on \"Answer folder-trust questions from my devices\" in the Agent Bridge app's Settings on that machine.";
        remoteTrust = [Question(answerable: false, atMachine: why)];
        var (_, card) = await OnRemoteAsync();
        Assert.Equal(why, card.AtMachine);
        Assert.False(card.CanAnswer);
        // Only this machine's setting can be changed from here.
        Assert.False(card.ShowAllowHere);
        Assert.Equal(Long, card.Folder);
    }

    [Fact]
    public async Task An_answer_whose_effect_was_not_seen_says_to_answer_at_the_machine_and_is_never_offered_again()
    {
        answer = _ => new TrustAnswerResult(TrustAnswerOutcome.Unconfirmed, "Not confirmed: answer at the machine. The question is still in Codex's window.");
        var (page, card) = await OnRemoteAsync();
        ui.Post(card.Trust);
        await Wait.UntilAsync(() => card.State == "unconfirmed", "unconfirmed");
        Assert.Equal("Not confirmed: answer at the machine. The question is still in Codex's window.", card.StatusText);
        Assert.False(card.CanAnswer);

        // The machine still lists it as answerable: from here it is not offered again.
        await page.RefreshAsync();
        Assert.False(page.TrustQuestions.Single().CanAnswer);
        Assert.Single(remoteHost.Sent(TrustProtocol.Answer));
    }

    [Fact]
    public async Task An_error_offers_only_that_same_answer_again_which_the_machine_acts_on_once()
    {
        answer = _ => throw new InvalidOperationException("the worker went away");
        var (_, card) = await OnRemoteAsync();
        ui.Post(card.Trust);
        await Wait.UntilAsync(() => card.ShowResend, "Try again");
        Assert.False(card.CanAnswer);
        Assert.Contains("Build server returned an error", card.StatusText);

        answer = _ => new TrustAnswerResult(TrustAnswerOutcome.Started) { Session = "there-new" };
        ui.Post(card.Resend);
        await Wait.UntilAsync(() => card.State == "started", "started");
        Assert.Equal(2, remoteHost.Sent(TrustProtocol.Answer).Count);
        // The same request both times: the machine answers a repeat with its first outcome.
        Assert.Single(link.Trusted.Select(t => t.Request).Distinct());
    }

    [Fact]
    public async Task A_refused_answer_to_a_question_that_has_since_gone_is_not_offered_again()
    {
        answer = _ => new TrustAnswerResult(TrustAnswerOutcome.Refused, "that question is no longer waiting: it was answered, or the agent closed");
        var (page, card) = await OnRemoteAsync();
        // Answered at the machine meanwhile: it is no longer listed.
        remoteTrust = [];
        ui.Post(card.Trust);
        await Wait.UntilAsync(() => card.State == "refused", "refused");
        await page.RefreshAsync();

        Assert.False(card.CanAnswer);
        Assert.StartsWith("Not answered: that question is no longer waiting", card.StatusText);
        Assert.Equal("Build server no longer lists this question as waiting.", card.AtMachine);
    }

    [Theory]
    [InlineData("agent-ha-bridge is running for this user", false, "the older bridge is running for this user")]
    [InlineData("agent-ha-bridge is running for this user", true, "the older bridge is running for this user")]
    [InlineData("this is a read-only comparison host (delivery.readOnly in its config); answer at the machine", false, "view-only mode is turned on in this bridge's settings")]
    [InlineData("whether agent-ha-bridge is running for this user could not be checked; answer at the machine", false, "this bridge couldn't check whether the older bridge is running")]
    public async Task The_banner_explains_both_read_only_causes_and_where_approvals_can_still_be_given(string reason, bool legacy, string plain)
    {
        localHost.Status = FakeHost.StatusOf(agentHaBridge: legacy ? reason : null) with { ReadOnly = legacy ? null : reason };
        await localHost.SendAsync(HostOps.StatusEvent, localHost.Status);
        await Wait.UntilAsync(() => main.ReadOnlyWhy is not null, "the read-only banner");

        Assert.StartsWith($"Answering, replying and ending sessions are off: {plain}.", main.Banner);
        Assert.Contains("Home Assistant card or phone notification if available, not in this app.", main.Banner);
        Assert.Contains("Approve at the machine", main.Banner);
        Assert.Contains("Sessions started another way on this machine may need approval there too.", main.Banner);

        localHost.Status = FakeHost.StatusOf();
        await localHost.SendAsync(HostOps.StatusEvent, localHost.Status);
        await Wait.UntilAsync(() => main.ReadOnlyWhy is null, "the machine no longer read-only");
    }

    [Theory]
    [InlineData("agent-ha-bridge is running for this user", "the older bridge is running for this user")]
    [InlineData("this is a read-only comparison host (delivery.readOnly in its config); answer at the machine", "view-only mode is turned on in this bridge's settings")]
    [InlineData("whether agent-ha-bridge is running for this user could not be checked; answer at the machine", "this bridge couldn't check whether the older bridge is running")]
    public async Task A_machine_that_takes_nothing_from_devices_now_is_listed_only_to_show_its_question_read_only(string reason, string plain)
    {
        remoteReadOnly = reason;
        remoteTrust = [Question(answerable: false, atMachine: $"Answer at the machine: {reason}.")];
        var (page, card) = await OnRemoteAsync();
        Assert.Equal("Waiting on Build server", page.Title);
        Assert.False(page.ShowForm);
        Assert.False(page.CanLaunch);
        Assert.StartsWith($"Sessions can't be started on Build server now: {plain}.", page.Note);
        Assert.Contains("Home Assistant card or phone notification if available, not in this app.", page.Note);
        Assert.Contains("Approve at the machine", page.Note);
        Assert.Contains("Sessions started another way on this machine may need approval there too.", page.Note);
        Assert.Equal($"Answer at the machine: {reason}.", card.AtMachine);
        Assert.False(card.CanAnswer);

        // Answered at the machine since: Check again lists it again, and it is gone.
        Assert.True(page.ShowReload);
        Assert.Equal("Check again", page.ReloadText);
        remoteTrust = [];
        await page.RefreshAsync();
        await Wait.UntilAsync(() => page.TrustQuestions.Count == 0, "the question to go");
    }

    [Fact]
    public async Task A_machine_that_takes_launches_again_shows_its_form_again()
    {
        remoteReadOnly = "agent-ha-bridge is running for this user";
        var (page, _) = await OnRemoteAsync();
        Assert.False(page.ShowForm);

        // agent-ha-bridge stopped there: the same machines, but this one launches again.
        remoteReadOnly = null;
        await Wait.UntilAsync(() => page.ShowForm, "the form");
        Assert.Equal("Start a session on Build server", page.Title);
    }

    [Fact]
    public async Task This_machines_question_is_answerable_without_relay_or_pairing()
    {
        localTrust = [Question() with { Workspace = "here" }];
        localHost.On(TrustProtocol.Answer, d => answer(d));
        var page = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => page.TrustQuestions.Count == 1, "the question");
        var card = Assert.Single(page.TrustQuestions);
        Assert.True(card.CanAnswer);
        ui.Post(card.Trust);
        await Wait.UntilAsync(() => card.State == "started", "trusted locally");
        var sent = Assert.Single(localHost.Sent(TrustProtocol.Answer));
        Assert.Equal(("q-1", "trust"), (sent.GetProperty("question").GetString(), sent.GetProperty("choice").GetString()));
        Assert.True(Guid.TryParse(sent.GetProperty("request").GetString(), out _));
        Assert.False(sent.TryGetProperty("command", out _));
        Assert.Empty(link.Trusted);
    }

    [Theory]
    [InlineData(true, "started")]
    [InlineData(false, "waiting")]
    public async Task An_older_hosts_loopback_requires_a_signed_answer(bool signing, string outcome)
    {
        link.TrustSigning = signing;
        localHost.Capabilities.Remove(TrustProtocol.Capability);
        await localHost.SendAsync(Events.HelloChanged, new { });
        await Wait.UntilAsync(() => !local.Can(TrustProtocol.Capability), "the older pipe capabilities");
        localTrust = [Question() with { Workspace = "here" }];
        link.Endpoints["host-id"] = remoteHost.Endpoint;
        link.Set(FleetState.Connected, ("host-id", "Test PC"));
        var page = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => page.TrustQuestions is [{ CanAnswer: true }], "the loopback question");
        var card = Assert.Single(page.TrustQuestions);
        ui.Post(card.Trust);
        await Wait.UntilAsync(() => card.State == outcome, "the answer outcome");
        Assert.Empty(localHost.Sent(TrustProtocol.Answer));
        if (signing)
        {
            Assert.True(Assert.Single(remoteHost.Sent(TrustProtocol.Answer)).TryGetProperty("command", out _));
            Assert.Equal(("host-id", "q-1", "trust"), (link.Trusted[0].Machine, link.Trusted[0].Question, link.Trusted[0].Choice));
        }
        else { Assert.Empty(remoteHost.Sent(TrustProtocol.Answer)); Assert.Contains("connection", card.StatusText); }
    }

    [Fact]
    public async Task A_launch_waiting_at_a_question_names_the_machine_and_when_it_was_asking_and_offers_nothing_to_press()
    {
        var at = Make.T0.AddMinutes(30);
        remoteTrust = [Question() with { WasAskingAt = at }];
        var (_, card) = await OnRemoteAsync();
        Assert.Equal("Codex is waiting at a question: answer at the machine Build server", card.Title);
        Assert.Equal($"It was asking at {TimeZoneInfo.ConvertTime(at, main.Time.LocalTimeZone):t}. Its window is no longer read, so it can't be answered from here.", card.AtMachine);
        Assert.False(card.CanAnswer);
        Assert.False(card.ShowAllowHere);
    }

    [Fact]
    public async Task A_launch_waiting_at_a_question_on_this_machine_does_not_offer_to_allow_answers_from_here()
    {
        var live = Question(answerable: false, atMachine: "Answer at the machine.") with { Workspace = "here" };
        localTrust = [live, live with { Id = "q-2", WasAskingAt = Make.T0 }];
        localHost.On(HostOps.Settings, _ => new SettingsResult(new HostSettingsView(true, RemoteFolderTrust: true), false));
        var page = LaunchPage.Open(main, ui);

        await Wait.UntilAsync(() => page.TrustQuestions.Count == 2 && page.TrustQuestions[0].ShowAllowHere, "Allow answering from this app");

        Assert.False(page.TrustQuestions[1].ShowAllowHere);
    }

    [Fact]
    public async Task This_machines_question_is_never_answered_over_the_pipe_and_can_be_allowed_from_here()
    {
        // As the pipe lists it: never answerable there.
        localTrust = [Question(answerable: false, atMachine: "Answer at the machine, or from a phone, browser or Windows app through the relay.") with { Workspace = "here" }];
        localHost.On(HostOps.Settings, _ => new SettingsResult(new HostSettingsView(true, RemoteFolderTrust: true), false));
        var page = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => page.TrustQuestions.Count == 1, "the question");
        var card = page.TrustQuestions[0];
        Assert.False(card.CanAnswer);
        Assert.StartsWith("Answer at the machine", card.AtMachine);

        // A person at this machine allows it, with this app approved: the trusted local caller.
        await Wait.UntilAsync(() => card.ShowAllowHere, "Allow answering from this app");
        await card.AllowHereAsync();

        var sent = Assert.Single(localHost.Sent(HostOps.Settings));
        Assert.True(sent.GetProperty("remoteFolderTrust").GetBoolean());
        Assert.Equal(["a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1"], sent.GetProperty("remoteFolderTrustDevices").EnumerateArray().Select(e => e.GetString()));
        Assert.Empty(localHost.Sent(TrustProtocol.Answer));
    }

    [Fact]
    public async Task Allowing_it_here_adds_this_app_to_the_list_the_host_has_now_not_one_from_before_a_device_was_revoked()
    {
        const string phone = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2", me = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1";
        localTrust = [Question(answerable: false, atMachine: "Answer at the machine.") with { Workspace = "here" }];
        localHost.Status = FakeHost.StatusOf() with { Settings = new HostSettingsView(true, RemoteFolderTrust: true, RemoteFolderTrustDevices: [phone]) };
        await localHost.SendAsync(HostOps.StatusEvent, localHost.Status);
        // Held before going on: events are pumped apart from replies, so a reply sent after this
        // event can be read first, and the status checked below was then still the old one.
        await Wait.UntilAsync(() => local.Status?.Settings.RemoteFolderTrustDevices is [phone], "the status listing the phone");
        // The host saves each change; its status event is not sent.
        localHost.On(HostOps.Settings, d =>
        {
            var saved = localHost.Status.Settings with
            {
                RemoteFolderTrust = d.TryGetProperty("remoteFolderTrust", out var on) ? on.GetBoolean() : localHost.Status.Settings.RemoteFolderTrust,
                RemoteFolderTrustDevices = d.TryGetProperty("remoteFolderTrustDevices", out var l) ? [.. l.EnumerateArray().Select(e => e.GetString()!)] : localHost.Status.Settings.RemoteFolderTrustDevices,
            };
            localHost.Status = localHost.Status with { Settings = saved };
            return new SettingsResult(saved, false);
        });
        var page = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => page.TrustQuestions.Count == 1 && page.TrustQuestions[0].ShowAllowHere, "Allow answering from this app");

        // The phone revoked on the Settings page, which edits through the same editor; the status
        // this app holds still lists it.
        await TrustEditor.For(local).EditAsync(_ => new SettingsRequest(RemoteFolderTrustDevices: []));
        Assert.Equal([phone], local.Status!.Settings.RemoteFolderTrustDevices!);
        await page.TrustQuestions[0].AllowHereAsync();

        var sent = localHost.Sent(HostOps.Settings);
        Assert.Equal(2, sent.Count);
        Assert.Equal([me], sent[1].GetProperty("remoteFolderTrustDevices").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task A_question_a_launch_returned_counts_only_until_the_listing_after_it_says_whether_it_still_waits()
    {
        remoteTrust = [];
        remoteHost.On(LaunchProtocol.Launch, _ => new LaunchResult(LaunchOutcome.Busy, "Codex in there is waiting for a person to answer whether to trust that folder") { Trust = Question() });
        link.Set(FleetState.Connected, ("remote-id", "Build server"), ("host-id", "Test PC"));
        var page = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => page.Machines.Count(m => !m.Disabled) == 2, "both machines");
        ui.Post(() => page.SelectedMachine = page.Machines.Single(m => m.Value == "remote-id"));
        await Wait.UntilAsync(() => page.CanLaunch, "the form");
        ui.Post(() => page.Prompt = "fix the build");

        ui.Post(page.Launch);
        await Wait.UntilAsync(() => page.State == "busy", "busy");

        // Listed again after the outcome: answered at the machine meanwhile, so it is gone, never
        // offered from the outcome alone.
        await Wait.UntilAsync(() => remoteHost.Sent(LaunchProtocol.Options).Count >= 2 && page.TrustQuestions.Count == 0, "the question to go");
        Assert.Empty(remoteHost.Sent(TrustProtocol.Answer));
    }

    [Fact]
    public async Task A_busy_launch_here_naming_a_question_lists_it_through_the_relay_so_Trust_is_offered_without_a_reload()
    {
        link.Set(FleetState.Connected, ("host-id", "Test PC"));
        // As the pipe gives it: never answerable there.
        localHost.On(LaunchProtocol.Launch, _ => new LaunchResult(LaunchOutcome.Busy, "Codex in here is waiting for a person to answer whether to trust that folder")
        {
            Trust = Question(answerable: false, atMachine: "Answer at the machine, or from a phone, browser or Windows app through the relay.") with { Workspace = "here" },
        });
        localHost.On(TrustProtocol.Answer, d => answer(d));
        var page = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => page.CanLaunch, "the form");
        Assert.Empty(page.TrustQuestions);
        localTrust = [Question() with { Workspace = "here" }];
        ui.Post(() => page.Prompt = "fix the build");

        ui.Post(page.Launch);

        await Wait.UntilAsync(() => page.State == "busy" && page.TrustQuestions.Count == 1 && page.TrustQuestions[0].CanAnswer, "Trust offered");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task This_machines_question_uses_the_local_app_route_even_when_the_relay_is_connected(bool remember)
    {
        localTrust = [Question() with { Workspace = "here", Kind = AgentKind.Copilot }];
        localHost.On(TrustProtocol.Answer, d => answer(d));
        link.Set(FleetState.Connected, ("host-id", "Test PC"));
        var page = LaunchPage.Open(main, ui);
        await Wait.UntilAsync(() => page.TrustQuestions.Count == 1 && page.TrustQuestions[0].CanAnswer, "an answerable question");

        ui.Post(() => { if (remember) { page.TrustQuestions[0].Remember(); } else { page.TrustQuestions[0].Trust(); } });

        await Wait.UntilAsync(() => page.TrustQuestions[0].State == "started", "started");
        Assert.Empty(link.Trusted);
        Assert.Equal("q-1", Assert.Single(localHost.Sent(TrustProtocol.Answer)).GetProperty("question").GetString());
        Assert.Equal(remember ? "remember" : "trust", Assert.Single(localHost.Sent(TrustProtocol.Answer)).GetProperty("choice").GetString());
    }
}
