using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Inbox.Keeper;
using AgentBridge.Inbox.Launch;
using AgentBridge.Inbox.Store;
using AgentBridge.Local;
using AgentBridge.Transport;
using Xunit;

// L1a-2b (inbox-contract §6, §7.6, r-t): the keeper.register pipe op. The keeper is the pipe client; its pid and start time, read by the host
// from the pipe, are its identity, never anything it says. The switch admits new launches only: an admitted keeper registers while it is off.
public sealed class KeeperRegisterOpTests : IDisposable
{
    readonly string root = Path.Combine(AppContext.BaseDirectory, "keeper-register-op-tests", Guid.NewGuid().ToString("N"));
    readonly DateTimeOffset now = new(2026, 12, 13, 17, 0, 0, TimeSpan.Zero);
    readonly Guid request = Guid.NewGuid();
    static readonly KeeperProcess Keeper = new(4242, new DateTimeOffset(2026, 12, 13, 16, 59, 0, TimeSpan.Zero));
    InboxStore? store;

    public void Dispose()
    {
        store?.Dispose();
        if (Directory.Exists(root)) { Directory.Delete(root, true); }
    }

    HeadlessLaunch launch = null!;

    // A host that spawned Keeper for this request; the nonce is the one its launch row holds.
    async Task<(KeeperRegistration Registration, Guid Nonce)> Spawned()
    {
        store = InboxStore.Open(root, "acct", () => now);
        var spawner = new KeeperSpawner((_, _, _) => Task.FromResult(Keeper));
        launch = new HeadlessLaunch(store, spawner, () => now);
        await launch.LaunchAsync(request);
        return (new KeeperRegistration(launch, spawner, store), store.Launch(request)!.Nonce);
    }

    const string Session = "6c3f8d2e-1b4a-4f5e-9a7b-2d1c0e9f8a76";
    static JsonElement Named(Guid request, string session = Session) => JsonSerializer.SerializeToElement(new { request = request.ToString("D"), session });

    // keeper.session (L3): only the registered keeper of the request, as the pipe shows it, names the session; it is then inbox-owned.
    [Fact]
    public async Task The_registered_keeper_names_its_session_and_any_other_process_is_refused()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (registration, nonce) = await Spawned();
        await Op(() => true, () => registration, _ => Keeper).HandleAsync(new Chan(), Body(request, nonce));

        var other = new KeeperSessionOp(() => true, () => launch, _ => Keeper with { Pid = 4343 }).Handle(new Chan(), Named(request));
        var unread = new KeeperSessionOp(() => true, () => launch, _ => null).Handle(new Chan(), Named(request));
        Assert.Equal(("refused", "wrong-keeper"), (Of(other, "result"), Of(other, "reason")));
        Assert.Equal(("refused", KeeperRegistration.NotSpawned), (Of(unread, "result"), Of(unread, "reason")));
        Assert.Equal(InputOwner.Legacy, store!.OwnerOf(Session));

        Assert.Equal("committed", Of(new KeeperSessionOp(() => true, () => launch, _ => Keeper).Handle(new Chan(), Named(request)), "result"));
        Assert.Equal(InputOwner.Inbox, store.OwnerOf(Session));
    }

    // H2 (Eng ruling, Dec 14): a keeper naming a second, different session is refused, and its launch's agent credential is revoked.
    [Fact]
    public async Task A_keeper_naming_another_session_is_refused_and_its_launch_loses_its_credential()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (registration, nonce) = await Spawned();
        await Op(() => true, () => registration, _ => Keeper).HandleAsync(new Chan(), Body(request, nonce));
        var revoked = new List<(Guid, string)>();
        var op = new KeeperSessionOp(() => true, () => launch, _ => Keeper, refusedNaming: (r, why) => revoked.Add((r, why)));

        Assert.Equal("committed", Of(op.Handle(new Chan(), Named(request)), "result"));
        Assert.Equal("committed", Of(op.Handle(new Chan(), Named(request)), "result"));
        Assert.Empty(revoked);
        var second = op.Handle(new Chan(), Named(request, "0e7a2b1c-3d4f-4a5b-8c6d-7e8f9a0b1c2d"));
        Assert.Equal(("refused", KeeperSessionOp.SessionNamed), (Of(second, "result"), Of(second, "reason")));
        Assert.Equal([(request, KeeperSessionOp.SessionNamed)], revoked);
    }

    // keeper.question (headless ask_user Q3): only the keeper that named the session says what form it asks, and its epoch and turn.
    [Fact]
    public async Task Only_the_sessions_keeper_reports_its_open_form_and_the_host_keeps_its_epoch_and_turn()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (registration, nonce) = await Spawned();
        await Op(() => true, () => registration, _ => Keeper).HandleAsync(new Chan(), Body(request, nonce));
        var (question, epoch) = (Guid.NewGuid(), Guid.NewGuid());
        JsonElement Asked(string session = Session) => JsonSerializer.SerializeToElement(new
        { request = request.ToString("D"), session, question = question.ToString("D"), epoch = epoch.ToString("D"), turn = "acp-turn-1" });
        var questions = new KeeperQuestions();

        var unnamed = new KeeperQuestionOp(() => launch, questions, _ => Keeper).Handle(new Chan(), Asked());
        Assert.Equal(("refused", "wrong-keeper"), (Of(unnamed, "result"), Of(unnamed, "reason")));
        new KeeperSessionOp(() => true, () => launch, _ => Keeper).Handle(new Chan(), Named(request));
        var other = new KeeperQuestionOp(() => launch, questions, _ => Keeper with { Pid = 4343 }).Handle(new Chan(), Asked());
        var otherSession = new KeeperQuestionOp(() => launch, questions, _ => Keeper).Handle(new Chan(), Asked("0e7a2b1c-3d4f-4a5b-8c6d-7e8f9a0b1c2d"));
        var extra = new KeeperQuestionOp(() => launch, questions, _ => Keeper).Handle(new Chan(), JsonSerializer.SerializeToElement(new
        { request = request.ToString("D"), session = Session, question = question.ToString("D"), epoch = epoch.ToString("D"), turn = "t", more = 1 }));
        Assert.Equal(("refused", "wrong-keeper"), (Of(other, "result"), Of(other, "reason")));
        Assert.Equal(("refused", "wrong-keeper"), (Of(otherSession, "result"), Of(otherSession, "reason")));
        Assert.Equal(("refused", "bad-argument"), (Of(extra, "result"), Of(extra, "reason")));
        Assert.Null(questions.Find(Session, question));

        Assert.Equal("recorded", Of(new KeeperQuestionOp(() => launch, questions, _ => Keeper).Handle(new Chan(), Asked()), "result"));
        Assert.Equal(new KeeperQuestions.Asked(epoch, "acp-turn-1"), questions.Find(Session, question));
    }

    [Fact]
    public void The_hosts_open_forms_are_bounded_oldest_first_and_a_form_reported_again_is_replaced()
    {
        var questions = new KeeperQuestions();
        var first = Guid.NewGuid();
        questions.Open("s", first, Guid.NewGuid(), "t1");
        var epoch = Guid.NewGuid();
        questions.Open("s", first, epoch, "t2");
        Assert.Equal(new KeeperQuestions.Asked(epoch, "t2"), questions.Find("s", first));
        for (var i = 0; i < KeeperQuestions.Capacity; i++) { questions.Open("s", Guid.NewGuid(), epoch, "t"); }
        Assert.Null(questions.Find("s", first));
    }

    [Fact]
    public async Task Keeper_session_takes_exactly_a_request_and_a_session_and_refuses_naming_the_setting_before_it_is_composed()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await Spawned();
        var off = new KeeperSessionOp(() => false, () => null, _ => Keeper).Handle(new Chan(), Named(request));
        var uncomposed = new KeeperSessionOp(() => true, () => null, _ => Keeper).Handle(new Chan(), Named(request));
        var extra = new KeeperSessionOp(() => true, () => launch, _ => Keeper).Handle(new Chan(),
            JsonSerializer.SerializeToElement(new { request = request.ToString("D"), session = Session, keeper = "4242:1" }));

        Assert.Equal(("refused", KeeperRegisterOp.HeadlessOff), (Of(off, "result"), Of(off, "reason")));
        Assert.Equal(("refused", "unavailable"), (Of(uncomposed, "result"), Of(uncomposed, "reason")));
        Assert.Equal(("refused", "bad-argument"), (Of(extra, "result"), Of(extra, "reason")));
        Assert.Equal(InputOwner.Legacy, store!.OwnerOf(Session));
    }

    static JsonElement Body(Guid request, Guid nonce, int version = KeeperRegisterOp.Version) =>
        JsonSerializer.SerializeToElement(new { request = request.ToString("D"), nonce = nonce.ToString("D"), version });

    static JsonElement Raised(Guid request, string? code) => code is null
        ? JsonSerializer.SerializeToElement(new { request = request.ToString("D") })
        : JsonSerializer.SerializeToElement(new { request = request.ToString("D"), code });

    // keeper.attention (#7646 PR 2): only the keeper that named the session raises its Error attention, in the host's words; none clears it.
    [Fact]
    public async Task Only_the_keeper_that_named_the_session_raises_its_attention_and_no_code_clears_it()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (registration, nonce) = await Spawned();
        await Op(() => true, () => registration, _ => Keeper).HandleAsync(new Chan(), Body(request, nonce));
        var attentions = new KeeperAttentions(new Microsoft.Extensions.Time.Testing.FakeTimeProvider(now));
        var changed = new List<string>();
        attentions.Changed = changed.Add;
        var op = new KeeperAttentionOp(() => launch, attentions, _ => Keeper);
        var chan = new Chan();

        var early = op.Handle(chan, Raised(request, "acp-prompt-failed"));
        Assert.Equal(("refused", "not-named"), (Of(early, "result"), Of(early, "reason")));
        Assert.Equal("committed", Of(new KeeperSessionOp(() => true, () => launch, _ => Keeper).Handle(chan, Named(request)), "result"));
        var other = new KeeperAttentionOp(() => launch, attentions, _ => Keeper with { Pid = 4343 }).Handle(chan, Raised(request, "acp-prompt-failed"));
        var unknown = op.Handle(chan, Raised(request, "Execution failed: GenericFailure"));
        var extra = op.Handle(chan, JsonSerializer.SerializeToElement(new { request = request.ToString("D"), code = "acp-prompt-failed", session = Session }));
        var uncomposed = new KeeperAttentionOp(() => null, attentions, _ => Keeper).Handle(chan, Raised(request, "acp-prompt-failed"));
        Assert.Equal(("refused", "not-named"), (Of(other, "result"), Of(other, "reason")));
        Assert.Equal(("refused", "bad-argument"), (Of(unknown, "result"), Of(unknown, "reason")));
        Assert.Equal(("refused", "bad-argument"), (Of(extra, "result"), Of(extra, "reason")));
        Assert.Equal(("refused", "unavailable"), (Of(uncomposed, "result"), Of(uncomposed, "reason")));
        Assert.Null(attentions.Get(Session));

        Assert.Equal("recorded", Of(op.Handle(chan, Raised(request, "acp-prompt-failed")), "result"));
        var failed = attentions.Get(Session)!;
        Assert.Equal((AgentBridge.Protocol.AttentionKind.Error, "keeper:acp-prompt-failed", now), (failed.Kind, failed.Code, failed.Since));
        Assert.DoesNotContain("GenericFailure", failed.Message);
        Assert.Equal("recorded", Of(op.Handle(chan, Raised(request, "acp-prompt-failed")), "result"));
        Assert.Same(failed, attentions.Get(Session));
        Assert.Equal("recorded", Of(op.Handle(chan, Raised(request, "acp-prompt-stalled")), "result"));
        Assert.Equal("keeper:acp-prompt-stalled", attentions.Get(Session)!.Code);
        Assert.Equal("recorded", Of(op.Handle(chan, Raised(request, null)), "result"));
        Assert.Null(attentions.Get(Session));
        Assert.Equal([Session, Session, Session], changed);

        // A session no longer inbox-owned (ended, or back at the console) takes none, as keeper.session names none for it.
        Assert.Null(store!.SetOwner(Session, InputOwner.Inbox, InputOwner.Legacy));
        var released = op.Handle(chan, Raised(request, "acp-prompt-failed"));
        Assert.Equal(("refused", "session-released"), (Of(released, "result"), Of(released, "reason")));
        Assert.Null(attentions.Get(Session));
    }

    // A keeper gone takes its attention with it; the close of a connection it replaced does not clear what the new one raised.
    [Fact]
    public async Task A_keepers_attention_goes_when_the_connection_that_raised_it_closes()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (registration, nonce) = await Spawned();
        await Op(() => true, () => registration, _ => Keeper).HandleAsync(new Chan(), Body(request, nonce));
        Assert.Equal("committed", Of(new KeeperSessionOp(() => true, () => launch, _ => Keeper).Handle(new Chan(), Named(request)), "result"));
        var attentions = new KeeperAttentions();
        var changed = new List<string>();
        attentions.Changed = changed.Add;
        var op = new KeeperAttentionOp(() => launch, attentions, _ => Keeper);
        var (first, second) = (new Closable(), new Closable());

        op.Handle(first, Raised(request, "acp-prompt-stalled"));
        op.Handle(second, Raised(request, "acp-prompt-stalled"));
        first.Close();
        Assert.Equal("keeper:acp-prompt-stalled", attentions.Get(Session)?.Code);
        second.Close();
        Assert.Null(attentions.Get(Session));
        Assert.Equal([Session, Session], changed);
    }

    sealed class Closable : IProtocolChannel
    {
        // Continuations run inline, so a close is seen before Close returns.
        readonly TaskCompletionSource closed = new();
        public void Close() => closed.SetResult();
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "fixture";
        public bool IsOpen => !closed.Task.IsCompleted;
        public Task Closed => closed.Task;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }

    static readonly KeeperHostDetails Details = new("acct", @"C:\store", @"C:\tools\copilot.exe");
    static KeeperRegisterOp Op(Func<bool> enabled, Func<KeeperRegistration?> registration, Func<AgentBridge.Transport.IProtocolChannel, KeeperProcess?> client) =>
        new(enabled, registration, client, () => Details);

    // Eng's L5 condition 3: a keeper of another protocol version is refused, and the ack tells the keeper the host's non-secret details.
    [Fact]
    public async Task Another_keeper_version_is_refused_and_the_ack_carries_the_hosts_details()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (registration, nonce) = await Spawned();
        var old = await Op(() => true, () => registration, _ => Keeper).HandleAsync(new Chan(), Body(request, nonce, KeeperRegisterOp.Version + 1));
        Assert.Equal(("refused", "version"), (Of(old, "result"), Of(old, "reason")));
        Assert.Null(store!.Launch(request)!.Keeper);

        var ack = JsonSerializer.SerializeToElement(await Op(() => true, () => registration, _ => Keeper).HandleAsync(new Chan(), Body(request, nonce)));
        Assert.Equal(("registered", "acct", @"C:\store", @"C:\tools\copilot.exe"), (ack.GetProperty("result").GetString(),
            ack.GetProperty("account").GetString(), ack.GetProperty("store").GetString(), ack.GetProperty("copilot").GetString()));
        // Without a claude the ack is the one it always was.
        Assert.Equal(["result", "account", "store", "copilot", "forms"], ack.EnumerateObject().Select(p => p.Name));

        // CK R2: and a claude only on a host that serves Claude keepers, read back by one as the executable it runs.
        var claude = new KeeperRegisterOp(() => true, () => registration, _ => Keeper, () => Details with { Claude = @"C:\tools\claude.exe" });
        var named = JsonSerializer.SerializeToElement(await claude.HandleAsync(new Chan(), Body(request, nonce)));
        Assert.Equal(["result", "account", "store", "copilot", "forms", "claude"], named.EnumerateObject().Select(p => p.Name));
        Assert.Equal(@"C:\tools\claude.exe", KeeperCommand.ReadAck(named).Host!.Claude);

        // #8542: beside the claude, the slipgates server the host runs now, resolved on each registration (a shim restaged by an
        // update is the one named next); never asked for, and never in the ack, without a claude.
        var shims = new Queue<string>([@"C:\p\runtime\mcp\aa\agent-bridge-mcp.exe", @"C:\p\runtime\mcp\bb\agent-bridge-mcp.exe"]);
        var env = new Dictionary<string, string> { ["AGENT_BRIDGE_ROOT"] = @"C:\", ["AGENT_BRIDGE_PROFILE"] = "p" };
        KeeperMcp Next() => new(shims.Dequeue(), [], env);
        var withMcp = new KeeperRegisterOp(() => true, () => registration, _ => Keeper, () => Details with { Claude = @"C:\tools\claude.exe" }, mcp: Next);
        foreach (var shim in new[] { "aa", "bb" })
        {
            var acked = JsonSerializer.SerializeToElement(await withMcp.HandleAsync(new Chan(), Body(request, nonce)));
            Assert.Equal(["result", "account", "store", "copilot", "forms", "claude", "mcp"], acked.EnumerateObject().Select(p => p.Name));
            Assert.Equal(ClaudePermissions.McpConfig(JsonSerializer.SerializeToElement(new { command = $@"C:\p\runtime\mcp\{shim}\agent-bridge-mcp.exe", args = Array.Empty<string>(), env })), KeeperCommand.ReadAck(acked).Host!.ClaudeMcp);
        }
        var noClaude = JsonSerializer.SerializeToElement(await new KeeperRegisterOp(() => true, () => registration, _ => Keeper, () => Details, mcp: () => throw new InvalidOperationException("asked")).HandleAsync(new Chan(), Body(request, nonce)));
        Assert.Equal(["result", "account", "store", "copilot", "forms"], noClaude.EnumerateObject().Select(p => p.Name));
        Assert.True(ack.GetProperty("forms").GetBoolean());
    }

    // L1: the person's agents.headless.forms, read at each registration, goes on the ack; the keeper protocol version is unchanged.
    [Fact]
    public async Task The_ack_carries_the_persons_forms_switch_without_a_version_bump()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (registration, nonce) = await Spawned();
        var op = new KeeperRegisterOp(() => true, () => registration, _ => Keeper, () => Details, forms: () => false);
        var ack = JsonSerializer.SerializeToElement(await op.HandleAsync(new Chan(), Body(request, nonce)));
        Assert.Equal(("registered", false), (ack.GetProperty("result").GetString(), ack.GetProperty("forms").GetBoolean()));
        Assert.Equal(1, KeeperRegisterOp.Version);
    }

    // #8491 review: with no forms callback, the switch the host details carry goes on the ack.
    [Fact]
    public async Task Without_a_forms_callback_the_ack_carries_the_details_forms_switch()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (registration, nonce) = await Spawned();
        var op = new KeeperRegisterOp(() => true, () => registration, _ => Keeper, () => Details with { Forms = false });
        var ack = JsonSerializer.SerializeToElement(await op.HandleAsync(new Chan(), Body(request, nonce)));
        Assert.Equal(("registered", false), (ack.GetProperty("result").GetString(), ack.GetProperty("forms").GetBoolean()));
    }

    // #7424 (#7313 P3): a keeper from before the version field (a request and a nonce only) is another version, refused as one.
    [Fact]
    public async Task A_keeper_without_a_version_is_refused_as_another_version()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (registration, nonce) = await Spawned();
        var old = await Op(() => true, () => registration, _ => Keeper).HandleAsync(new Chan(),
            JsonSerializer.SerializeToElement(new { request = request.ToString("D"), nonce = nonce.ToString("D") }));
        Assert.Equal(("refused", "version"), (Of(old, "result"), Of(old, "reason")));
        Assert.Null(store!.Launch(request)!.Keeper);
    }

    // #7424 (#7313 P3): a client the host cannot read is refused as one before the host says anything about its own availability.
    [Fact]
    public async Task An_unreadable_client_is_refused_before_the_host_answers_unavailable()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (registration, nonce) = await Spawned();
        var reply = await new KeeperRegisterOp(() => true, () => registration, _ => null, () => null).HandleAsync(new Chan(), Body(request, nonce));
        Assert.Equal(("refused", KeeperRegistration.NotSpawned), (Of(reply, "result"), Of(reply, "reason")));
    }

    // session-adoption.md section 4: the switch admits new launches only. An admitted keeper names its session while it is off, and renames it
    // after a host restart (the store reopened), while the session is still inbox-owned.
    [Fact]
    public async Task With_headless_turned_off_an_admitted_keeper_names_and_renames_its_session_after_a_restart()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (registration, nonce) = await Spawned();
        await Op(() => false, () => registration, _ => Keeper).HandleAsync(new Chan(), Body(request, nonce));
        Assert.Equal("committed", Of(new KeeperSessionOp(() => false, () => launch, _ => Keeper).Handle(new Chan(), Named(request)), "result"));

        store!.Dispose();
        store = InboxStore.Open(root, "acct", () => now);
        var reopened = new HeadlessLaunch(store, new KeeperSpawner((_, _, _) => Task.FromResult(Keeper)), () => now);
        Assert.Equal("committed", Of(new KeeperSessionOp(() => false, () => reopened, _ => Keeper).Handle(new Chan(), Named(request)), "result"));
    }

    // A session whose ownership was released (an end, or a move back to the console) is never re-owned by a late replay, and no other launch
    // names it, so the reverse lookup finds its one launch.
    [Fact]
    public async Task A_released_session_is_neither_replayed_nor_named_by_another_launch()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (registration, nonce) = await Spawned();
        await Op(() => true, () => registration, _ => Keeper).HandleAsync(new Chan(), Body(request, nonce));
        Assert.Equal("committed", Of(new KeeperSessionOp(() => true, () => launch, _ => Keeper).Handle(new Chan(), Named(request)), "result"));
        Assert.Null(store!.SetOwner(Session, InputOwner.Inbox, InputOwner.Legacy));

        var replay = new KeeperSessionOp(() => true, () => launch, _ => Keeper).Handle(new Chan(), Named(request));
        Assert.Equal(("refused", "session-released"), (Of(replay, "result"), Of(replay, "reason")));
        Assert.Equal(InputOwner.Legacy, store.OwnerOf(Session));

        var second = Guid.NewGuid();
        await launch.LaunchAsync(second);
        var other = Keeper with { Pid = 5151 };
        Assert.Null(store.Register(second, store.Launch(second)!.Nonce, other.Identity));
        var taken = new KeeperSessionOp(() => true, () => launch, _ => other).Handle(new Chan(), Named(second));
        Assert.Equal(("refused", "session-named-elsewhere"), (Of(taken, "result"), Of(taken, "reason")));
        Assert.Equal(request, store.LaunchOf(Session));
    }


    static string Of(object reply, string name) => JsonSerializer.SerializeToElement(reply).GetProperty(name).GetString()!;

    [Fact]
    public async Task The_spawned_keeper_is_registered_by_the_identity_the_pipe_shows()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (registration, nonce) = await Spawned();
        var op = Op(() => true, () => registration, _ => Keeper);

        Assert.Equal("registered", Of(await op.HandleAsync(new Chan(), Body(request, nonce)), "result"));
        Assert.Equal(Keeper.Identity, store!.Launch(request)!.Keeper);
    }

    // L4: only an acked registration records the keeper's connection, so the host can end or wake that keeper on it.
    [Fact]
    public async Task Only_an_acked_registration_records_the_keepers_connection()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (registration, nonce) = await Spawned();
        var recorded = new List<Guid>();
        var other = new KeeperRegisterOp(() => true, () => registration, _ => Keeper with { Pid = 4343 }, () => Details, (r, _, _) => recorded.Add(r));
        await other.HandleAsync(new Chan(), Body(request, nonce));
        Assert.Empty(recorded);

        var op = new KeeperRegisterOp(() => true, () => registration, _ => Keeper, () => Details, (r, _, _) => recorded.Add(r));
        await op.HandleAsync(new Chan(), Body(request, nonce));
        Assert.Equal([request], recorded);
    }

    // #8439: the host reads the keeper's release from the keeper's own image, never from what the keeper says, and records it with the
    // connection; a keeper whose image cannot be read still registers, with no release (counted as unknown, never as current).
    [Fact]
    public async Task The_keepers_release_read_from_its_image_is_recorded_with_its_connection()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (registration, nonce) = await Spawned();
        var recorded = new List<string?>();
        var op = new KeeperRegisterOp(() => true, () => registration, _ => Keeper, () => Details, (_, _, r) => recorded.Add(r), release: _ => "0.9.4");
        Assert.Equal("registered", Of(await op.HandleAsync(new Chan(), Body(request, nonce)), "result"));
        var unread = new KeeperRegisterOp(() => true, () => registration, _ => Keeper, () => Details, (_, _, r) => recorded.Add(r), release: _ => null);
        Assert.Equal("registered", Of(await unread.HandleAsync(new Chan(), Body(request, nonce)), "result"));
        Assert.Equal(["0.9.4", null], recorded);
    }

    [Fact]
    public void The_release_is_the_product_version_of_the_pipe_clients_own_image()
    {
        var started = DateTimeOffset.UtcNow;
        var image = Environment.ProcessPath!;
        var expected = System.Diagnostics.FileVersionInfo.GetVersionInfo(image).ProductVersion?.Split('+')[0];
        PipePeer Peer(PeerProcess[] chain) => new(4242, "me", false, "x.exe") { Ancestry = new(chain, true) };

        Assert.Equal(expected, KeeperRegisterOp.PipeRelease(Peer([new(4242, started, image)])));
        Assert.Null(KeeperRegisterOp.PipeRelease(Peer([new(100, started, image), new(4242, started, image)])));
        Assert.Null(KeeperRegisterOp.PipeRelease(Peer([new(4242, started, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".exe"))])));
        Assert.Null(KeeperRegisterOp.PipeRelease(Peer([new(4242, started, null)])));
        Assert.Null(KeeperRegisterOp.PipeRelease((PipePeer?)null));
        // #8649 (Q17 on #8618): ProcessChain falls back to the bare image name when the full path cannot be read; a name that is not fully
        // qualified is never read against the host's working directory. A copy under it keeps the name relative when the image is on another drive.
        var under = Directory.CreateDirectory(Path.Combine(Environment.CurrentDirectory, Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            File.Copy(image, Path.Combine(under, Path.GetFileName(image)));
            var relative = Path.GetRelativePath(Environment.CurrentDirectory, Path.Combine(under, Path.GetFileName(image)));
            Assert.False(Path.IsPathFullyQualified(relative));
            Assert.Null(KeeperRegisterOp.PipeRelease(Peer([new(4242, started, relative)])));
        }
        finally { Directory.Delete(under, true); }
        Assert.Null(KeeperRegisterOp.PipeRelease(Peer([new(4242, started, Path.GetFileName(image))])));
    }

    // #8439 item 3: registration accepts a range of keeper versions; below the oldest accepted or above this host's is refused as another version.
    [Fact]
    public async Task Keeper_versions_from_the_oldest_accepted_to_this_hosts_register_and_others_are_refused()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (registration, nonce) = await Spawned();
        Assert.InRange(KeeperRegisterOp.MinAccepted, 1, KeeperRegisterOp.Version);
        var below = await Op(() => true, () => registration, _ => Keeper).HandleAsync(new Chan(), Body(request, nonce, KeeperRegisterOp.MinAccepted - 1));
        Assert.Equal(("refused", "version"), (Of(below, "result"), Of(below, "reason")));
        Assert.Contains($"{KeeperRegisterOp.MinAccepted} to {KeeperRegisterOp.Version}", Of(below, "message"));
        Assert.Equal("registered", Of(await Op(() => true, () => registration, _ => Keeper).HandleAsync(new Chan(), Body(request, nonce, KeeperRegisterOp.MinAccepted)), "result"));
    }

    [Fact]
    public async Task Another_process_or_an_unreadable_client_is_refused()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (registration, nonce) = await Spawned();

        var other = await Op(() => true, () => registration, _ => Keeper with { Pid = 4343 }).HandleAsync(new Chan(), Body(request, nonce));
        var unread = await Op(() => true, () => registration, _ => null).HandleAsync(new Chan(), Body(request, nonce));

        Assert.Equal(("refused", KeeperRegistration.NotSpawned), (Of(other, "result"), Of(other, "reason")));
        Assert.Equal(("refused", KeeperRegistration.NotSpawned), (Of(unread, "result"), Of(unread, "reason")));
        Assert.Null(store!.Launch(request)!.Keeper);
    }

    // session-adoption.md section 4: turning the switch off refuses new launches only. A keeper spawned before that registers, and the same
    // keeper replaying its ack after a host restart (a fresh registration over the reopened store, which never spawned it) is acked again.
    [Fact]
    public async Task With_headless_turned_off_an_admitted_keeper_still_registers_and_replays_its_ack_after_a_restart()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (registration, nonce) = await Spawned();
        var off = await Op(() => false, () => registration, _ => Keeper).HandleAsync(new Chan(), Body(request, nonce));
        Assert.Equal("registered", Of(off, "result"));

        store!.Dispose();
        store = InboxStore.Open(root, "acct", () => now);
        var restarted = new KeeperSpawner((_, _, _) => Task.FromResult(Keeper));
        var again = new KeeperRegistration(new HeadlessLaunch(store, restarted, () => now), restarted, store);
        var replay = await Op(() => false, () => again, _ => Keeper).HandleAsync(new Chan(), Body(request, nonce));
        var other = await Op(() => false, () => again, _ => Keeper with { StartedAt = Keeper.StartedAt.AddSeconds(1) }).HandleAsync(new Chan(), Body(request, nonce));
        Assert.Equal("registered", Of(replay, "result"));
        Assert.Equal(("refused", KeeperRegistration.NotSpawned), (Of(other, "result"), Of(other, "reason")));
    }

    [Fact]
    public async Task Before_the_path_is_composed_the_refusal_names_the_setting_while_it_is_off()
    {
        var off = await Op(() => false, () => null, _ => Keeper).HandleAsync(new Chan(), Body(request, Guid.NewGuid()));
        var uncomposed = await Op(() => true, () => null, _ => Keeper).HandleAsync(new Chan(), Body(request, Guid.NewGuid()));

        Assert.Equal(("refused", KeeperRegisterOp.HeadlessOff), (Of(off, "result"), Of(off, "reason")));
        Assert.Contains("agents.headless.copilot", Of(off, "message"));
        Assert.Equal(("refused", "unavailable"), (Of(uncomposed, "result"), Of(uncomposed, "reason")));
    }

    // The keeper is the pipe client itself: the first in its ancestry and the pid the pipe reported, with a start time; never an ancestor.
    [Theory]
    [InlineData("self", true)]
    [InlineData("ancestor-first", false)]
    [InlineData("no-start", false)]
    [InlineData("empty", false)]
    [InlineData("no-pid", false)]
    public void The_keeper_is_the_pipe_client_itself_never_an_ancestor(string chain, bool read)
    {
        var started = new DateTimeOffset(2026, 12, 13, 16, 59, 0, TimeSpan.Zero);
        PeerProcess[] processes = chain switch
        {
            "self" or "no-pid" => [new(4242, started, "agent-bridge-host.exe"), new(100, started, "parent.exe")],
            "ancestor-first" => [new(100, started, "parent.exe"), new(4242, started, "agent-bridge-host.exe")],
            "no-start" => [new(4242, null, "agent-bridge-host.exe")],
            _ => [],
        };
        var peer = new PipePeer(chain == "no-pid" ? 0 : 4242, "me", false, "agent-bridge-host.exe") { Ancestry = new(processes, true) };
        Assert.Equal(read ? new KeeperProcess(4242, started) : null, KeeperRegisterOp.PipeClient(peer));
        Assert.Null(KeeperRegisterOp.PipeClient((PipePeer?)null));
    }

    public static TheoryData<string> NotARegistration => new()
    {
        "{}",
        """{"request":"not-a-guid","nonce":"0f3c8a51-2e64-4a8f-a2f1-6b7e9c4d2a90"}""",
        """{"request":"6d1f1a2e-0b55-4c55-9f0e-7d0c7a9b4e11"}""",
        """{"request":"6d1f1a2e-0b55-4c55-9f0e-7d0c7a9b4e11","nonce":"0f3c8a51-2e64-4a8f-a2f1-6b7e9c4d2a90","version":1,"keeper":"4242:1"}""",
        "[]",
    };

    [Theory, MemberData(nameof(NotARegistration))]
    public async Task Anything_but_a_request_and_a_nonce_is_refused(string body)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (registration, _) = await Spawned();
        var reply = await Op(() => true, () => registration, _ => Keeper).HandleAsync(new Chan(), JsonDocument.Parse(body).RootElement);

        Assert.Equal(("refused", "bad-argument"), (Of(reply, "result"), Of(reply, "reason")));
    }

    [Theory]
    [InlineData("""{"agents":{"headless":{"copilot":true}}}""", true)]
    [InlineData("""{"agents":{"headless":{"copilot":false}}}""", false)]
    [InlineData("""{"agents":{}}""", true)]
    [InlineData("""{"agents":{"restrictions":"on"}}""", false)]
    [InlineData("""{"agents":{"restrictions":"on","enabled":true}}""", true)]
    [InlineData("""{"agents":{"enabled":false}}""", false)]
    [InlineData("""{"agents":{"enabled":false,"headless":{"copilot":true}}}""", true)]
    [InlineData("""{"version":1}""", true)]
    [InlineData("""{"agents":null}""", false)]
    public void The_setting_follows_agents_enabled_unless_stated(string config, bool on)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, HostSettings.FileName), config);
        var (policy, problem) = HostSettings.CurrentAgents(root);
        Assert.Null(problem);
        Assert.Equal(on, policy.HeadlessCopilot);
    }

    [Fact]
    public void A_person_turns_headless_off_and_on_with_config_set_and_it_applies_with_no_restart()
    {
        Directory.CreateDirectory(root);
        var output = new StringWriter();
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "agents.headless.copilot", "false"], root, output, TextWriter.Null));
        Assert.Contains("no restart is needed", output.ToString());
        Assert.False(HostSettings.CurrentAgents(root).Policy.HeadlessCopilot);
        Assert.True(HostSettings.CurrentAgents(root).Policy.Enabled);
        Assert.Equal(0, ConfigCommands.Run(["config", "unset", "agents.headless.copilot"], root, TextWriter.Null, TextWriter.Null));
        Assert.True(HostSettings.CurrentAgents(root) is { Problem: null, Policy.HeadlessCopilot: true });
        Assert.Equal(1, ConfigCommands.Run(["config", "set", "agents.headless.copilot", "yes"], root, TextWriter.Null, TextWriter.Null));
    }

    // L1: agents.headless.forms is on unless the person states false or null, set at the machine only; manage.agents.set (the app's agent
    // switches and every remote press) cannot name it.
    [Theory]
    [InlineData("""{"version":1}""", true)]
    [InlineData("""{"agents":{"headless":{"copilot":true}}}""", true)]
    [InlineData("""{"agents":{"headless":{"forms":false}}}""", false)]
    [InlineData("""{"agents":{"headless":{"forms":"false"}}}""", false)]
    [InlineData("""{"agents":{"headless":{"forms":null}}}""", false)]
    public void Headless_forms_are_on_unless_the_person_states_false(string config, bool on)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, HostSettings.FileName), config);
        Assert.Equal(on, KeeperRegisterOp.FormsOn(HostSettings.CurrentAgents(root)));
    }

    [Fact]
    public void A_person_sets_headless_forms_at_the_machine_and_the_agent_switches_cannot()
    {
        Directory.CreateDirectory(root);
        var output = new StringWriter();
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "agents.headless.forms", "false"], root, output, TextWriter.Null));
        Assert.Contains("no restart is needed", output.ToString());
        Assert.False(KeeperRegisterOp.FormsOn(HostSettings.CurrentAgents(root)));
        Assert.True(HostSettings.CurrentAgents(root).Policy.HeadlessCopilot);
        Assert.Equal(0, ConfigCommands.Run(["config", "unset", "agents.headless.forms"], root, TextWriter.Null, TextWriter.Null));
        Assert.True(KeeperRegisterOp.FormsOn(HostSettings.CurrentAgents(root)));
        Assert.True(ConfigCommands.Writes(["config", "set", "agents.headless.forms", "true"]));
        foreach (var named in new[] { """{"forms":true}""", """{"headlessForms":true}""", """{"headless":{"forms":true}}""" })
        {
            using var args = JsonDocument.Parse(named);
            Assert.Null(ManageAgents.Parse(args.RootElement).Change);
        }
    }

    // FABLE step 9: the host's stuck-turn cancel is on unless stated false (or null), and config set and unset take it.
    [Fact]
    public void The_stuck_turn_cancel_is_on_by_default_and_config_set_and_unset_take_it()
    {
        Directory.CreateDirectory(root);
        Assert.True(HostSettings.CurrentAgents(root).Policy.StuckTurnCancelOn);
        var output = new StringWriter();
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "agents.headless.cancelStuckTurns", "false"], root, output, TextWriter.Null));
        Assert.Contains("no restart is needed", output.ToString());
        Assert.True(HostSettings.CurrentAgents(root) is { Problem: null, Policy.StuckTurnCancelOn: false, Policy.HeadlessCopilot: true });
        Assert.Equal(0, ConfigCommands.Run(["config", "unset", "agents.headless.cancelStuckTurns"], root, TextWriter.Null, TextWriter.Null));
        Assert.True(HostSettings.CurrentAgents(root) is { Problem: null, Policy.StuckTurnCancelOn: true });
        File.WriteAllText(Path.Combine(root, HostSettings.FileName), """{"agents":{"headless":{"cancelStuckTurns":null}}}""");
        Assert.True(HostSettings.CurrentAgents(root) is { Problem: null, Policy.StuckTurnCancelOn: false });
    }

    // agents: null is a person turning agents off; setting the headless key under it must not quietly turn them back on.
    [Fact]
    public void A_config_set_under_agents_stated_null_is_refused_and_agents_stay_off()
    {
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, HostSettings.FileName);
        File.WriteAllText(file, """{"version":1,"agents":null}""");
        Assert.NotEqual(0, ConfigCommands.Run(["config", "set", "agents.headless.copilot", "false"], root, TextWriter.Null, TextWriter.Null));
        Assert.NotEqual(0, ConfigCommands.Run(["config", "unset", "agents.headless.copilot"], root, TextWriter.Null, TextWriter.Null));
        Assert.Equal("""{"version":1,"agents":null}""", File.ReadAllText(file));
        Assert.False(HostSettings.CurrentAgents(root).Policy.Enabled);
    }

    // A malformed headless section is a problem, so the host's gate (Problem: null and true) keeps headless off.
    [Theory]
    [InlineData("""{"agents":{"headless":{"copilot":"true"}}}""")]
    [InlineData("""{"agents":{"headless":{"copilot":1}}}""")]
    [InlineData("""{"agents":{"headless":true}}""")]
    [InlineData("""{"agents":{"headless":{"copilot":true,"gemini":true}}}""")]
    public void A_malformed_headless_setting_is_a_problem_never_on(string config)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, HostSettings.FileName), config);
        var current = HostSettings.CurrentAgents(root);
        Assert.False(current is { Problem: null, Policy.HeadlessCopilot: true });
    }

    sealed class Chan : IProtocolChannel
    {
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "fixture";
        public bool IsOpen => true;
        public Task Closed => Task.Delay(Timeout.Infinite);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }
}
