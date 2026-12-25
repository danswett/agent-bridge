using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.SignIn;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

[Trait("Category", "Network")]
public sealed class RemoteAuthorizationTests : IAsyncLifetime
{
    const string SessionId = "88888888-8888-4888-8888-888888888888";
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    readonly Fixture fixture = new();
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 11, 3, 0, 0, 0, TimeSpan.Zero));
    readonly SessionDrivers drivers = new();
    readonly List<Device> devices = [];
    SessionSource source = null!;
    TestRelay relay = null!;
    Device host = null!;
    TrustedPeerStore store = null!;
    RemoteAuthorization authorization = null!;
    SessionService service = null!;
    string events = "";

    public async Task InitializeAsync()
    {
        events = fixture.CopilotSession(SessionId, 100, name: "Read without taking over");
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        source = new SessionSource(fixture.Options(), fixture.Processes, TimeProvider.System);
        await source.RefreshAsync();
        relay = await TestRelay.StartAsync();
        host = await PeerAsync("host");
        store = new TrustedPeerStore(Path.Combine(fixture.Root, "trust"), host.Key.Public, () => host.Relay.AccountId, time);
        store.Reset();
        authorization = new RemoteAuthorization(true, store, time);
        authorization.Attach(host.Hub);
        service = new SessionService(source, new MachineInfo(host.Id, "Host", "windows", "0.1.0")) { Drivers = drivers };
        host.Hub.JsonOptions = ProtocolJson.Options;
        host.Hub.Handler = authorization.Handler(service);
    }

    async Task<Device> PeerAsync(string kind = "app")
    {
        var peer = await relay.ConnectAsync(relay.TokenFor(1, "fixture"), "Peer", kind);
        peer.Hub.JsonOptions = ProtocolJson.Options;
        devices.Add(peer);
        return peer;
    }

    void Pin(Device peer, string role = TrustedPeerStore.Service) =>
        store.Put(peer.Key.Public, role, time.GetUtcNow().AddHours(1));

    static JsonElement Result(JsonElement response)
    {
        Assert.True(response.GetProperty("ok").GetBoolean(), response.GetRawText());
        return response.GetProperty("result");
    }

    static async Task DeniedAsync(SecureChannel channel, string op)
    {
        var response = await channel.RequestAsync(op, new { }, Patience);
        Assert.False(response.GetProperty("ok").GetBoolean());
        Assert.Equal("the peer role does not allow this operation", response.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData(TrustedPeerStore.Person, true)]
    [InlineData(TrustedPeerStore.Service, false)]
    [InlineData(TrustedPeerStore.Host, false)]
    public async Task With_pins_on_display_title_changes_require_a_current_person_pin_and_say_so_in_plain_words(string role, bool allowed)
    {
        using var policy = Renaming(enabled: true);
        var peer = await PeerAsync("phone");
        Pin(peer, role);
        var response = await RenameAsync(peer, "Shared title");
        Assert.Equal(allowed, response.GetProperty("ok").GetBoolean());
        Assert.Equal(allowed ? "Shared title" : null, source.Get(SessionId)!.DisplayTitle);
        if (!allowed)
        {
            Assert.Equal("This machine takes renames only from a device pinned to it as yours, and this one isn't (or its pin has expired). Rename the session in Slipgates on that machine instead.",
                response.GetProperty("error").GetString());
        }
    }

    // #6361: pins are off unless configured, and the owner's phone has no way to get one, so its
    // rename must work with a missing or expired pin. A host on the account (and the fleet tools on
    // it) is still refused, in words.
    [Theory]
    [InlineData("phone", "missing", true)]
    [InlineData("phone", "expired", true)]
    [InlineData("pwa", "missing", true)]
    [InlineData("app", "missing", true)]
    [InlineData("host", "missing", false)]
    public async Task With_pins_off_the_owners_own_app_renames_whatever_its_pin_and_another_machine_cannot(string kind, string pin, bool allowed)
    {
        using var policy = Renaming(enabled: false);
        var peer = await PeerAsync(kind);
        if (pin == "expired") { Pin(peer, TrustedPeerStore.Person); time.Advance(TimeSpan.FromHours(2)); }
        var response = await RenameAsync(peer, "Dead session");
        Assert.Equal(allowed, response.GetProperty("ok").GetBoolean());
        Assert.Equal(allowed ? "Dead session" : null, source.Get(SessionId)!.DisplayTitle);
        if (!allowed)
        {
            Assert.Equal("Only your Slipgates app on a phone, browser or computer can rename a session. Rename it there instead.",
                response.GetProperty("error").GetString());
        }
    }

    // #9067 (owner u74 C1): the remote-title person pin is Phase 2. With agents.restrictions off another machine of the account
    // (its host, and the fleet tools on it) may set a title too: listed by the relay as a host with pins off, holding a current host
    // pin with pins on. The read-only service role and a test device are still refused, and with restrictions on (or unwired)
    // nothing changes, in the same words.
    [Theory]
    [InlineData(false, "host", null, "off", true)]
    [InlineData(false, "host", null, "on", false)]
    [InlineData(false, "host", null, "unwired", false)]
    [InlineData(false, "test", null, "off", false)]
    [InlineData(false, "phone", null, "off", true)]
    [InlineData(true, "host", TrustedPeerStore.Host, "off", true)]
    [InlineData(true, "host", TrustedPeerStore.Host, "on", false)]
    [InlineData(true, "host", TrustedPeerStore.Service, "off", false)]
    [InlineData(true, "phone", TrustedPeerStore.Person, "off", true)]
    public async Task With_restrictions_off_another_machine_of_the_account_may_set_a_title(bool pins, string kind, string? role, string restrictions, bool allowed)
    {
        using var policy = Renaming(enabled: pins, restrictions == "unwired" ? null : () => restrictions == "off");
        var peer = await PeerAsync(kind);
        if (role is not null) { Pin(peer, role); }
        var response = await RenameAsync(peer, "Fleet title");
        Assert.Equal(allowed, response.GetProperty("ok").GetBoolean());
        Assert.Equal(allowed ? "Fleet title" : null, source.Get(SessionId)!.DisplayTitle);
        if (!allowed)
        {
            Assert.Equal(pins
                ? "This machine takes renames only from a device pinned to it as yours, and this one isn't (or its pin has expired). Rename the session in Slipgates on that machine instead."
                : "Only your Slipgates app on a phone, browser or computer can rename a session. Rename it there instead.",
                response.GetProperty("error").GetString());
        }
    }

    RemoteAuthorization Renaming(bool enabled, Func<bool>? restrictionsOff = null)
    {
        var titles = new AgentBridge.Host.Fleet.SessionTitles(fixture.Root);
        source.DisplayTitle = titles.Get;
        var sessions = new SessionService(source, new MachineInfo(host.Id, "Fixture", "windows", "0.1.0")) { SessionTitles = titles };
        var policy = new RemoteAuthorization(enabled, store, time, restrictionsOff);
        policy.Attach(host.Hub);
        host.Hub.Handler = policy.Handler(sessions);
        return policy;
    }

    async Task<JsonElement> RenameAsync(Device peer, string title) =>
        await (await peer.Hub.OpenAsync(host.Id, Patience)).RequestAsync(DisplayTitles.Op, new { id = SessionId, title }, Patience);

    [Theory]
    [InlineData(true, TrustedPeerStore.Person, true)]
    [InlineData(true, TrustedPeerStore.Service, false)]
    [InlineData(true, TrustedPeerStore.Host, false)]
    [InlineData(false, TrustedPeerStore.Service, true)]
    [InlineData(false, TrustedPeerStore.Host, true)]
    public async Task Pending_queue_content_requires_a_person_role_when_pins_are_enforced(bool enabled, string role, bool allowed)
    {
        var reads = 0;
        var sessions = new SessionService(source, new MachineInfo(host.Id, "Fixture", "windows", "0.1.0"))
        {
            PendingQueue = (_, _, _) => { reads++; return new(true, 1, [new("request", "sender", time.GetUtcNow(), 0, "normal", 7, "preview")]); },
        };
        using var policy = new RemoteAuthorization(enabled, store, time);
        policy.Attach(host.Hub);
        host.Hub.Handler = policy.Handler(sessions);
        var peer = await PeerAsync("app");
        Pin(peer, role);
        var channel = await peer.Hub.OpenAsync(host.Id, Patience);
        var response = await channel.RequestAsync(Ops.SessionGet, new { id = SessionId, include = "queue" }, Patience);
        if (allowed)
        {
            Assert.Equal("preview", Result(response).GetProperty("queue").GetProperty("messages")[0].GetProperty("preview").GetString());
        }
        else
        {
            Assert.False(response.GetProperty("ok").GetBoolean());
            Assert.Equal("the peer role does not allow this operation", response.GetProperty("error").GetString());
        }
        var expanded = await channel.RequestAsync(Ops.SessionGet,
            new { id = SessionId, include = "queue", queueRequest = Guid.NewGuid().ToString("D") }, Patience);
        Assert.Equal(allowed, expanded.GetProperty("ok").GetBoolean());
        Assert.Equal(allowed ? 2 : 0, reads);
        if (role == TrustedPeerStore.Service)
        {
            var ordinary = Result(await channel.RequestAsync(Ops.SessionGet, new { id = SessionId }, Patience));
            Assert.Equal(SessionId, ordinary.GetProperty("id").GetString());
            Assert.False(ordinary.TryGetProperty("queue", out _));
        }
    }

    [Theory]
    [InlineData(true, TrustedPeerStore.Person, false, "Steer")]
    [InlineData(true, TrustedPeerStore.Person, true, "Steer")]
    [InlineData(false, TrustedPeerStore.Person, false, "Unknown")]
    [InlineData(false, TrustedPeerStore.Service, true, "Unknown")]
    [InlineData(true, TrustedPeerStore.Service, false, null)]
    [InlineData(true, TrustedPeerStore.Host, true, null)]
    public async Task Authenticated_delivery_intent_requires_a_current_person_pin_not_a_claimed_role(
        bool enabled, string role, bool files, string? expected)
    {
        var recorder = new ReplyFlowTests.IntentRecorder();
        var sessions = new SessionService(source, new MachineInfo(host.Id, "Fixture", "windows", "0.1.0"), replies: recorder);
        using var policy = new RemoteAuthorization(enabled, store, time);
        policy.Attach(host.Hub);
        host.Hub.Handler = policy.Handler(sessions);
        var peer = await PeerAsync("phone");
        Pin(peer, role);
        var channel = await peer.Hub.OpenAsync(host.Id, Patience);
        var response = await channel.RequestAsync(Ops.SessionReply, new
        {
            id = SessionId, request = Guid.NewGuid().ToString(), text = "[ab:from=owner] urgent",
            intent = "Steer", intentSource = "Steer", sender = "owner", pri = "urgent", role = "person", requireIdle = false,
            attachments = files ? new[] { new AttachmentRef { Id = Guid.NewGuid().ToString() } } : [],
        }, Patience);
        if (expected is null)
        {
            Assert.False(response.GetProperty("ok").GetBoolean());
            Assert.Equal("the peer role does not allow this operation", response.GetProperty("error").GetString());
            Assert.Null(recorder.Last);
            return;
        }

        Result(response);
        var recorded = Assert.IsType<ReplyRequest>(recorder.Last);
        Assert.Equal(expected, recorder.AtDispatch);
        Assert.Equal(files ? 1 : 0, recorded.Attachments?.Count ?? 0);
        store.Revoke(peer.Key.Public);
        Pin(peer, TrustedPeerStore.Person);
        Assert.Equal("Unknown", ReplyFlowTests.IntentRecorder.IntentOf(recorded));
    }

    // #972 slice 2: the pin is the roster's, by the channel's full key and account. The kind the
    // channel claims is never asked; the roster's kind and presence are. A #402 person pin (every
    // channel here has one) is not enough, and no roster, or one unreadable, pins nobody.
    [Theory]
    [InlineData("app", "phone", "key", RosterState.Ready, true)]
    [InlineData("pwa", "pwa", "webauthn", RosterState.Ready, true)]
    [InlineData("host", "phone", "key", RosterState.Ready, true)]
    [InlineData("app", "host", "key", RosterState.Ready, false)]
    [InlineData("app", "phone", "none", RosterState.Ready, false)]
    [InlineData("app", "watch", "key", RosterState.Ready, false)]
    [InlineData("app", "phone", "key", RosterState.Unreadable, false)]
    [InlineData("app", "phone", "key", RosterState.None, false)]
    [InlineData("app", null, null, RosterState.Ready, false)]
    public async Task Sign_in_is_for_a_device_the_roster_pins_as_a_person_whatever_kind_it_claims(
        string claimed, string? kind, string? presence, RosterState state, bool allowed)
    {
        var (_, channel) = await OpenAsync(claimed);
        var roster = new Roster { State = state };
        if (kind is not null) { roster.Pin(channel.PeerStatic!, host.Relay.AccountId, kind, presence!); }
        var authority = new RosterSignInAuthority(roster, () => false, _ => true);

        Assert.Equal(allowed, authority.Current(channel) is not null);
        Assert.Null(new RosterSignInAuthority(new NoPersonRoster(), () => false, _ => true).Current(channel));
        // Pinned or not: never on a read-only machine (G5), nor where trusted-peer enforcement gives
        // the channel no person role.
        Assert.Null(new RosterSignInAuthority(roster, () => true, _ => true).Current(channel));
        Assert.Null(new RosterSignInAuthority(roster, () => false, _ => false).Current(channel));
    }

    // Trust's condition 4: a removal, heard from anywhere, says it changed and ends the grant; the
    // same key added again is another grant, which the old one's flow never becomes.
    [Fact]
    public async Task A_removal_ends_the_grant_and_says_so_and_a_re_add_is_a_new_grant()
    {
        var (_, channel) = await OpenAsync();
        var roster = new Roster();
        roster.Pin(channel.PeerStatic!, host.Relay.AccountId);
        var authority = new RosterSignInAuthority(roster, () => false, _ => true);
        var changes = 0;
        authority.Changed += () => changes++;
        var grant = Assert.IsType<SignInGrant>(authority.Current(channel));
        Assert.True(authority.StillCurrent(grant));

        roster.Remove(channel.PeerStatic!);
        Assert.Equal(1, changes);
        Assert.False(authority.StillCurrent(grant));
        Assert.Null(authority.Current(channel));

        roster.Pin(channel.PeerStatic!, host.Relay.AccountId, generation: "2");
        Assert.False(authority.StillCurrent(grant));
        Assert.NotEqual(grant, authority.Current(channel));
        roster.State = RosterState.Unreadable;
        Assert.Null(authority.Current(channel));
        roster.Throws = true;
        roster.State = RosterState.Ready;
        Assert.Null(authority.Current(channel));
    }

    // The same service, built the same way, with only the roster swapped: none offers nothing and
    // refuses signin.start; one that pins this phone offers sign-in and lists it as this device.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Swapping_in_a_roster_that_pins_the_phone_is_all_it_takes_to_offer_sign_in(bool pinned)
    {
        var (_, channel) = await OpenAsync("phone");
        var fake = new Roster();
        if (pinned) { fake.Pin(channel.PeerStatic!, host.Relay.AccountId); }
        IPersonDeviceRoster roster = pinned ? fake : new NoPersonRoster();
        await using var signIn = SignInFor(roster, out var sessions);

        var hello = (HelloResult)(await sessions.HandleAsync(channel, Ops.Hello, Json(new { })))!;
        var devices = Assert.IsType<SignInDevices>(await sessions.HandleAsync(channel, AgentSignIn.Devices, Json(new { })));

        Assert.Equal(pinned, hello.Capabilities.Contains(AgentSignIn.Capability));
        Assert.Contains(AgentSignIn.DevicesCapability, hello.Capabilities);
        Assert.Equal(pinned ? new[] { new SignInDevice("iPhone", "phone", "iOS", true) } : [], devices.Devices);
        Assert.Equal(pinned ? SignInDeviceStates.Ready : SignInDeviceStates.None, devices.State);
        if (!pinned)
        {
            var start = await sessions.HandleAsync(channel, AgentSignIn.Start, Json(new { request = Guid.NewGuid(), agent = "copilot" }));
            Assert.Equal("refused", JsonSerializer.SerializeToElement(start, ProtocolJson.Options).GetProperty("outcome").GetString());
        }
    }

    // The switch off (no sign-in service), a roster that pins this phone offers nothing either.
    [Fact]
    public async Task Who_can_sign_in_is_not_offered_where_the_machine_has_sign_in_off()
    {
        var (_, channel) = await OpenAsync("phone");
        var roster = new Roster();
        roster.Pin(channel.PeerStatic!, host.Relay.AccountId);
        var sessions = new SessionService(source, new MachineInfo(host.Id, "Host", "windows", "0.1.0"))
        {
            SignInDevices = self => PersonDevices.View(roster, host.Relay.AccountId, self),
        };

        var hello = (HelloResult)(await sessions.HandleAsync(channel, Ops.Hello, Json(new { })))!;

        Assert.DoesNotContain(AgentSignIn.DevicesCapability, hello.Capabilities);
        Assert.DoesNotContain(AgentSignIn.Capability, hello.Capabilities);
        Assert.Null(await sessions.HandleAsync(channel, AgentSignIn.Devices, Json(new { })));
    }
    [Theory]
    [InlineData(TrustedPeerStore.Person, true)]
    [InlineData(TrustedPeerStore.Service, false)]
    [InlineData(TrustedPeerStore.Host, false)]
    public async Task Who_can_sign_in_is_a_person_role_read_and_carries_no_keys(string role, bool allowed)
    {
        var peer = await PeerAsync("phone");
        Pin(peer, role);
        var roster = new Roster();
        roster.Pin(peer.Key.Public, host.Relay.AccountId);
        await using var signIn = SignInFor(roster, out var sessions);
        host.Hub.Handler = authorization.Handler(sessions);
        var channel = await peer.Hub.OpenAsync(host.Id, Patience);

        if (!allowed) { await DeniedAsync(channel, AgentSignIn.Devices); return; }
        var result = Result(await channel.RequestAsync(AgentSignIn.Devices, new { }, Patience));
        Assert.Equal("""{"state":"ready","devices":[{"name":"iPhone","kind":"phone","platform":"iOS","thisDevice":true}]}""", result.GetRawText());
        var hello = Result(await channel.RequestAsync(Ops.Hello, new { }, Patience)).Deserialize<HelloResult>(ProtocolJson.Options)!;
        Assert.Contains(AgentSignIn.DevicesCapability, hello.Capabilities);
    }

    async Task<(Device Peer, SecureChannel Channel)> OpenAsync(string kind = "app")
    {
        var peer = await PeerAsync(kind);
        Pin(peer, TrustedPeerStore.Person);
        var accepted = new TaskCompletionSource<SecureChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Hub.Accepted += ch => accepted.TrySetResult(ch);
        await peer.Hub.OpenAsync(host.Id, Patience);
        return (peer, await accepted.Task.WaitAsync(Patience));
    }

    // Sign-in turned on, with Copilot's adapter, as serve builds it; only the roster differs.
    AgentSignInService SignInFor(IPersonDeviceRoster roster, out SessionService sessions)
    {
        var on = HostSettings.Parse("{\"permissions\":{\"phoneSignIn\":true}}", HostSettings.FileName).Settings;
        var signIn = PhoneSignInSetup.Create(on, copilotAdapter: true, source, new RosterSignInAuthority(roster, () => false, _ => true),
            new HostSignInContextResolver(source, fixture.CopilotHome), new NoLogin(), () => false, time)!;
        sessions = new SessionService(source, new MachineInfo(host.Id, "Host", "windows", "0.1.0"))
        {
            SignIn = signIn, SignInEntrypointApproved = true,
            SignInDevices = self => PersonDevices.View(roster, host.Relay.AccountId, self),
        };
        return signIn;
    }

    static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, ProtocolJson.Options);

    sealed class NoLogin : IPrivateSignInProcessFactory
    {
        public Task<IPrivateSignInProcess> StartAsync(SignInTarget target, Func<bool> authorize, CancellationToken ct) =>
            throw new InvalidOperationException("no sign-in runs in these tests");
    }

    sealed class Roster : IPersonDeviceRoster
    {
        readonly List<(byte[] Key, string Account, PinnedDevice Device)> entries = [];
        public RosterState State { get; set; } = RosterState.Ready;
        public bool Throws;
        public void Pin(byte[] key, string account, string kind = "phone", string presence = "key", string generation = "1") =>
            entries.Add((key, account, new(Wire.DeviceId(key), kind, "iOS", "iPhone", presence, generation, $"add-{generation}")));
        public void Remove(byte[] key)
        {
            entries.RemoveAll(e => e.Key.AsSpan().SequenceEqual(key));
            Changed?.Invoke();
        }
        public PinnedDevice? Find(byte[] key, string account) => Throws ? throw new IOException("unreadable")
            : entries.Where(e => e.Key.AsSpan().SequenceEqual(key) && e.Account == account).Select(e => e.Device).FirstOrDefault();
        public IReadOnlyList<PinnedDevice> Pinned(string account) => [.. entries.Where(e => e.Account == account).Select(e => e.Device)];
        public bool StillPinned(PinnedDevice device) => !Throws && entries.Any(e => e.Device == device);
        public event Action? Changed;
    }
    [Theory]
    [InlineData("app")]
    [InlineData("pwa")]
    [InlineData("host")]
    [InlineData("phone")]
    public async Task A_relay_admitted_key_has_no_authority_whatever_kind_it_claims(string kind)
    {
        var peer = await PeerAsync(kind);
        var accepted = 0;
        host.Hub.Accepted += _ => Interlocked.Increment(ref accepted);
        var channel = await peer.Hub.OpenAsync(host.Id, Patience);
        await channel.Closed.WaitAsync(Patience);
        Assert.Equal(0, Volatile.Read(ref accepted));
        Assert.Equal(0, host.Hub.ChannelCount);
        Assert.Equal(0, service.Subscribers);
    }

    [Fact]
    public async Task Host_initiated_channels_also_require_a_pin_before_the_handshake_completes()
    {
        var peer = await PeerAsync("host");
        await Assert.ThrowsAsync<IOException>(() => host.Hub.OpenAsync(peer.Id, Patience));
        Assert.Equal(0, host.Hub.ChannelCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_service_only_reads_even_on_a_host_initiated_channel_and_does_not_change_the_driver(bool outbound)
    {
        var peer = await PeerAsync("app");
        Pin(peer);
        SecureChannel channel;
        if (outbound)
        {
            var accepted = new TaskCompletionSource<SecureChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
            peer.Hub.Accepted += ch => accepted.TrySetResult(ch);
            await host.Hub.OpenAsync(peer.Id, Patience);
            channel = await accepted.Task.WaitAsync(Patience);
        }
        else { channel = await peer.Hub.OpenAsync(host.Id, Patience); }

        var hello = Result(await channel.RequestAsync(Ops.Hello, new { }, Patience)).Deserialize<HelloResult>(ProtocolJson.Options)!;
        Assert.Equal([Capabilities.SessionsRead], hello.Capabilities);
        Result(await channel.RequestAsync(Ops.SessionsList, new { }, Patience));
        Assert.Equal(SessionId, Result(await channel.RequestAsync(Ops.SessionGet, new { id = SessionId }, Patience)).GetProperty("id").GetString());
        Result(await channel.RequestAsync(Ops.SessionsSubscribe, new { }, Patience));
        await HostWait.UntilAsync(() => service.Subscribers == 1, "the read-only feed", Patience);
        foreach (var op in new[]
        {
            Ops.SessionAnswer, Ops.SessionReply, Ops.SessionStop, Ops.AttachmentStart, Ops.PushSubscribe,
            ApnsPushRequest.Subscribe, ApnsPushRequest.Unsubscribe, ApnsPushRequest.List,
            LaunchProtocol.Options, LaunchProtocol.Launch, TransferProtocol.Op, TrustProtocol.Answer,
            UsageProtocol.Get, UpdateProtocol.Install, "host.peers.reset", "future.operation",
            // The HA connector's reads are the latest exchange; a session's history is a person's (#292).
            HistoryProtocol.Op, ThumbnailProtocol.Op, QuestionProtocol.Op,
        })
        {
            await DeniedAsync(channel, op);
        }
        Assert.Equal(0, drivers.GenerationOf(SessionId));
        Assert.Equal((null, (string?)null), drivers.Shown(SessionId));
    }

    [Fact]
    public async Task A_service_peer_that_asked_for_changes_is_not_told_when_only_update_changes_but_a_person_is()
    {
        string? updateWithheld = null;
        var watched = new SessionService(source, new MachineInfo(host.Id, "Host", "windows", "0.1.0"))
        {
            Drivers = drivers,
            Time = time,
            Updates = new UpdateService("0.1.0", time: time) { ReadOnly = () => updateWithheld },
        };
        host.Hub.Handler = authorization.Handler(watched);
        var reader = await PeerAsync();
        Pin(reader);
        var person = await PeerAsync();
        Pin(person, TrustedPeerStore.Person);
        var readerChannel = await reader.Hub.OpenAsync(host.Id, Patience);
        var personChannel = await person.Hub.OpenAsync(host.Id, Patience);
        HelloResult Hello(JsonElement response) => Result(response).Deserialize<HelloResult>(ProtocolJson.Options)!;

        Assert.Equal([Capabilities.SessionsRead], Hello(await readerChannel.RequestAsync(Ops.Hello, new { changes = true }, Patience)).Capabilities);
        Assert.Contains(UpdateProtocol.Capability, Hello(await personChannel.RequestAsync(Ops.Hello, new { changes = true }, Patience)).Capabilities);

        updateWithheld = "agent-ha-bridge is running for this user";
        time.Advance(watched.HelloCheck);
        Assert.Equal(Events.HelloChanged, (await personChannel.Events.ReadAsync().AsTask().WaitAsync(Patience)).Name);
        // Told in the same look as the person, had it been told at all.
        await Task.Delay(200);
        Assert.False(readerChannel.Events.TryRead(out _));
    }

    // #780: machine.restore names the sessions a reboot took. A host peer, which may not read
    // sessions, is not told them in hello either, nor told when they change.
    [Fact]
    public async Task A_host_peer_is_not_told_the_sessions_a_reboot_took_but_a_person_and_a_reader_are()
    {
        RestoreNotice? notice = new() { At = time.GetUtcNow(), Cause = RestoreCause.Reboot, Offered = [new RestoreSession { Id = SessionId, Agent = AgentKind.Copilot, Title = "Read without taking over" }] };
        var watched = new SessionService(source, new MachineInfo(host.Id, "Host", "windows", "0.1.0")) { Drivers = drivers, Time = time, Restore = () => notice };
        host.Hub.Handler = authorization.Handler(watched);
        var other = await PeerAsync("app");
        Pin(other, TrustedPeerStore.Host);
        var person = await PeerAsync();
        Pin(person, TrustedPeerStore.Person);
        var reader = await PeerAsync();
        Pin(reader);
        var otherChannel = await other.Hub.OpenAsync(host.Id, Patience);
        var personChannel = await person.Hub.OpenAsync(host.Id, Patience);
        var readerChannel = await reader.Hub.OpenAsync(host.Id, Patience);
        HelloResult Hello(JsonElement response) => Result(response).Deserialize<HelloResult>(ProtocolJson.Options)!;

        Assert.Null(Hello(await otherChannel.RequestAsync(Ops.Hello, new { changes = true }, Patience)).Machine.Restore);
        Assert.Equal(SessionId, Assert.Single(Hello(await personChannel.RequestAsync(Ops.Hello, new { changes = true }, Patience)).Machine.Restore!.Offered).Id);
        Assert.NotNull(Hello(await readerChannel.RequestAsync(Ops.Hello, new { }, Patience)).Machine.Restore);

        notice = null;
        time.Advance(watched.HelloCheck);
        Assert.Equal(Events.HelloChanged, (await personChannel.Events.ReadAsync().AsTask().WaitAsync(Patience)).Name);
        await Task.Delay(200);
        Assert.False(otherChannel.Events.TryRead(out _));
    }
    // #8288 row 16: a person's device reads a headless session's keeper transcript over the relay, through the same session.history.
    [Fact]
    public async Task A_remote_history_read_reaches_the_keeper_transcript()
    {
        var folder = Path.Combine(fixture.Root, "transcripts");
        var kept = new AgentBridge.Inbox.Keeper.KeeperTranscript(folder);
        kept.Begin(TurnKind.Scheduled, "every 5m");
        kept.End(SessionId);
        kept.Flush();
        host.Hub.Handler = authorization.Handler(new SessionService(source, new MachineInfo(host.Id, "Host", "windows", "0.1.0"))
        { Drivers = drivers, HeadlessHistory = (id, before, limit) => AgentBridge.Inbox.Keeper.KeeperTranscript.Read(folder, id, before, limit) });
        var peer = await PeerAsync();
        Pin(peer, TrustedPeerStore.Person);
        var channel = await peer.Hub.OpenAsync(host.Id, Patience);
        var history = Result(await channel.RequestAsync(HistoryProtocol.Op, new { id = SessionId }, Patience)).Deserialize<HistoryResult>(ProtocolJson.Options)!;
        Assert.Equal((TurnKind.Scheduled, "every 5m"), (history.Turns!.Single().Kind!.Value, history.Turns!.Single().Prompt!.Text));
    }
    [Theory]
    [InlineData(TrustedPeerStore.Host)]
    [InlineData(TrustedPeerStore.Person)]
    public async Task Role_is_the_local_pin_not_the_intro_and_host_transfer_authority_is_not_person_authority(string role)
    {
        var peer = await PeerAsync(role == TrustedPeerStore.Host ? "app" : "host");
        Pin(peer, role);
        var channel = await peer.Hub.OpenAsync(host.Id, Patience);
        var hello = Result(await channel.RequestAsync(Ops.Hello, new { }, Patience)).Deserialize<HelloResult>(ProtocolJson.Options)!;
        if (role == TrustedPeerStore.Person)
        {
            Result(await channel.RequestAsync(Ops.SessionsList, new { }, Patience));
            await DeniedAsync(channel, TransferProtocol.Op);
            // A person's device pages back through a session's history (#292).
            Assert.Contains(HistoryProtocol.Capability, hello.Capabilities);
            var history = Result(await channel.RequestAsync(HistoryProtocol.Op, new { id = SessionId }, Patience)).Deserialize<HistoryResult>(ProtocolJson.Options)!;
            Assert.Equal("go", history.Turns!.Single().Prompt!.Text);
        }
        else
        {
            Assert.DoesNotContain(HistoryProtocol.Capability, hello.Capabilities);
            await DeniedAsync(channel, HistoryProtocol.Op);
            await DeniedAsync(channel, Ops.SessionsList);
            await DeniedAsync(channel, UsageProtocol.Subscribe);
            await DeniedAsync(channel, LaunchProtocol.Launch);
            var unavailable = await channel.RequestAsync(UsageProtocol.Get, new { }, Patience);
            Assert.Equal($"unknown op {UsageProtocol.Get}", unavailable.GetProperty("error").GetString());
        }
        await DeniedAsync(channel, "future.operation");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Revocation_or_expiry_ends_feeds_and_pending_calls_without_disturbing_other_pins(bool expire)
    {
        var peer = await PeerAsync();
        var other = await PeerAsync();
        Pin(peer);
        store.Put(other.Key.Public, TrustedPeerStore.Person, time.GetUtcNow().AddHours(2));
        var accepted = new TaskCompletionSource<SecureChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Hub.Accepted += ch => { if (ch.PeerId == peer.Id) { accepted.TrySetResult(ch); } };
        var channel = await peer.Hub.OpenAsync(host.Id, Patience);
        var otherChannel = await other.Hub.OpenAsync(host.Id, Patience);
        Result(await channel.RequestAsync(Ops.SessionsSubscribe, new { }, Patience));
        await HostWait.UntilAsync(() => service.Subscribers == 1, "the active feed", Patience);
        var held = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.Hub.Handler = (_, _, _) => { started.TrySetResult(); return held.Task; };
        var pending = (await accepted.Task).RequestAsync("held", new { }, Patience);
        await started.Task.WaitAsync(Patience);
        try
        {
            if (expire) { time.Advance(TimeSpan.FromHours(1)); }
            else { store.Revoke(peer.Key.Public); authorization.Revalidate(); }
            await Assert.ThrowsAsync<IOException>(async () => await pending);
            await channel.Closed.WaitAsync(Patience);
            await HostWait.UntilAsync(() => service.Subscribers == 0, "the revoked feed to end", Patience);
            Result(await otherChannel.RequestAsync(Ops.Hello, new { }, Patience));
        }
        finally { held.TrySetResult(new { finished = true }); }
    }

    [Fact]
    public async Task Reapproval_requires_a_new_channel_instead_of_upgrading_an_old_lease()
    {
        var peer = await PeerAsync();
        Pin(peer);
        var old = await peer.Hub.OpenAsync(host.Id, Patience);
        Result(await old.RequestAsync(Ops.Hello, new { }, Patience));
        Pin(peer, TrustedPeerStore.Person);
        authorization.Revalidate();
        await old.Closed.WaitAsync(Patience);
        var current = await peer.Hub.OpenAsync(host.Id, Patience);
        Result(await current.RequestAsync(Ops.SessionsList, new { }, Patience));
    }

    [Fact]
    public async Task Native_operations_are_offered_only_to_a_pinned_person_and_bind_the_channel_key()
    {
        var subscriptions = PushStore.Load(null, host.Relay.AccountId);
        await using var push = new PushNotifier(source, new MachineInfo(host.Id, "Fixture", "windows", "0.1.0"), subscriptions, trust: authorization);
        host.Hub.Handler = authorization.Handler(new SessionService(source, new MachineInfo(host.Id, "Fixture", "windows", "0.1.0"), push: push));
        using var encryption = P256KeyPair.Generate();
        SecureChannel? admitted = null;
        host.Hub.Accepted += ch => admitted = ch;
        foreach (var role in new[] { TrustedPeerStore.Person, TrustedPeerStore.Service, TrustedPeerStore.Host })
        {
            var peer = await PeerAsync("app");
            Pin(peer, role);
            var channel = await peer.Hub.OpenAsync(host.Id, Patience);
            var hello = Result(await channel.RequestAsync(Ops.Hello, new { }, Patience)).Deserialize<HelloResult>(ProtocolJson.Options)!;
            Assert.Equal(role == TrustedPeerStore.Person, hello.Capabilities.Contains(ApnsPushRequest.Capability));
            // Not only hello's shaping: the notifier itself offers push.apns only to a channel leased to a person (#2981 review).
            Assert.Equal(role == TrustedPeerStore.Person, push.OffersApns(admitted!));
            if (role != TrustedPeerStore.Person)
            {
                foreach (var op in new[] { ApnsPushRequest.Subscribe, ApnsPushRequest.Unsubscribe, ApnsPushRequest.List }) { await DeniedAsync(channel, op); }
                continue;
            }
            Result(await channel.RequestAsync(ApnsPushRequest.Subscribe, new
            {
                token = "0102", target = "prod", keyId = B64Url.Encode(new byte[32]),
                keys = new { p256dh = B64Url.Encode(encryption.Public), auth = B64Url.Encode(new byte[16]) },
            }, Patience));
            Assert.Equal(peer.Id, Assert.Single(Result(await channel.RequestAsync(ApnsPushRequest.List, new { }, Patience)).GetProperty("devices").EnumerateArray()).GetProperty("device").GetString());
            Assert.True(Result(await channel.RequestAsync(ApnsPushRequest.Unsubscribe, new { target = "prod" }, Patience)).GetProperty("removed").GetBoolean());
        }
    }

    [Theory]
    [InlineData(ApnsPushRequest.Subscribe)]
    [InlineData(ApnsPushRequest.Unsubscribe)]
    [InlineData(ApnsPushRequest.List)]
    public async Task Native_requests_cannot_adopt_a_person_grant_reapproved_after_channel_authorization(string op)
    {
        Action? readingAccount = null;
        store = new TrustedPeerStore(Path.Combine(fixture.Root, "native-trust"), host.Key.Public,
            () => { readingAccount?.Invoke(); return host.Relay.AccountId; }, time);
        store.Reset();
        authorization.Dispose();
        authorization = new RemoteAuthorization(true, store, time);
        authorization.Attach(host.Hub);
        var peer = await PeerAsync("app");
        Pin(peer, TrustedPeerStore.Person);
        var path = Path.Combine(fixture.Root, "native-subscriptions.json");
        var subscriptions = PushStore.Load(path, host.Relay.AccountId);
        await using var push = new PushNotifier(source, new MachineInfo(host.Id, "Fixture", "windows", "0.1.0"), subscriptions, trust: authorization);
        var handler = authorization.Handler(new SessionService(source, new MachineInfo(host.Id, "Fixture", "windows", "0.1.0"), push: push));
        host.Hub.Handler = handler;
        var accepted = new TaskCompletionSource<SecureChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Hub.Accepted += ch => accepted.TrySetResult(ch);
        using var encryption = P256KeyPair.Generate();
        var enrollment = new
        {
            token = "0102", target = "prod", keyId = B64Url.Encode(new byte[32]),
            keys = new { p256dh = B64Url.Encode(encryption.Public), auth = B64Url.Encode(new byte[16]) },
        };
        var channel = await peer.Hub.OpenAsync(host.Id, Patience);
        var admitted = await accepted.Task.WaitAsync(Patience);
        Result(await channel.RequestAsync(ApnsPushRequest.Subscribe, enrollment, Patience));
        var replacement = Assert.Single(subscriptions.AllApns);
        var checks = 0;
        readingAccount = () =>
        {
            // First validate the cached channel lease; reapprove at the notifier's next trust lookup.
            if (++checks != 2) { return; }
            readingAccount = null;
            store.Revoke(peer.Key.Public);
            Pin(peer, TrustedPeerStore.Person);
            replacement = replacement with { Token = "aabb", Grant = store.Find(peer.Key.Public, host.Relay.AccountId) };
            subscriptions.PutApns(replacement);
        };
        object data = op == ApnsPushRequest.Subscribe ? enrollment
            : op == ApnsPushRequest.Unsubscribe ? new { target = "prod" } : new { };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => handler(admitted, op, JsonSerializer.SerializeToElement(data)));

        Assert.Equal(2, checks);
        Assert.Contains("person grant changed", error.Message);
        Assert.Equal(replacement, Assert.Single(subscriptions.AllApns));
        Assert.Equal(replacement, Assert.Single(PushStore.Load(path, host.Relay.AccountId).AllApns));
        var current = await peer.Hub.OpenAsync(host.Id, Patience);
        Result(await current.RequestAsync(op, data, Patience));
    }

    [Fact]
    public async Task Push_registration_binds_the_authenticated_channel_key_not_subscription_or_request_keys()
    {
        var peer = await PeerAsync("host");
        Pin(peer, TrustedPeerStore.Person);
        var subscriptions = PushStore.Load(null, host.Relay.AccountId);
        await using var push = new PushNotifier(source, new MachineInfo(host.Id, "Host", "windows", "0.1.0"), subscriptions, trust: authorization);
        authorization.Changed += push.RevalidateTrust;
        host.Hub.Handler = authorization.Handler(new SessionService(source, new MachineInfo(host.Id, "Host", "windows", "0.1.0"), push: push));
        var channel = await peer.Hub.OpenAsync(host.Id, Patience);
        using var browser = P256KeyPair.Generate();
        Result(await channel.RequestAsync(Ops.PushSubscribe, new
        {
            endpoint = "https://web.push.apple.com/fixture",
            keys = new { p256dh = B64Url.Encode(browser.Public), auth = B64Url.Encode(new byte[16]) },
            app = "https://app.example/",
            publicKey = B64Url.Encode(browser.Public),
        }, Patience));
        Assert.Equal(store.Find(peer.Key.Public, host.Relay.AccountId), Assert.Single(subscriptions.All).Grant);
        store.Revoke(peer.Key.Public);
        authorization.Revalidate();
        Assert.Empty(subscriptions.All);
    }

    [Fact]
    public async Task Disabled_mode_preserves_legacy_unpinned_person_requests()
    {
        authorization.Dispose();
        authorization = new RemoteAuthorization(false, store, time);
        authorization.Attach(host.Hub);
        host.Hub.Handler = authorization.Handler(service);
        var peer = await PeerAsync();
        var channel = await peer.Hub.OpenAsync(host.Id, Patience);
        var response = Result(await channel.RequestAsync(Ops.SessionAnswer,
            new { id = SessionId, question = "q", request = Guid.NewGuid().ToString(), text = "yes" }, Patience));
        Assert.Equal("this host does not take answers; answer at the machine", response.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData("hit")]
    [InlineData("miss")]
    [InlineData("another-device")]
    [InlineData("unknown-platform")]
    public async Task A_relay_answer_row_carries_the_roster_client_and_never_a_claim_in_the_payload(string mode)
    {
        Fixture.Append(events, AnswerAuditStub.Ask);
        await source.RefreshAsync();
        var answers = new AnswerAuditStub(source);
        var profile = Path.Combine(fixture.Root, "answer-audit-client");
        var audit = new AgentAuditLog(profile);
        var roster = new ClientRoster(mode);
        host.Hub.Handler = authorization.Handler(
            new SessionService(source, new MachineInfo(host.Id, "Host", "windows", "0.1.0"), answers: answers)
            { ClientOf = channel => AgentBridge.Host.SignIn.PersonDevices.Client(roster, channel) }, audit);
        var peer = await PeerAsync("pwa");
        Pin(peer, TrustedPeerStore.Person);
        var channel = await peer.Hub.OpenAsync(host.Id, Patience);
        var request = new
        {
            id = SessionId, question = "q1", request = Guid.NewGuid().ToString(), text = "yes",
            client = "forged-client", clientKind = "app", clientPlatform = "forged-platform", kind = "app", platform = "forged-platform",
        };

        Assert.Equal("delivered", Result(await channel.RequestAsync(Ops.SessionAnswer, request, Patience)).GetProperty("outcome").GetString());

        var (rows, complete) = GateAuditProjection.Load(profile);
        Assert.True(complete);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Equal(mode == "hit" ? ("pwa", "ios") : (null, null), (row.Gate!.ClientKind, row.Gate.ClientPlatform)));
        var stored = string.Concat(Directory.GetFiles(Path.Combine(profile, AgentAuditLog.FolderName)).Select(File.ReadAllText));
        Assert.DoesNotContain("forged", stored);
    }

    // question.input (sensitive) reaches only the person's own device over the relay; another host, a tool or agent (test kind)
    // on it, and a service never get it. With agents.restrictions off another host may rename, but it is still not the person.
    [Theory]
    [InlineData(false, "pwa", null, true, false)]
    [InlineData(false, "host", null, false, false)]
    [InlineData(false, "test", null, false, false)]
    [InlineData(true, "pwa", TrustedPeerStore.Person, true, false)]
    [InlineData(true, "host", TrustedPeerStore.Service, false, false)]
    [InlineData(true, "pwa", TrustedPeerStore.Service, false, false)]
    [InlineData(false, "host", null, false, true)]
    [InlineData(false, "pwa", null, true, true)]
    public async Task Question_input_goes_over_the_relay_only_to_the_persons_device(bool pins, string kind, string? role, bool shown, bool restrictionsOff)
    {
        var asking = new FleetPublisherTests.Source();
        asking.Sessions = [asking.Sessions[0] with { Status = SessionStatus.Waiting,
            Question = FleetPublisherTests.Ask(QuestionKind.Approval) with { Input = "deploy --token secret-token-6c1" } }];
        authorization.Dispose();
        authorization = new RemoteAuthorization(pins, store, time, () => restrictionsOff);
        authorization.Attach(host.Hub);
        host.Hub.Handler = authorization.Handler(new SessionService(asking, new MachineInfo(host.Id, "Host", "windows", "0.1.0")));
        var peer = await PeerAsync(kind);
        if (role is not null) { Pin(peer, role); }
        var channel = await peer.Hub.OpenAsync(host.Id, Patience);

        var sent = Result(await channel.RequestAsync(Ops.SessionGet, new { id = asking.Sessions[0].Id }, Patience)).GetRawText();

        Assert.Contains("private question text", sent);
        Assert.Equal(shown, sent.Contains("secret-token-6c1", StringComparison.Ordinal));
    }

    // The roster's own record of the device (kind and platform), never the channel's declaration.
    sealed class ClientRoster(string mode) : AgentBridge.Host.SignIn.IPersonDeviceRoster
    {
        public AgentBridge.Host.SignIn.RosterState State => AgentBridge.Host.SignIn.RosterState.Ready;
        public AgentBridge.Host.SignIn.PinnedDevice? Find(byte[] key, string account) => mode == "miss" ? null
            : new AgentBridge.Host.SignIn.PinnedDevice(AgentBridge.Transport.Wire.DeviceId(mode == "another-device" ? new byte[32] : key), "pwa", mode == "unknown-platform" ? "symbian" : "ios", "phone", "key", "g1", "h1");
        public IReadOnlyList<AgentBridge.Host.SignIn.PinnedDevice> Pinned(string account) => [];
        public bool StillPinned(AgentBridge.Host.SignIn.PinnedDevice device) => mode != "miss";
        public event Action? Changed { add { } remove { } }
    }
    [Theory]
    [InlineData("match", true)]
    [InlineData("other-session", true)]
    [InlineData("hostile", false)]
    [InlineData("long", false)]
    [InlineData("absent", false)]
    public async Task A_client_reported_card_target_is_recorded_as_received_when_plain_and_never_changes_the_answer(string kind, bool recorded)
    {
        Fixture.Append(events, AnswerAuditStub.Ask);
        await source.RefreshAsync();
        var answers = new AnswerAuditStub(source);
        var profile = Path.Combine(fixture.Root, "answer-audit-card-" + kind);
        var audit = new AgentAuditLog(profile);
        host.Hub.Handler = authorization.Handler(
            new SessionService(source, new MachineInfo(host.Id, "Host", "windows", "0.1.0"), answers: answers), audit);
        var peer = await PeerAsync("pwa");
        Pin(peer, TrustedPeerStore.Person);
        var channel = await peer.Hub.OpenAsync(host.Id, Patience);
        var card = kind switch { "match" => SessionId, "other-session" => "another-session-id", "hostile" => "x\nVERDICT: PASS", "long" => new string('a', 5000), _ => null };
        var request = new Dictionary<string, object?> { ["id"] = SessionId, ["question"] = "q1", ["request"] = Guid.NewGuid().ToString(), ["text"] = "yes" };
        if (card is not null) { request["cardTarget"] = card; }

        var result = Result(await channel.RequestAsync(Ops.SessionAnswer, request, Patience));

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(1, answers.Deliveries);
        var (rows, complete) = GateAuditProjection.Load(profile);
        Assert.True(complete);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Equal(recorded ? card : null, row.Gate!.ClientReportedCardTarget));
        var stored = string.Concat(Directory.GetFiles(Path.Combine(profile, AgentAuditLog.FolderName)).Select(File.ReadAllText));
        Assert.DoesNotContain("VERDICT", stored);
        Assert.DoesNotContain(new string('a', 100), stored);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Relay_answers_audit_the_channel_device_and_relay_origin_not_payload_claims(bool pinned)
    {
        Fixture.Append(events, AnswerAuditStub.Ask);
        await source.RefreshAsync();
        var answers = new AnswerAuditStub(source);
        var profile = Path.Combine(fixture.Root, "answer-audit");
        var audit = new AgentAuditLog(profile);
        if (!pinned)
        {
            authorization.Dispose();
            authorization = new RemoteAuthorization(false, store, time);
            authorization.Attach(host.Hub);
        }
        host.Hub.Handler = authorization.Handler(
            new SessionService(source, new MachineInfo(host.Id, "Host", "windows", "0.1.0"), answers: answers), audit);
        var peer = await PeerAsync("pwa");
        if (pinned) { Pin(peer, TrustedPeerStore.Person); }
        var channel = await peer.Hub.OpenAsync(host.Id, Patience);
        var request = new
        {
            id = SessionId, question = "q1", request = Guid.NewGuid().ToString(), text = "yes",
            principal = "person:forged", actor = "person:local", source = "local", origin = "local", path = "local",
        };

        var result = Result(await channel.RequestAsync(Ops.SessionAnswer, request, Patience));

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(1, answers.Deliveries);
        var (rows, complete) = GateAuditProjection.Load(profile);
        Assert.True(complete);
        Assert.Equal(new[] { "intent", "terminal" }, rows.Select(r => r.Gate!.Phase));
        Assert.All(rows, row =>
        {
            Assert.Equal(Ops.SessionAnswer, row.Action);
            Assert.Equal($"person:{peer.Id}", row.Principal);
            Assert.Equal("relay", row.Direction);
            Assert.Equal("relay", row.Gate!.Path);
            Assert.Equal("person-client", row.Gate.ActorKind);
            Assert.Equal(Guid.Empty, row.Gate.Run);
            Assert.Null(row.DataSha256);
            Assert.Null(row.TextLength);
        });
        Assert.Equal(rows[0].Gate!.Operation, rows[1].Gate!.Operation);
        Assert.Equal(rows[0].Gate!.Question, rows[1].Gate!.Question);
        Assert.Equal("attempted", rows[0].Outcome);
        Assert.Equal("delivered", rows[1].Outcome);
        // The answer alone is not a pass: the check also needs a delivered notice for the client (#2649).
        var evidence = PhoneApprovalEvidence.Read(profile, [peer.Id]);
        Assert.Equal((1, 0), (Assert.Single(evidence.Clients).AnsweredAway, evidence.Clients[0].Delivered));
        Assert.False(evidence.Passed);
    }

    // HA retirement row 5 (approvals), with pin enforcement enabled: only a current person pin can answer. A device with no
    // current pin (never pinned, pin revoked, pin expired) has its channel closed by the host; a service pin gets
    // the role refusal. Nothing is typed in either case. The person case is the control: the same request is
    // delivered, so the refusals are the pin and not a broken fixture.
    [Theory]
    [InlineData("person", "delivered")]
    [InlineData("unpinned", "closed")]
    [InlineData("revoked", "closed")]
    [InlineData("expired", "closed")]
    [InlineData("service", "refused")]
    public async Task Only_a_current_person_pin_can_answer_a_question_and_any_other_device_types_nothing(string pin, string expected)
    {
        Fixture.Append(events, AnswerAuditStub.Ask);
        await source.RefreshAsync();
        var answers = new AnswerAuditStub(source);
        host.Hub.Handler = authorization.Handler(
            new SessionService(source, new MachineInfo(host.Id, "Host", "windows", "0.1.0"), answers: answers),
            new AgentAuditLog(Path.Combine(fixture.Root, "answer-pins")));
        var peer = await PeerAsync("pwa");
        switch (pin)
        {
            case "person": Pin(peer, TrustedPeerStore.Person); break;
            case "service": Pin(peer, TrustedPeerStore.Service); break;
            case "revoked": Pin(peer, TrustedPeerStore.Person); store.Revoke(peer.Key.Public); break;
            case "expired": Pin(peer, TrustedPeerStore.Person); time.Advance(TimeSpan.FromHours(2)); break;
        }

        JsonElement? response = null;
        try
        {
            var channel = await peer.Hub.OpenAsync(host.Id, Patience);
            response = await channel.RequestAsync(Ops.SessionAnswer, new
            {
                id = SessionId, question = "q1", request = Guid.NewGuid().ToString(), text = "yes",
            }, Patience);
        }
        catch (IOException) when (expected == "closed") { }

        switch (expected)
        {
            case "delivered":
                Assert.Equal("delivered", Result(response!.Value).GetProperty("outcome").GetString());
                Assert.Equal(1, answers.Deliveries);
                return;
            case "refused":
                Assert.False(response!.Value.GetProperty("ok").GetBoolean(), response.Value.GetRawText());
                Assert.Equal("the peer role does not allow this operation", response.Value.GetProperty("error").GetString());
                break;
            default:
                Assert.Null(response);
                break;
        }

        Assert.Equal(0, answers.Deliveries);
    }

    [Theory]
    [InlineData(TrustedPeerStore.Host)]
    [InlineData(TrustedPeerStore.Service)]
    public async Task Relay_answer_auditing_does_not_grant_non_person_roles_permission(string role)
    {
        var answers = new AnswerAuditStub(source);
        var profile = Path.Combine(fixture.Root, "answer-audit");
        host.Hub.Handler = authorization.Handler(
            new SessionService(source, new MachineInfo(host.Id, "Host", "windows", "0.1.0"), answers: answers),
            new AgentAuditLog(profile));
        var peer = await PeerAsync("pwa");
        Pin(peer, role);
        var channel = await peer.Hub.OpenAsync(host.Id, Patience);

        await DeniedAsync(channel, Ops.SessionAnswer);

        Assert.Equal(0, answers.Deliveries);
        Assert.False(Directory.Exists(Path.Combine(profile, AgentAuditLog.FolderName)));
    }

    [Theory]
    [InlineData(true, TrustedPeerStore.Person, true)]
    [InlineData(true, TrustedPeerStore.Service, false)]
    [InlineData(true, TrustedPeerStore.Host, false)]
    [InlineData(false, null, false)]
    public async Task Only_a_current_person_pin_reaches_the_inbox_and_every_call_is_audited(bool pinning, string? role, bool allowed)
    {
        var logged = new List<string>();
        var calls = 0;
        using var policy = new RemoteAuthorization(pinning, store, time);
        policy.Attach(host.Hub);
        host.Hub.Handler = policy.Handler(new SessionService(source, new MachineInfo(host.Id, "Host", "windows", "0.1.0"), line => { lock (logged) { logged.Add(line); } })
        {
            Inbox = data => ++calls == 1 ? new InboxPersonReply("m1 sender=secret-sender\n") : new InboxPersonReply(Refused: "no-live-session"),
        });
        var peer = await PeerAsync("pwa");
        if (role is not null) { Pin(peer, role); }
        var channel = await peer.Hub.OpenAsync(host.Id, Patience);
        var hello = Result(await channel.RequestAsync(Ops.Hello, new { }, Patience));
        Assert.Equal(allowed, hello.GetProperty("capabilities").EnumerateArray().Any(c => c.GetString() == MailboxPersonCommands.Op));

        var show = await channel.RequestAsync(MailboxPersonCommands.Op, new { verb = "show", session = SessionId, text = "m1" }, Patience);
        var ring = await channel.RequestAsync(MailboxPersonCommands.Op, new { verb = "ring", session = SessionId }, Patience);
        Assert.Equal(allowed, show.GetProperty("ok").GetBoolean());
        Assert.Equal(allowed ? 2 : 0, calls);
        if (allowed)
        {
            Assert.Equal("m1 sender=secret-sender\n", Result(show).GetProperty("text").GetString());
            Assert.Equal("no-live-session", Result(ring).GetProperty("refused").GetString());
        }
        else { Assert.False(ring.GetProperty("ok").GetBoolean()); }
        // One row per call: the device, the verb and the session, never a body, a sender or what was asked for.
        Assert.Equal(
            allowed ? [$"relay inbox.person: device={peer.Id} verb=show session={SessionId} ok", $"relay inbox.person: device={peer.Id} verb=ring session={SessionId} refused reason=no-live-session"]
                : [$"relay inbox.person: device={peer.Id} verb=show session={SessionId} refused reason=no-person-pin", $"relay inbox.person: device={peer.Id} verb=ring session={SessionId} refused reason=no-person-pin"],
            logged.Where(l => l.StartsWith("relay inbox.person", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_relay_inbox_call_before_the_mailbox_is_active_is_refused_and_audited()
    {
        var logged = new List<string>();
        host.Hub.Handler = authorization.Handler(new SessionService(source, new MachineInfo(host.Id, "Host", "windows", "0.1.0"), logged.Add));
        var peer = await PeerAsync("pwa");
        Pin(peer, TrustedPeerStore.Person);
        var channel = await peer.Hub.OpenAsync(host.Id, Patience);
        Assert.DoesNotContain(MailboxPersonCommands.Op, Result(await channel.RequestAsync(Ops.Hello, new { }, Patience)).GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()));
        Assert.False((await channel.RequestAsync(MailboxPersonCommands.Op, new { verb = "purge", session = "../x\nforged" }, Patience)).GetProperty("ok").GetBoolean());
        Assert.Equal([$"relay inbox.person: device={peer.Id} verb=purge session=invalid refused reason=not-active"], logged);
    }

    [Fact]
    public async Task The_audit_row_names_what_the_inbox_reads_and_an_unreadable_request_is_still_audited()
    {
        var logged = new List<string>();
        var asked = new List<string?>();
        var service = new SessionService(source, new MachineInfo(host.Id, "Host", "windows", "0.1.0"), logged.Add)
        {
            Inbox = data => { asked.Add(data.Deserialize<InboxPersonRequest>(ProtocolJson.Options)!.Verb); return new InboxPersonReply("ok\n"); },
        };
        var (peer, channel) = await OpenAsync();
        service.InboxFromDevice(channel, JsonDocument.Parse($$"""{"verb":"show","Verb":"purge","session":"{{SessionId}}"}""").RootElement, true);
        Assert.Equal(["purge"], asked);
        Assert.Throws<InvalidOperationException>(() => service.InboxFromDevice(channel, JsonDocument.Parse("""{"verb":"ring","session":"\uD800"}""").RootElement, false));
        Assert.Equal([$"relay inbox.person: device={peer.Id} verb=purge session={SessionId} ok",
            $"relay inbox.person: device={peer.Id} verb=invalid session=invalid refused reason=no-person-pin"], logged);
    }

    [Fact]
    public async Task Diagnostics_reach_only_a_device_pinned_as_a_person_whatever_it_claims_or_sends()
    {
        var diagnostics = new RemoteDiagnostics(authorization.IsPinnedPerson, null, "0.1.0", false, () => null, () => (DiagnosticsReadOnly.None, null), time);
        host.Hub.Handler = authorization.Handler(new SessionService(source, new MachineInfo(host.Id, "Host", "windows", "0.1.0"))
        {
            Drivers = drivers,
            Diagnostics = diagnostics,
        });
        HelloResult Hello(JsonElement response) => Result(response).Deserialize<HelloResult>(ProtocolJson.Options)!;
        // A service or another host says it is a person's app, and is still what its pin says.
        foreach (var role in new[] { TrustedPeerStore.Service, TrustedPeerStore.Host })
        {
            var peer = await PeerAsync("pwa");
            Pin(peer, role);
            var other = await peer.Hub.OpenAsync(host.Id, Patience);
            Assert.DoesNotContain(DiagnosticsProtocol.Capability, Hello(await other.RequestAsync(Ops.Hello, new { }, Patience)).Capabilities);
            await DeniedAsync(other, DiagnosticsProtocol.Get);
        }

        var person = await PeerAsync("host");
        Pin(person, TrustedPeerStore.Person);
        var channel = await person.Hub.OpenAsync(host.Id, Patience);
        Assert.Contains(DiagnosticsProtocol.Capability, Hello(await channel.RequestAsync(Ops.Hello, new { }, Patience)).Capabilities);
        // Who asks is the channel's pinned key: a principal or origin in the request is refused, not obeyed or ignored.
        var forged = await channel.RequestAsync(DiagnosticsProtocol.Get, new { maxEntries = 5, principal = "agent", origin = "copilot" }, Patience);
        Assert.False(forged.GetProperty("ok").GetBoolean());
        Assert.False(forged.TryGetProperty("result", out _));
        // Nor is an agent's principal or signed origin nested inside the person's request.
        var nested = await channel.RequestAsync(DiagnosticsProtocol.Get,
            new { maxEntries = 5, on = new { principal = "agent", origin = new { kind = "agent", signed = "copilot" } } }, Patience);
        Assert.False(nested.GetProperty("ok").GetBoolean());
        Assert.False(nested.TryGetProperty("result", out _));
        var snapshot = Result(await channel.RequestAsync(DiagnosticsProtocol.Get, new { maxEntries = 5 }, Patience))
            .Deserialize<DiagnosticsSnapshot>(ProtocolJson.Options)!;
        Assert.Equal(DiagnosticsProtocol.Schema, snapshot.Schema);
        Assert.Empty(snapshot.Journal.Entries);
        Assert.Equal(DiagnosticsMissing.NotConfigured, snapshot.Journal.Missing);
        Assert.Equal(DiagnosticsMissing.NotStarted, snapshot.Relay.Missing);
        // The same device again at once is refused over the channel, then served after MinInterval.
        var again = await channel.RequestAsync(DiagnosticsProtocol.Get, new { }, Patience);
        Assert.Equal(RemoteDiagnostics.TooSoon, again.GetProperty("error").GetString());
        time.Advance(DiagnosticsProtocol.MinInterval);
        Assert.True((await channel.RequestAsync(DiagnosticsProtocol.Get, new { }, Patience)).GetProperty("ok").GetBoolean());

        store.Revoke(person.Key.Public);
        authorization.Revalidate();
        await channel.Closed.WaitAsync(Patience);
    }

    [Theory]
    [InlineData(false, TrustedPeerStore.Person, true, "pinning-off")]
    [InlineData(true, TrustedPeerStore.Service, true, "no-person-lease")]
    [InlineData(true, TrustedPeerStore.Host, true, "no-person-lease")]
    [InlineData(true, TrustedPeerStore.Person, true, null)]
    [InlineData(true, TrustedPeerStore.Person, false, "not-offered")]
    public async Task Hello_says_why_diagnostics_are_withheld_without_offering_or_serving_them(
        bool pinning, string role, bool offered, string? reason)
    {
        if (!pinning)
        {
            authorization.Dispose();
            authorization = new RemoteAuthorization(false, store, time);
            authorization.Attach(host.Hub);
        }
        var sessions = new SessionService(source, new MachineInfo(host.Id, "Host", "windows", "0.1.0"))
        {
            Diagnostics = new RemoteDiagnostics(ch => offered && authorization.IsPinnedPerson(ch), null,
                "0.1.0", false, () => null, () => (DiagnosticsReadOnly.None, null), time),
        };
        host.Hub.Handler = authorization.Handler(sessions);
        var peer = await PeerAsync("pwa");
        Pin(peer, role);
        var channel = await peer.Hub.OpenAsync(host.Id, Patience);
        var hello = Result(await channel.RequestAsync(Ops.Hello, new { }, Patience));

        Assert.Equal(reason is null, hello.GetProperty("capabilities").EnumerateArray()
            .Any(c => c.GetString() == DiagnosticsProtocol.Capability));
        var machine = hello.GetProperty("machine");
        Assert.Equal(reason is not null, machine.TryGetProperty("diagnosticsReason", out var value));
        if (reason is not null)
        {
            Assert.Equal(reason, value.GetString());
            Assert.False((await channel.RequestAsync(DiagnosticsProtocol.Get, new { }, Patience)).GetProperty("ok").GetBoolean());
        }
    }

    [Fact]
    public async Task A_hello_without_a_diagnostics_service_makes_no_claim_about_why_it_is_missing()
    {
        var (peer, _) = await OpenAsync();
        var channel = await peer.Hub.OpenAsync(host.Id, Patience);
        var hello = Result(await channel.RequestAsync(Ops.Hello, new { }, Patience));

        Assert.False(hello.GetProperty("machine").TryGetProperty("diagnosticsReason", out _));
    }

    [Fact]
    public async Task A_person_pin_is_never_inferred_from_disabled_pinning_or_an_unpinned_channel()
    {
        var (peer, channel) = await OpenAsync();
        Assert.True(authorization.IsPinnedPerson(channel));
        using var disabled = new RemoteAuthorization(false, store, time);
        Assert.False(disabled.IsPinnedPerson(channel));

        store.Revoke(peer.Key.Public);
        Assert.False(authorization.IsPinnedPerson(channel));
    }

    [Fact]
    public async Task A_watched_hello_keeps_its_reason_until_diagnostics_are_offered()
    {
        var offered = false;
        var sessions = new SessionService(source, new MachineInfo(host.Id, "Host", "windows", "0.1.0"))
        {
            Time = time,
            Diagnostics = new RemoteDiagnostics(ch => offered && authorization.IsPinnedPerson(ch), null,
                "0.1.0", false, () => null, () => (DiagnosticsReadOnly.None, null), time),
        };
        host.Hub.Handler = authorization.Handler(sessions);
        var (peer, _) = await OpenAsync();
        var channel = await peer.Hub.OpenAsync(host.Id, Patience);
        var first = Result(await channel.RequestAsync(Ops.Hello, new { changes = true }, Patience));
        Assert.Equal("not-offered", first.GetProperty("machine").GetProperty("diagnosticsReason").GetString());
        time.Advance(sessions.HelloCheck);
        Assert.False(channel.Events.TryRead(out _));

        offered = true;
        time.Advance(sessions.HelloCheck);
        Assert.Equal(Events.HelloChanged, (await channel.Events.ReadAsync().AsTask().WaitAsync(Patience)).Name);
        var next = Result(await channel.RequestAsync(Ops.Hello, new { }, Patience));
        Assert.False(next.GetProperty("machine").TryGetProperty("diagnosticsReason", out _));
        Assert.Contains(next.GetProperty("capabilities").EnumerateArray(), c => c.GetString() == DiagnosticsProtocol.Capability);
    }

    [Fact]
    public async Task Diagnostics_are_neither_offered_nor_served_while_pins_are_off()
    {
        authorization.Dispose();
        authorization = new RemoteAuthorization(false, store, time);
        authorization.Attach(host.Hub);
        host.Hub.Handler = authorization.Handler(new SessionService(source, new MachineInfo(host.Id, "Host", "windows", "0.1.0"))
        {
            Drivers = drivers,
            Diagnostics = new RemoteDiagnostics(authorization.IsPinnedPerson, null, "0.1.0", false, () => null, () => (DiagnosticsReadOnly.None, null), time),
        });
        var peer = await PeerAsync("app");
        Pin(peer, TrustedPeerStore.Person);
        var channel = await peer.Hub.OpenAsync(host.Id, Patience);
        var hello = Result(await channel.RequestAsync(Ops.Hello, new { }, Patience)).Deserialize<HelloResult>(ProtocolJson.Options)!;
        Assert.DoesNotContain(DiagnosticsProtocol.Capability, hello.Capabilities);
        var refused = await channel.RequestAsync(DiagnosticsProtocol.Get, new { }, Patience);
        Assert.False(refused.GetProperty("ok").GetBoolean());
        Assert.Equal(RemoteDiagnostics.Refusal, refused.GetProperty("error").GetString());
    }

    public async Task DisposeAsync()
    {
        authorization.Dispose();
        await relay.DisposeAsync();
        await source.DisposeAsync();
        foreach (var device in devices) { device.Key.Dispose(); }
        fixture.Dispose();
    }
}

sealed class AnswerAuditStub(ISessionSource source) : ISessionAnswerer
{
    public static string Ask => Copilot.ToolStart("q1", "ask_user", new { message = "Continue?" }, 4);
    public bool Available => true;
    public int Deliveries { get; private set; }
    public List<string?> Senders { get; } = [];

    public Task<AnswerResult> AnswerAsync(AnswerRequest request, CancellationToken cancellationToken = default,
        DeliveryWatch? watch = null, IEscapedConfirmation? confirmed = null, string? sender = null)
    {
        Deliveries++;
        Senders.Add(sender);
        return Task.FromResult(new AnswerResult(AnswerOutcome.Delivered));
    }

    public async Task<AnswerResult> AnswerAuditedAsync(AnswerRequest request,
        Func<Guid, Session, Question, Action<AnswerOutcome>?> prepare, CancellationToken cancellationToken = default,
        DeliveryWatch? watch = null, IEscapedConfirmation? confirmed = null, string? sender = null)
    {
        var session = Assert.IsType<Session>(source.Get(request.Id));
        var question = Assert.IsType<Question>(session.Question);
        var terminal = prepare(Guid.Parse(request.Request), session, question);
        if (terminal is null) { return new AnswerResult(AnswerOutcome.Refused, "audit intent unavailable"); }
        var result = await AnswerAsync(request, cancellationToken, watch, confirmed, sender);
        terminal(result.Outcome);
        return result;
    }
}
