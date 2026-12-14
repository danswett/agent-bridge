using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Inbox.Launch;
using AgentBridge.Inbox.Store;
using AgentBridge.Transport;
using Xunit;

// L1a-2b (inbox-contract §6, §7.6, r-t): the keeper.register pipe op. The keeper is the pipe client; its pid and start time, read by the host
// from the pipe, are its identity, never anything it says. Dark while agents.headless.copilot is off, and the refusal names that setting.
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

    [Fact]
    public async Task Keeper_session_is_dark_while_headless_is_off_and_takes_exactly_a_request_and_a_session()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await Spawned();
        var off = new KeeperSessionOp(() => false, () => launch, _ => Keeper).Handle(new Chan(), Named(request));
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

    static readonly KeeperHostDetails Details = new("acct", @"C:\store", @"C:\tools\copilot.exe");
    static KeeperRegisterOp Op(Func<bool> enabled, Func<KeeperRegistration?> registration, Func<AgentBridge.Transport.IProtocolChannel, KeeperProcess?> client) =>
        new(enabled, registration, client, () => Details);

    // Eng's L5 condition 3: a keeper of another protocol version is refused, and the ack tells the keeper the host's non-secret details.
    [Fact]
    public async Task Another_keeper_version_is_refused_and_the_ack_carries_the_hosts_details()
    {
        var (registration, nonce) = await Spawned();
        var old = await Op(() => true, () => registration, _ => Keeper).HandleAsync(new Chan(), Body(request, nonce, KeeperRegisterOp.Version + 1));
        Assert.Equal(("refused", "version"), (Of(old, "result"), Of(old, "reason")));
        Assert.Null(store!.Launch(request)!.Keeper);

        var ack = JsonSerializer.SerializeToElement(await Op(() => true, () => registration, _ => Keeper).HandleAsync(new Chan(), Body(request, nonce)));
        Assert.Equal(("registered", "acct", @"C:\store", @"C:\tools\copilot.exe"), (ack.GetProperty("result").GetString(),
            ack.GetProperty("account").GetString(), ack.GetProperty("store").GetString(), ack.GetProperty("copilot").GetString()));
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
        var (registration, nonce) = await Spawned();
        var recorded = new List<Guid>();
        var other = new KeeperRegisterOp(() => true, () => registration, _ => Keeper with { Pid = 4343 }, () => Details, (r, _) => recorded.Add(r));
        await other.HandleAsync(new Chan(), Body(request, nonce));
        Assert.Empty(recorded);

        var op = new KeeperRegisterOp(() => true, () => registration, _ => Keeper, () => Details, (r, _) => recorded.Add(r));
        await op.HandleAsync(new Chan(), Body(request, nonce));
        Assert.Equal([request], recorded);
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

    [Fact]
    public async Task While_headless_is_off_the_refusal_names_the_setting_and_nothing_registers()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (registration, nonce) = await Spawned();
        var off = await Op(() => false, () => registration, _ => Keeper).HandleAsync(new Chan(), Body(request, nonce));
        var uncomposed = await Op(() => true, () => null, _ => Keeper).HandleAsync(new Chan(), Body(request, nonce));

        Assert.Equal(("refused", KeeperRegisterOp.HeadlessOff), (Of(off, "result"), Of(off, "reason")));
        Assert.Contains("agents.headless.copilot", Of(off, "message"));
        Assert.Equal(("refused", "unavailable"), (Of(uncomposed, "result"), Of(uncomposed, "reason")));
        Assert.Null(store!.Launch(request)!.Keeper);
    }

    public static TheoryData<string> NotARegistration => new()
    {
        "{}",
        """{"request":"not-a-guid","nonce":"0f3c8a51-2e64-4a8f-a2f1-6b7e9c4d2a90"}""",
        """{"request":"6d1f1a2e-0b55-4c55-9f0e-7d0c7a9b4e11"}""",
        """{"request":"6d1f1a2e-0b55-4c55-9f0e-7d0c7a9b4e11","nonce":"0f3c8a51-2e64-4a8f-a2f1-6b7e9c4d2a90","version":1,"keeper":"4242:1"}""",
        """{"request":"6d1f1a2e-0b55-4c55-9f0e-7d0c7a9b4e11","nonce":"0f3c8a51-2e64-4a8f-a2f1-6b7e9c4d2a90"}""",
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
    [InlineData("""{"agents":{}}""", false)]
    public void The_setting_is_off_unless_stated_true(string config, bool on)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, HostSettings.FileName), config);
        var (policy, problem) = HostSettings.CurrentAgents(root);
        Assert.Null(problem);
        Assert.Equal(on, policy.HeadlessCopilot);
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
