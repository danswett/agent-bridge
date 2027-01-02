using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Updates;
using AgentBridge.Host.Delivery;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Update now (#1159 slice 1, docs/protocol/v1-update.md): a person's device signs an update.install
// that skips the app's wait for a quiet machine. The press passes remote management's signed-command
// gate (SignedPress), is recorded durably, and is answered confirm when busy without a person's
// confirmation; the host's half of the departure (UpdateService.DepartAsync) leaves through
// #805's lease as purpose Update and spends Update now's own restart slot before a shared one. The
// app's half is slice 2, and the pipe op that calls DepartAsync is #870's: here the test calls it.
[Trait("Category", "Network")]
public sealed class UpdateNowTests : IAsyncLifetime
{
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    static readonly DateTimeOffset Now = new(2026, 11, 7, 12, 0, 0, TimeSpan.Zero);
    const string Release = "0.5.0";
    // The shared cap's restarts in 6 hours, before the signed roster (#55).
    const int Shared = ManageService.RestartsBeforeRoster;

    static readonly UpdateState Reported = new()
    {
        Current = "0.4.0",
        Installer = true,
        Available = Release,
        Notes = "What 0.5.0 changes",
        CheckedAt = Now,
        Automatic = true,
    };

    readonly Fixture f = new();
    readonly FakeTimeProvider time = new(Now);
    readonly List<string> log = [];
    readonly List<string> notices = [];
    readonly FakeSessions sessions = new();
    readonly AppChannel app = new();
    DeliveryGate gate = null!;
    string? readOnly;
    string? otherHost;
    // Runs where another profile's host is looked for, just before the commit: what may happen
    // while the departure's conditions are read.
    Func<string?>? composedOtherHosts;
    TaskCompletionSource restarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    TestRelay relay = null!;
    Device host = null!;
    ManageComposition composed = null!;
    UpdateService updates = null!;
    string token = "";
    string folder = "";
    HaltPolicySnapshot? policy;
    Exception? policyFailure;
    Func<CancellationToken, Task<HaltPolicySnapshot>>? readPolicy;
    string? headlessBlocker;

    public async Task InitializeAsync()
    {
        folder = Path.Combine(f.Root, "profile");
        Directory.CreateDirectory(folder);
        relay = await TestRelay.StartAsync();
        token = relay.TokenFor(1, "octo");
        host = await relay.ConnectAsync(token, "Test host", "host");
        host.Hub.JsonOptions = ProtocolJson.Options;
        Compose();
    }

    public async Task DisposeAsync()
    {
        await relay.DisposeAsync();
        f.Dispose();
    }

    // A host as Program composes one; another over the same folder is the host after a restart.
    // The app beside it reports an update ready and that it carries Update now, unless told not to.
    void Compose(HostSettings? settings = null, bool carries = true)
    {
        gate = new DeliveryGate(time);
        ManageService? made = null;
        restarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        composed = ManageComposition.For(settings ?? new HostSettings(true), host.Key, folder, gate, () => readOnly, null,
            () => { made!.HandingOver(); restarted.TrySetResult(); },
            new Notices(notices), "Test host", Log, time, otherHosts: () => composedOtherHosts is { } look ? look() : otherHost);
        made = composed.Manage;
        made.Start();
        made.Attach(host.Relay);
        updates = new UpdateService("0.4.0", Log, time)
        {
            ReadOnly = () => readOnly,
            ReadHaltPolicy = ct => readPolicy is { } read ? read(ct) : policyFailure is { } error ? Task.FromException<HaltPolicySnapshot>(error)
                : Task.FromResult(policy ?? new(new(1, """{"v":1,"halted":[]}""", []), time.GetUtcNow(), true)),
            Now = composed.UpdateNow(sessions, folder) with { HeadlessBlocker = _ => Task.FromResult(headlessBlocker) },
            DepartWait = TimeSpan.Zero,
        };
        updates.Attach(host.Relay);
        var service = new SessionService(sessions, new MachineInfo("host-id", "Test host", "windows", "0.4.0")) { ReadOnly = () => readOnly, Updates = updates, Manage = made };
        host.Hub.Handler = service.HandleAsync;
        updates.Report(app, new UpdateReport(Reported, null, carries));
    }

    void Log(string line) { lock (log) { log.Add(line); } }

    async Task<(Device Device, SecureChannel Channel)> OpenAsync(string name = "Phone", string kind = "pwa")
    {
        var device = await relay.ConnectAsync(token, name, kind);
        await device.Relay.WaitForPeerAsync(p => p.Id == host.Id, Bound);
        await host.Relay.WaitForPeerAsync(p => p.Id == device.Relay.DeviceId, Bound);
        return (device, await device.Hub.OpenAsync(host.Id));
    }

    SignedCommand Sign(P256KeyPair signer, object? args, string action = UpdateProtocol.NowAction, string? request = null, DateTimeOffset? issued = null, TimeSpan? lifetime = null)
    {
        var at = issued ?? time.GetUtcNow();
        var body = new CommandBody
        {
            V = 1,
            Action = action,
            Request = request ?? Guid.NewGuid().ToString(),
            Principal = new CommandPrincipal { Kind = "user", Device = Wire.DeviceId(signer.Public) },
            Target = new CommandTarget { Machine = host.Id },
            To = host.Id,
            IssuedAt = at.ToUnixTimeSeconds(),
            ExpiresAt = (at + (lifetime ?? TimeSpan.FromSeconds(60))).ToUnixTimeSeconds(),
            Args = args is null ? null : JsonSerializer.SerializeToElement(args, ProtocolJson.Options),
        };
        return SignedCommands.Sign(signer, host.Key.Public, body);
    }

    // An Update now's signed args: now, the release shown, and what was confirmed, if anything.
    static Dictionary<string, object> Args(UpdateBusy? accept = null, string release = Release)
    {
        var args = new Dictionary<string, object> { ["now"] = true, ["release"] = release };
        if (accept is not null) { args["accept"] = accept; }
        return args;
    }

    SignedCommand Press(Device phone, UpdateBusy? accept = null, string release = Release, DateTimeOffset? issued = null) =>
        Sign(phone.Key, Args(accept, release), issued: issued);

    static string RequestOf(SignedCommand command) =>
        JsonSerializer.Deserialize<CommandBody>(BlobFormat.FromBase64Url(command.Body)!, ProtocolJson.Options)!.Request;

    static async Task<UpdateCommandResult> SendAsync(SecureChannel ch, object data)
    {
        var response = await ch.RequestAsync(UpdateProtocol.Install, data, Bound);
        Assert.True(response.GetProperty("ok").GetBoolean(), response.GetRawText());
        return response.GetProperty("result").Deserialize<UpdateCommandResult>(ProtocolJson.Options)!;
    }

    static Task<UpdateCommandResult> PressAsync(SecureChannel ch, SignedCommand now) => SendAsync(ch, new UpdateCommand { Now = now });

    static async Task<UpdateState> StateAsync(SecureChannel ch)
    {
        var response = await ch.RequestAsync(UpdateProtocol.Get, new { }, Bound);
        Assert.True(response.GetProperty("ok").GetBoolean(), response.GetRawText());
        return response.GetProperty("result").Deserialize<UpdateState>(ProtocolJson.Options)!;
    }

    static async Task<ManageState> ManageStateAsync(SecureChannel ch)
    {
        var response = await ch.RequestAsync(ManageProtocol.Get, new { });
        Assert.True(response.GetProperty("ok").GetBoolean(), response.GetRawText());
        return response.GetProperty("result").Deserialize<ManageState>(ProtocolJson.Options)!;
    }

    // A press accepted and then left with: committed, the host fenced.
    async Task<string> UpdateNowAsync(Device phone, SecureChannel ch)
    {
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        var request = RequestOf(press);
        Assert.Equal(UpdateDepartureOutcome.Committed, (await updates.DepartAsync(request)).Outcome);
        return request;
    }

    // manage.restart through the relay, committed, and the host after it.
    async Task RemoteRestartAsync(Device phone, SecureChannel ch)
    {
        var response = await ch.RequestAsync(ManageProtocol.Restart, new ManageCommand { Command = Sign(phone.Key, null, ManageProtocol.Restart) });
        Assert.True(response.GetProperty("ok").GetBoolean(), response.GetRawText());
        Assert.Equal(ManageOutcome.Accepted, response.GetProperty("result").Deserialize<ManageResult>(ProtocolJson.Options)!.Outcome);
        await restarted.Task.WaitAsync(Bound);
        Compose();
    }

    static Session S(string id, SessionStatus status = SessionStatus.Idle, QuestionKind? question = null, string? title = null) => new()
    {
        Id = id,
        Agent = AgentKind.Copilot,
        Title = title,
        Status = question is null ? status : SessionStatus.Waiting,
        StatusSince = Now,
        UpdatedAt = Now,
        Activity = new Activity(),
        Question = question is { } kind ? new Question { Id = "q-" + id[..8], Kind = kind, Message = "Allow **shell**: rm -rf the-secret-folder?", AskedAt = Now } : null,
    };

    static string Id(int n) => $"00000000-0000-4000-8000-{n:D12}";

    static IReadOnlyList<Session> Many(int count, SessionStatus status = SessionStatus.Working, QuestionKind? question = null, int from = 0) =>
        [.. Enumerable.Range(from, count).Select(i => S(Id(i), status, question))];

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Unreadable_policy_refuses_batch_and_unacknowledged_single_presses(bool batch, bool uncheckedPolicy)
    {
        policy = new(null, null, false);
        updates.Report(app, new UpdateReport(Reported with { Policy = new(UpdatePolicyState.Ok, Now) }, null, true));
        var (phone, ch) = await OpenAsync();
        var args = Args();
        args["batch"] = batch;
        args["unchecked"] = uncheckedPolicy;
        var result = await PressAsync(ch, Sign(phone.Key, args));
        Assert.Equal(UpdateAck.Refused, result.Outcome);
        Assert.Equal("policy-unreadable", result.Code);
        Assert.Empty(updates.Asks);
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("future")]
    [InlineData("missing-body")]
    public async Task Invalid_policy_freshness_never_authorizes_a_batch(string state)
    {
        policy = state switch
        {
            "stale" => new(new(1, """{"v":1,"halted":[]}""", []), Now.AddHours(-7), true),
            "future" => new(new(1, """{"v":1,"halted":[]}""", []), Now.AddMinutes(1), true),
            _ => new(JsonSerializer.Deserialize<VerifiedHaltPolicy>("""{"Release":1,"Halted":[]}"""), Now, true),
        };
        var (phone, ch) = await OpenAsync();
        var args = Args();
        args["batch"] = true;
        Assert.Equal("policy-unreadable", (await PressAsync(ch, Sign(phone.Key, args))).Code);
        Assert.Empty(updates.Asks);
    }

    [Fact]
    public async Task An_unchecked_single_press_without_policy_is_accepted_with_a_warning()
    {
        policy = new(null, null, false);
        var (phone, ch) = await OpenAsync();
        var args = Args();
        args["unchecked"] = true;
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, Sign(phone.Key, args))).Outcome);
        Assert.Contains(log, line => line.Contains("Bad-release protection could not be checked on this machine", StringComparison.Ordinal));
    }

    // #3307: a person's press through the warning installs, and host.log says so, with whose press.
    [Theory]
    [InlineData("stale", "stale")]
    [InlineData("missing", "unreadable")]
    [InlineData("read-failure", "unreadable")]
    public async Task A_persons_press_through_the_warning_installs_and_the_log_says_the_protection_was_not_checked_and_who_pressed(string given, string said)
    {
        policy = given == "stale" ? new(new(1, """{"v":1,"halted":[]}""", []), Now.AddHours(-7), false) : new(null, null, false);
        if (given == "read-failure") { policyFailure = new IOException("unreadable policy storage"); }
        var (phone, ch) = await OpenAsync();
        var args = Args();
        args["unchecked"] = true;
        var press = Sign(phone.Key, args);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        Assert.Contains(log, l => l.StartsWith($"update now: Bad-release protection could not be checked on this machine ({said}); pwa ", StringComparison.Ordinal)
            && l.EndsWith(" pressed Update now through the warning", StringComparison.Ordinal));
        Assert.Equal(UpdateDepartureOutcome.Committed, (await updates.DepartAsync(RequestOf(press))).Outcome);
        var audit = Assert.Single(log, l => l.StartsWith("restart for update: 0.4.0 to 0.5.0, asked from pwa ", StringComparison.Ordinal));
        Assert.EndsWith($", bad-release protection {said}: the person pressed through the warning", audit, StringComparison.Ordinal);
    }

    // #10759: a headless session an update's stop would refuse for keeps an Update now from departing: it waits, nothing is committed (no
    // departure for the watchdog to find stuck and restart the host over) and the host keeps serving; once it is between turns, the same press departs.
    [Fact]
    public async Task An_update_now_a_headless_turn_would_refuse_waits_without_committing_a_departure()
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        headlessBlocker = "headless session 9f4b7b9c found turn ? open";
        var waiting = await updates.DepartAsync(RequestOf(press));
        Assert.Equal((UpdateDepartureOutcome.Waiting, UpdateWaitingCode.TurnRunning), (waiting.Outcome, waiting.Code));
        Assert.Equal(DepartureState.None, composed.Lifecycle.Departure.State);
        Assert.Contains("update now: not departing yet: headless session 9f4b7b9c found turn ? open", log);
        Assert.DoesNotContain(log, l => l.StartsWith("restart for update", StringComparison.Ordinal));

        headlessBlocker = null;
        Assert.Equal(UpdateDepartureOutcome.Committed, (await updates.DepartAsync(RequestOf(press))).Outcome);
    }

    // Anything without a person's press through the warning still refuses on a stale or unreadable policy.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_the_persons_warning_a_stale_or_unreadable_policy_still_refuses_and_nothing_installs(bool stale)
    {
        policy = stale ? new(new(1, """{"v":1,"halted":[]}""", []), Now.AddHours(-7), false) : new(null, null, false);
        var (phone, ch) = await OpenAsync();
        Assert.Equal("policy-unreadable", (await PressAsync(ch, Press(phone))).Code);
        Assert.Empty(updates.Asks);
        Assert.DoesNotContain(log, l => l.StartsWith("restart for update", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Known_halts_refuse_even_unchecked_presses_when_the_policy_is_stale(bool fresh)
    {
        policy = new(new(1, """{"v":1,"halted":["0.5.0"]}""", [Release]), fresh ? Now : Now.AddHours(-7), fresh);
        var (phone, ch) = await OpenAsync();
        var args = Args();
        args["unchecked"] = true;
        Assert.Equal("halted", (await PressAsync(ch, Sign(phone.Key, args))).Code);
        Assert.Empty(updates.Asks);
    }

    [Fact]
    public async Task A_policy_read_failure_cannot_erase_a_known_halt()
    {
        policy = new(new(1, """{"v":1,"halted":["0.5.0"]}""", [Release]), Now, true);
        var (phone, ch) = await OpenAsync();
        Assert.Equal("halted", (await PressAsync(ch, Press(phone))).Code);
        policyFailure = new IOException("unreadable policy storage");
        var args = Args();
        args["unchecked"] = true;
        Assert.Equal("halted", (await PressAsync(ch, Sign(phone.Key, args))).Code);
        Assert.Empty(updates.Asks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Policy_is_refreshed_before_departure_and_known_halts_still_win(bool halted)
    {
        var (phone, ch) = await OpenAsync();
        var args = Args();
        args["batch"] = true;
        args["unchecked"] = true;
        var press = Sign(phone.Key, args);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        policy = new(new(1, "{}", halted ? [Release] : []), Now.AddHours(-7), false);
        var result = await updates.DepartAsync(RequestOf(press));
        Assert.Equal(UpdateDepartureOutcome.Refused, result.Outcome);
        Assert.Equal(halted ? "halted" : "policy-unreadable", result.Code);
        Assert.False(restarted.Task.IsCompleted);
    }

    [Fact]
    public async Task Policy_that_expires_while_departure_is_prepared_refuses_before_commit()
    {
        policy = new(new(1, """{"v":1,"halted":[]}""", []), Now - ReleaseDiscovery.GithubRevalidateEvery + TimeSpan.FromSeconds(1), true);
        var (phone, ch) = await OpenAsync();
        var args = Args();
        args["batch"] = true;
        var press = Sign(phone.Key, args);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        composedOtherHosts = () => { time.Advance(TimeSpan.FromSeconds(2)); return null; };
        Assert.Equal("policy-unreadable", (await updates.DepartAsync(RequestOf(press))).Code);
        Assert.False(restarted.Task.IsCompleted);
    }

    // D3c, a slot install (KeepRunning): the same policy refusals as a departure (parity, Eng's ruling Dec 13).
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_slot_install_is_refused_by_the_same_policy_checks_as_a_departure(bool halted, bool keepRunning)
    {
        var (phone, ch) = await OpenAsync();
        var args = Args();
        args["batch"] = true;
        args["unchecked"] = true;
        var press = Sign(phone.Key, args);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        policy = new(new(1, "{}", halted ? [Release] : []), Now.AddHours(-7), false);

        var result = await updates.DepartAsync(RequestOf(press), keepRunning: keepRunning);

        Assert.Equal((UpdateDepartureOutcome.Refused, halted ? "halted" : "policy-unreadable"), (result.Outcome, result.Code));
        Assert.False(restarted.Task.IsCompleted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Policy_that_expires_while_a_slot_install_or_departure_is_prepared_refuses(bool keepRunning)
    {
        policy = new(new(1, """{"v":1,"halted":[]}""", []), Now - ReleaseDiscovery.GithubRevalidateEvery + TimeSpan.FromSeconds(1), true);
        var (phone, ch) = await OpenAsync();
        var args = Args();
        args["batch"] = true;
        var press = Sign(phone.Key, args);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        // Expires during the late look both take, after the lease.
        composedOtherHosts = () => { time.Advance(TimeSpan.FromSeconds(2)); return null; };

        Assert.Equal("policy-unreadable", (await updates.DepartAsync(RequestOf(press), keepRunning: keepRunning)).Code);
        Assert.False(restarted.Task.IsCompleted);
    }

    // Parity with the commit's last look: a lease that ran out during the late look refuses both, changed (try again).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_quiet_lease_that_expires_before_the_last_look_refuses_a_slot_install_as_a_departure(bool keepRunning)
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        composedOtherHosts = () => { time.Advance(LifecycleCoordinator.LeaseLifetime + TimeSpan.FromSeconds(1)); return null; };

        var result = await updates.DepartAsync(RequestOf(press), keepRunning: keepRunning);

        Assert.Equal((UpdateDepartureOutcome.Refused, "changed"), (result.Outcome, result.Code));
        Assert.False(restarted.Task.IsCompleted);
    }

    // Eng's one exception (Dec 13): another profile's host refuses a departure, never a slot install, which stops no host.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Another_profiles_host_refuses_a_departure_but_not_a_slot_install(bool keepRunning)
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        composedOtherHosts = () => "another profile's host (pid 77) runs from this installation";

        var result = await updates.DepartAsync(RequestOf(press), keepRunning: keepRunning);

        Assert.Equal(keepRunning ? (UpdateDepartureOutcome.Cleared, null) : (UpdateDepartureOutcome.Refused, UpdateCode.OtherProfile), (result.Outcome, result.Code));
    }

    // Every other refusal still applies: a machine made read-only since the press refuses both alike.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_machine_made_read_only_since_the_press_refuses_a_slot_install_as_a_departure(bool keepRunning)
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        readOnly = "a sign-in is in progress";

        var result = await updates.DepartAsync(RequestOf(press), keepRunning: keepRunning);

        Assert.Equal(UpdateDepartureOutcome.Refused, result.Outcome);
        Assert.NotNull(result.Code);
        Assert.False(restarted.Task.IsCompleted);
    }

    [Fact]
    public async Task A_cleared_slot_install_announces_commits_and_stops_nothing_and_lets_the_lease_go()
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);

        Assert.Equal(UpdateDepartureOutcome.Cleared, (await updates.DepartAsync(RequestOf(press), keepRunning: true)).Outcome);

        Assert.False(restarted.Task.IsCompleted);
        // The press is spent: neither mode can go on it again.
        foreach (var again in new[] { true, false }) { Assert.Equal("changed", (await updates.DepartAsync(RequestOf(press), keepRunning: again)).Code); }
        // The lease went: a departure for another press can take it at once.
        await UpdateNowAsync(phone, ch);
    }

    // #6516: a caller that stops waiting never cancels the host's renewal, nor spends the accepted
    // press: the renewal finishes, and the next departure goes on that press with no second one.
    [Fact]
    public async Task A_departure_whose_caller_stops_waiting_keeps_the_renewal_and_the_press()
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        var renewal = new TaskCompletionSource<HaltPolicySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var given = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        readPolicy = ct => { given.TrySetResult(ct); return renewal.Task; };
        using var closed = new CancellationTokenSource();
        var leaving = updates.DepartAsync(RequestOf(press), closed.Token);
        var token = await given.Task.WaitAsync(Bound);

        closed.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving.WaitAsync(Bound));
        Assert.False(token.IsCancellationRequested);
        readPolicy = null;
        var again = updates.DepartAsync(RequestOf(press));
        Assert.False(again.IsCompleted);
        renewal.SetResult(new(new(1, """{"v":1,"halted":[]}""", []), time.GetUtcNow(), true));
        Assert.Equal(UpdateDepartureOutcome.Committed, (await again.WaitAsync(Bound)).Outcome);
    }

    // #6516: an accepted press whose departure finds a renewal failed for now (a timeout) waits for
    // its retry and goes on with no second press; a known halt refuses at once, and a batch never
    // goes on a policy that stays stale past PolicyWait. Reads: the retry's, and the last before commit.
    [Theory]
    [InlineData("recovers")]
    [InlineData("halted")]
    [InlineData("stays-stale")]
    public async Task A_departure_waits_for_a_renewal_due_again_and_goes_on_without_a_second_press(string then)
    {
        var (phone, ch) = await OpenAsync();
        var args = Args();
        args["batch"] = true;
        var press = Sign(phone.Key, args);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        var reads = 0;
        readPolicy = _ => Task.FromResult(++reads > 1 && then == "recovers" ? new HaltPolicySnapshot(new(1, "{}", []), time.GetUtcNow(), true)
            : new HaltPolicySnapshot(new(1, "{}", then == "halted" ? [Release] : []), Now.AddHours(-7), false)
            { Phase = HaltPolicyPhase.RetryPending, RetryAt = time.GetUtcNow() + ReleaseDiscovery.FirstBackoff });

        var leaving = updates.DepartAsync(RequestOf(press));
        for (var i = 0; i < 60 && !leaving.IsCompleted; i++) { time.Advance(TimeSpan.FromSeconds(5)); await Task.Delay(20); }
        var result = await leaving.WaitAsync(Bound);

        Assert.Equal(then switch { "recovers" => (UpdateDepartureOutcome.Committed, (string?)null, 3), "halted" => (UpdateDepartureOutcome.Refused, "halted", 1),
            _ => (UpdateDepartureOutcome.Refused, "policy-unreadable", 3) }, (result.Outcome, result.Code, reads));
    }

    // #6516: a cancellation the lease answers as a result, before any commit, gives the accepted
    // press back as a thrown one does: the next departure goes on it with no second press.
    [Fact]
    public async Task A_departure_cancelled_as_its_lease_is_asked_for_gives_the_press_back()
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        using var closed = new CancellationTokenSource();
        readPolicy = _ =>
        {
            closed.Cancel();
            return Task.FromResult(new HaltPolicySnapshot(new(1, """{"v":1,"halted":[]}""", []), time.GetUtcNow(), true));
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => updates.DepartAsync(RequestOf(press), closed.Token));

        Assert.False(restarted.Task.IsCompleted);
        readPolicy = null;
        Assert.Equal(UpdateDepartureOutcome.Committed, (await updates.DepartAsync(RequestOf(press))).Outcome);
    }

    // #6516: a retry due near PolicyWait's edge whose renewal runs past DepartBound never commits
    // after the app stops waiting: the press goes back to waiting, kept, and the next attempt goes on.
    [Fact]
    public async Task A_departure_that_would_outrun_the_apps_wait_goes_back_to_waiting_with_its_press()
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        var reads = 0;
        async Task<HaltPolicySnapshot> Slow()
        {
            await Task.Delay(TimeSpan.FromSeconds(40), time);
            return new(new(1, "{}", []), time.GetUtcNow(), true);
        }
        readPolicy = _ => ++reads == 1
            ? Task.FromResult(new HaltPolicySnapshot(new(1, "{}", []), Now.AddHours(-7), false)
                { Phase = HaltPolicyPhase.RetryPending, RetryAt = time.GetUtcNow() + TimeSpan.FromSeconds(115) })
            : Slow();

        var leaving = updates.DepartAsync(RequestOf(press));
        for (var i = 0; i < 60 && !leaving.IsCompleted; i++) { time.Advance(TimeSpan.FromSeconds(5)); await Task.Delay(20); }
        var result = await leaving.WaitAsync(Bound);

        Assert.Equal((UpdateDepartureOutcome.Waiting, UpdateWaitingCode.Unknown, 2), (result.Outcome, result.Code, reads));
        Assert.False(restarted.Task.IsCompleted);
        readPolicy = null;
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(UpdateDepartureOutcome.Committed, (await updates.DepartAsync(RequestOf(press)).WaitAsync(Bound)).Outcome);
    }

    [Fact]
    public async Task Update_now_on_a_quiet_machine_is_accepted_on_one_press()
    {
        var (phone, ch) = await OpenAsync();
        var offered = await StateAsync(ch);
        Assert.True(offered.CanUpdateNow);
        Assert.Equal((0, 0), (offered.Busy!.Working, offered.Busy.Waiting));

        var press = Press(phone);
        var result = await PressAsync(ch, press);

        Assert.Equal(UpdateAck.Accepted, result.Outcome);
        var ask = Assert.Single(updates.Asks);
        Assert.Equal((RequestOf(press), UpdateAskKind.Install, Release), (ask.Request, ask.Kind, ask.Now!.Release));
        Assert.Null(ask.Now.Accept);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(Now.ToUnixTimeSeconds()) + UpdateProtocol.NowLife, ask.Now.Until);
        Assert.True(File.Exists(Path.Combine(folder, "update-now.json")));

        var departure = await updates.DepartAsync(ask.Request);
        Assert.Equal(UpdateDepartureOutcome.Committed, departure.Outcome);
        Assert.Contains(log, l => l.StartsWith("restart for update: 0.4.0 to 0.5.0, asked from pwa ", StringComparison.Ordinal));
        Assert.Single(notices, n => n.Contains("was updated now to 0.5.0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_apps_departure_op_answers_committed_with_the_departure_and_again_for_the_same_press()
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);

        var left = await updates.DepartForAppAsync(RequestOf(press));

        Assert.Equal(UpdateDepartOutcome.Committed, left.Outcome);
        Assert.False(string.IsNullOrEmpty(left.Transition));
        Assert.Equal(left, await updates.DepartForAppAsync(RequestOf(press)));
        // The app's host.stop, which follows, still takes the host's stop fence: the departure's
        // own fence doesn't keep the host from stopping.
        using var stop = await gate.PrepareStopAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(stop);
    }

    [Fact]
    public async Task Update_now_with_a_turn_running_and_no_accept_is_answered_confirm_and_asks_the_app_nothing()
    {
        sessions.Set(S(Id(1), SessionStatus.Working));
        var (phone, ch) = await OpenAsync();

        var result = await PressAsync(ch, Press(phone));

        Assert.Equal(UpdateAck.Confirm, result.Outcome);
        Assert.Equal((1, 0), (result.State!.Busy!.Working, result.State.Busy.Waiting));
        Assert.Equal(new UpdateBusySession(Id(1), UpdateBusyState.Working), Assert.Single(result.State.Busy.Sessions!));
        Assert.Empty(updates.Asks);
    }

    [Fact]
    public async Task A_confirmed_update_covers_turn_churn_and_new_sessions_at_the_press_and_both_departure_checks()
    {
        sessions.Set(S(Id(1), SessionStatus.Working));
        var (phone, ch) = await OpenAsync();
        var shown = (await StateAsync(ch)).Busy!;
        // Another turn starts after the confirmation was shown, before the press.
        sessions.Set(S(Id(1), SessionStatus.Working), S(Id(2), SessionStatus.Working));

        var result = await PressAsync(ch, Press(phone, shown));

        Assert.Equal(UpdateAck.Accepted, result.Outcome);
        sessions.Set(S(Id(2), SessionStatus.Working), S(Id(3), SessionStatus.Working));
        composedOtherHosts = () =>
        {
            sessions.Set(S(Id(4), SessionStatus.Working), S(Id(5), SessionStatus.Working), S(Id(6), SessionStatus.Working));
            return null;
        };

        Assert.Equal(UpdateDepartureOutcome.Committed, (await updates.DepartAsync(Assert.Single(updates.Asks).Request)).Outcome);
    }

    [Fact]
    public void With_40_busy_sessions_confirmation_covers_more_turns_and_new_questions()
    {
        var busy = Many(40);
        var accept = UpdateBusyView.Of(busy, false).Shown();
        Assert.Equal((32, (int?)0, (int?)8), (accept.Sessions!.Count, accept.MoreApprovals, accept.MoreOther));
        Assert.Null(UpdateNowRules.Check(accept));

        Assert.Equal(UpdateBusyView.Cover.Covered, UpdateBusyView.Of(busy, false).CoveredBy(accept));
        Assert.Equal(UpdateBusyView.Cover.Covered, UpdateBusyView.Of([.. busy, S(Id(40), SessionStatus.Working)], false).CoveredBy(accept));
        var asked = busy.Select((s, i) => i == 0 ? S(s.Id, question: QuestionKind.Form) : s).ToList();
        Assert.Equal(UpdateBusyView.Cover.Covered, UpdateBusyView.Of(asked, false).CoveredBy(accept));
    }

    [Theory]
    [InlineData(QuestionKind.Approval)]
    [InlineData(QuestionKind.Form)]
    public async Task A_confirmed_update_goes_ahead_when_a_new_unlisted_prompt_appears_before_the_press(QuestionKind kind)
    {
        sessions.Set(S(Id(1), SessionStatus.Working));
        var (phone, ch) = await OpenAsync();
        var shown = (await StateAsync(ch)).Busy!;
        sessions.Set(S(Id(2), question: kind));

        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, Press(phone, shown))).Outcome);
        Assert.Equal(UpdateDepartureOutcome.Committed, (await updates.DepartAsync(Assert.Single(updates.Asks).Request)).Outcome);
    }

    [Theory]
    [InlineData(QuestionKind.Approval, false)]
    [InlineData(QuestionKind.Approval, true)]
    [InlineData(QuestionKind.Form, false)]
    [InlineData(QuestionKind.Form, true)]
    public async Task A_confirmed_update_goes_ahead_when_a_new_unlisted_prompt_appears_at_either_departure_check(QuestionKind kind, bool late)
    {
        sessions.Set(S(Id(1), SessionStatus.Working));
        var (phone, ch) = await OpenAsync();
        var press = Press(phone, (await StateAsync(ch)).Busy!);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        if (late) { composedOtherHosts = () => { sessions.Set(S(Id(2), question: kind)); return null; }; }
        else { sessions.Set(S(Id(2), question: kind)); }

        Assert.Equal(UpdateDepartureOutcome.Committed, (await updates.DepartAsync(RequestOf(press))).Outcome);
        Compose();
        Assert.Equal(Shared, (await ManageStateAsync(ch)).Restarts.Left);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task A_confirmed_update_goes_ahead_when_discovery_becomes_unknown_before_or_after_the_press(bool beforePress, bool late)
    {
        sessions.Set(S(Id(1), SessionStatus.Working));
        var held = new DiscoveryHeld("the claude processes could not be listed", [AgentKind.Claude]);
        var (phone, ch) = await OpenAsync();
        var press = Press(phone, (await StateAsync(ch)).Busy!);
        if (beforePress) { sessions.Held = held; }
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        if (late) { composedOtherHosts = () => { sessions.Held = held; return null; }; }
        else { sessions.Held = held; }

        var departure = await updates.DepartAsync(RequestOf(press));

        Assert.Equal(UpdateDepartureOutcome.Committed, departure.Outcome);
        Assert.Null(departure.Code);
    }

    [Fact]
    public void With_more_than_32_busy_confirmation_covers_an_unlisted_turn_gaining_an_approval()
    {
        IReadOnlyList<Session> busy = [S(Id(0), question: QuestionKind.Approval), .. Many(39, from: 1)];
        var accept = UpdateBusyView.Of(busy, false).Shown();
        Assert.Equal(((int?)0, (int?)8), (accept.MoreApprovals, accept.MoreOther));
        Assert.Equal(new UpdateBusySession(Id(0), UpdateBusyState.Approval), accept.Sessions![0]);

        // A listed approval clears while an unlisted turn gains one: the person already chose
        // Update anyway, so changed prompts must not hold the update.
        var now = busy.Select(s => s.Id == Id(0) ? S(s.Id, SessionStatus.Idle) : s.Id == Id(39) ? S(s.Id, question: QuestionKind.Approval) : s).ToList();

        Assert.Equal(UpdateBusyView.Cover.Covered, UpdateBusyView.Of(now, false).CoveredBy(accept));
    }

    [Fact]
    public void With_32_listed_approvals_confirmation_covers_a_left_out_question_becoming_an_approval()
    {
        IReadOnlyList<Session> busy = [.. Many(32, question: QuestionKind.Approval), S(Id(32), question: QuestionKind.Form)];
        var accept = UpdateBusyView.Of(busy, false).Shown();
        Assert.Equal((32, (int?)0, (int?)1), (accept.Sessions!.Count, accept.MoreApprovals, accept.MoreOther));
        Assert.Equal(UpdateBusyView.Cover.Covered, UpdateBusyView.Of(busy, false).CoveredBy(accept));

        IReadOnlyList<Session> now = [.. Many(32, question: QuestionKind.Approval), S(Id(32), question: QuestionKind.Approval)];

        Assert.Equal(UpdateBusyView.Cover.Covered, UpdateBusyView.Of(now, false).CoveredBy(accept));
    }

    [Fact]
    public async Task An_accept_with_left_out_numbers_and_a_short_list_or_moreApprovals_beside_a_listed_question_or_turn_is_refused_bad_args()
    {
        var (phone, ch) = await OpenAsync();
        var short_ = new UpdateBusy { Working = 3, Waiting = 0, Sessions = [new(Id(1), UpdateBusyState.Working), new(Id(2), UpdateBusyState.Working)], MoreOther = 1 };
        List<UpdateBusySession> listed = [.. Enumerable.Range(0, 31).Select(i => new UpdateBusySession(Id(i), UpdateBusyState.Approval))];
        var besideQuestion = new UpdateBusy { Working = 0, Waiting = 33, Sessions = [.. listed, new(Id(31), UpdateBusyState.Question)], MoreApprovals = 1 };
        var besideTurn = new UpdateBusy { Working = 1, Waiting = 32, Sessions = [.. listed, new(Id(31), UpdateBusyState.Working)], MoreApprovals = 1 };

        foreach (var accept in new[] { short_, besideQuestion, besideTurn })
        {
            var result = await PressAsync(ch, Press(phone, accept));
            Assert.Equal((UpdateAck.Refused, ManageReason.BadArgs), (result.Outcome, result.Code));
        }
        Assert.Empty(updates.Asks);
    }

    [Fact]
    public async Task Update_now_is_refused_on_a_read_only_machine_reads_included()
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        readOnly = "delivery.readOnly is set in config.json";

        foreach (var (op, data) in new (string, object)[] { (UpdateProtocol.Get, new { }), (UpdateProtocol.Install, new UpdateCommand { Now = Press(phone) }) })
        {
            var response = await ch.RequestAsync(op, data);
            Assert.False(response.GetProperty("ok").GetBoolean(), op);
            Assert.Contains("read-only", response.GetProperty("error").GetString());
        }
        // The press taken before it turned read-only never leaves for it.
        Assert.Equal((UpdateDepartureOutcome.Refused, ManageReason.ReadOnly), Outcome(await updates.DepartAsync(RequestOf(press))));
        AssertServing();
    }

    [Fact]
    public async Task Update_now_is_refused_with_remote_management_off()
    {
        Compose(new HostSettings(true) { RemoteManage = false });
        var (phone, ch) = await OpenAsync();
        var state = await StateAsync(ch);
        Assert.False(state.CanUpdateNow);
        Assert.Equal(UpdateNowWhy.Disabled, state.UpdateNowWhy);

        var result = await PressAsync(ch, Press(phone));

        Assert.Equal((UpdateAck.Refused, ManageReason.Disabled), (result.Outcome, result.Code));
        Assert.Empty(updates.Asks);
        // Install still works.
        Assert.Equal(UpdateAck.Accepted, (await SendAsync(ch, new UpdateCommand(Guid.NewGuid().ToString()))).Outcome);
    }

    [Fact]
    public async Task Update_now_from_this_machines_own_app_is_refused()
    {
        var (own, ch) = await OpenAsync("This machine's app", "app");
        composed.Manage.NoteLocalApp(own.Id);

        var result = await PressAsync(ch, Press(own));

        Assert.Equal((UpdateAck.Refused, ManageReason.LocalDevice), (result.Outcome, result.Code));
        Assert.Empty(updates.Asks);
    }

    [Fact]
    public async Task An_Update_now_signed_more_than_two_minutes_ago_is_refused()
    {
        var (phone, ch) = await OpenAsync();

        var old = await PressAsync(ch, Press(phone, issued: time.GetUtcNow() - TimeSpan.FromMinutes(2) - TimeSpan.FromSeconds(1)));
        var long_ = await PressAsync(ch, Sign(phone.Key, Args(), lifetime: TimeSpan.FromMinutes(3)));

        Assert.Equal((UpdateAck.Refused, ManageReason.Expired), (old.Outcome, old.Code));
        Assert.Equal((UpdateAck.Refused, ManageReason.Expired), (long_.Outcome, long_.Code));
        Assert.Empty(updates.Asks);
    }

    // Eng's conditions for dropping Update now's cap: Update now stays a person's signed press (never another machine's host, where an
    // agent acts), and manage.restart keeps the remote-restart cap exactly as it was. Update nows spend none of it, so a
    // person's remote restarts get every slot, and the one past them is still refused.
    [Fact]
    public async Task Without_its_cap_Update_now_is_still_a_persons_press_only_and_manage_restart_keeps_its_cap()
    {
        var (phone, ch) = await OpenAsync();
        await UpdateNowAsync(phone, ch);
        Compose();
        await UpdateNowAsync(phone, ch);
        Compose();
        for (var i = 0; i < Shared; i++) { await RemoteRestartAsync(phone, ch); }

        var response = await ch.RequestAsync(ManageProtocol.Restart, new ManageCommand { Command = Sign(phone.Key, null, ManageProtocol.Restart) });
        var capped = response.GetProperty("result").Deserialize<ManageResult>(ProtocolJson.Options)!;
        Assert.Equal((ManageOutcome.Refused, ManageReason.RateLimited), (capped.Outcome, capped.Reason));

        var asks = updates.Asks.Count;
        var (box, boxCh) = await OpenAsync("Box", "host");
        var refused = await PressAsync(boxCh, Press(box));
        Assert.Equal(UpdateAck.Refused, refused.Outcome);
        Assert.Equal(asks, updates.Asks.Count);
    }

    [Fact]
    public async Task Update_now_spends_no_restart_slot()
    {
        var (phone, ch) = await OpenAsync();

        for (var i = 0; i < 3; i++)
        {
            await UpdateNowAsync(phone, ch);
            Compose();
            Assert.Equal(Shared, (await ManageStateAsync(ch)).Restarts.Left);
        }
    }

    // Owner, Dec 14 15:09: updates are taken as often as they are offered. Past what the old caps allowed (Update now's own
    // 1 in 6 hours and the shared remote-restart cap, spent here), an Update now is still an Update now and spends nothing.
    [Fact]
    public async Task Past_the_old_restart_caps_Update_now_is_still_offered_and_spends_no_slot()
    {
        var (phone, ch) = await OpenAsync();
        await UpdateNowAsync(phone, ch);
        Compose();
        await UpdateNowAsync(phone, ch);
        Compose();
        await RemoteRestartAsync(phone, ch);
        var counters = File.ReadAllText(Path.Combine(folder, ManageService.FileName));

        var state = await StateAsync(ch);
        var press = Press(phone);
        var result = await PressAsync(ch, press);

        Assert.Equal((true, (string?)null, (DateTimeOffset?)null), (state.CanUpdateNow, state.UpdateNowWhy, state.UpdateNowAt));
        Assert.Equal(UpdateAck.Accepted, result.Outcome);
        Assert.NotNull(Assert.Single(updates.Asks).Now);
        Assert.Equal(UpdateDepartureOutcome.Committed, (await updates.DepartAsync(RequestOf(press))).Outcome);
        Assert.Equal(counters, File.ReadAllText(Path.Combine(folder, ManageService.FileName)));
    }

    [Fact]
    public async Task An_Update_now_past_three_presses_names_when_the_oldest_press_ages_out_and_the_guard_ends_at_that_instant()
    {
        sessions.Set(S(Id(1), SessionStatus.Working));
        var (phone, ch) = await OpenAsync();
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(UpdateAck.Confirm, (await PressAsync(ch, Press(phone))).Outcome);
            time.Advance(TimeSpan.FromSeconds(30));
        }

        var limited = await PressAsync(ch, Press(phone));

        Assert.Equal((UpdateAck.Refused, ManageReason.RateLimited), (limited.Outcome, limited.Code));
        Assert.Equal(Now + TimeSpan.FromMinutes(10), limited.RetryAt);
        Assert.Empty(updates.Asks);
        time.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(90));
        var allowed = await PressAsync(ch, Press(phone));
        Assert.Equal(UpdateAck.Confirm, allowed.Outcome);
        Assert.Null(allowed.RetryAt);
    }

    [Fact]
    public async Task A_remote_restart_never_spends_Update_nows_own_slot()
    {
        var (phone, ch) = await OpenAsync();
        await RemoteRestartAsync(phone, ch);
        Assert.Equal(Shared - 1, (await ManageStateAsync(ch)).Restarts.Left);

        await UpdateNowAsync(phone, ch);
        Compose();

        // The Update now took no slot: the shared one left is untouched.
        Assert.Equal(Shared - 1, (await ManageStateAsync(ch)).Restarts.Left);
    }

    // A remote restart taking the last shared slot while an Update now downloads never refuses it: updates spend no slot.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_remote_restart_taking_the_last_shared_slot_never_refuses_an_Update_now(bool keepRunning)
    {
        var (phone, ch) = await OpenAsync();
        await UpdateNowAsync(phone, ch);
        Compose();
        await RemoteRestartAsync(phone, ch);
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        time.Advance(TimeSpan.FromMinutes(1));
        await RemoteRestartAsync(phone, ch);

        Assert.Equal(keepRunning ? UpdateDepartureOutcome.Cleared : UpdateDepartureOutcome.Committed,
            (await updates.DepartAsync(RequestOf(press), keepRunning: keepRunning)).Outcome);
        Assert.Equal(0, (await ManageStateAsync(ch)).Restarts.Left);
    }

    // With no restart slot left and the policy running out at the late look, the policy answers: no cap comes first.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task With_no_restart_left_and_a_policy_running_out_late_the_policy_answers(bool keepRunning)
    {
        var (phone, ch) = await OpenAsync();
        await UpdateNowAsync(phone, ch);
        Compose();
        await RemoteRestartAsync(phone, ch);
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        time.Advance(TimeSpan.FromMinutes(1));
        await RemoteRestartAsync(phone, ch);
        policy = new(new(1, """{"v":1,"halted":[]}""", []), time.GetUtcNow() - ReleaseDiscovery.GithubRevalidateEvery + TimeSpan.FromSeconds(1), true);
        composedOtherHosts = () => { time.Advance(TimeSpan.FromSeconds(2)); return null; };

        Assert.Equal((UpdateDepartureOutcome.Refused, UpdateCode.PolicyUnreadable), Outcome(await updates.DepartAsync(RequestOf(press), keepRunning: keepRunning)));
    }

    [Fact]
    public async Task Busy_names_a_waiting_approval_as_an_approval_and_never_carries_any_text()
    {
        sessions.Set(S(Id(1), question: QuestionKind.Approval, title: "The secret project"), S(Id(2), question: QuestionKind.Form), S(Id(3), SessionStatus.Working));
        var (_, ch) = await OpenAsync();

        var response = await ch.RequestAsync(UpdateProtocol.Get, new { }, Bound);
        var busy = response.GetProperty("result").Deserialize<UpdateState>(ProtocolJson.Options)!.Busy!;

        Assert.Equal(
            [new UpdateBusySession(Id(1), UpdateBusyState.Approval), new UpdateBusySession(Id(2), UpdateBusyState.Question), new UpdateBusySession(Id(3), UpdateBusyState.Working)],
            busy.Sessions);
        Assert.Equal((1, 2), (busy.Working, busy.Waiting));
        var wire = response.GetRawText();
        Assert.DoesNotContain("secret", wire, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("shell", wire, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_departure_is_refused_while_an_answer_is_being_typed_and_nothing_is_typed_twice()
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        await gate.WaitToTypeAsync();

        var departure = await updates.DepartAsync(RequestOf(press));

        Assert.Equal((UpdateDepartureOutcome.Refused, ManageReason.NotQuiet), Outcome(departure));
        // The answer being typed was never cut off, so there is nothing to type again; the host serves on.
        gate.DoneTyping();
        using var next = gate.TryEnterDelivery();
        Assert.NotNull(next);
        Assert.DoesNotContain(log, l => l.StartsWith("restart for update", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_Update_now_press_with_no_signed_request_is_refused_never_taken_as_an_Install()
    {
        var (phone, ch) = await OpenAsync();
        var unsigned = Press(phone) with { Mac = "" };
        var malformed = await ch.RequestAsync(UpdateProtocol.Install, new { now = "install it now" });
        var empty = await PressAsync(ch, new SignedCommand { Body = "", By = "", Mac = "" });
        var noMac = await PressAsync(ch, unsigned);

        Assert.False(malformed.GetProperty("ok").GetBoolean());
        Assert.Equal((UpdateAck.Refused, ManageReason.BadSignature), (empty.Outcome, empty.Code));
        Assert.Equal((UpdateAck.Refused, ManageReason.BadSignature), (noMac.Outcome, noMac.Code));
        Assert.Empty(updates.Asks);
    }

    [Fact]
    public async Task A_plain_Install_cant_be_replayed_as_an_Update_now()
    {
        var (phone, ch) = await OpenAsync();
        var request = Guid.NewGuid().ToString();
        Assert.Equal(UpdateAck.Accepted, (await SendAsync(ch, new UpdateCommand(request))).Outcome);
        Assert.Null(Assert.Single(updates.Asks).Now);

        // Its request was never signed: the host leaves for no such press.
        Assert.Equal((UpdateDepartureOutcome.Refused, ManageReason.Changed), Outcome(await updates.DepartAsync(request)));
        // Nor does a signature for anything else pass as one.
        var restart = await PressAsync(ch, Sign(phone.Key, null, ManageProtocol.Restart, request));
        Assert.Equal((UpdateAck.Refused, ManageReason.BadSignature), (restart.Outcome, restart.Code));
        Assert.Null(Assert.Single(updates.Asks).Now);
    }

    [Fact]
    public async Task A_turn_started_after_acceptance_does_not_send_the_Update_now_back_to_waiting()
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        sessions.Set(S(Id(1), SessionStatus.Working));

        var departure = await updates.DepartAsync(RequestOf(press));

        Assert.Equal((UpdateDepartureOutcome.Committed, null), Outcome(departure));
        Assert.Equal(SessionStatus.Working, sessions.Get(Id(1))!.Status);
    }

    [Fact]
    public async Task A_request_the_host_verified_is_refused_as_the_same_press_after_the_host_restarts()
    {
        var (phone, ch) = await OpenAsync();
        // Pressed for a release no longer offered: refused, and recorded.
        var stale = Press(phone, release: "0.4.9");
        Assert.Equal(UpdateCode.ReleaseChanged, (await PressAsync(ch, stale)).Code);
        var taken = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, taken)).Outcome);
        updates.Report(app, new UpdateReport(Reported, [RequestOf(taken)], true));

        Compose();
        updates.Report(app, new UpdateReport(Reported with { Available = "0.4.9" }, null, true));
        var again = await PressAsync(ch, stale);
        var resent = await PressAsync(ch, taken);

        Assert.Equal((UpdateAck.Refused, UpdateCode.ReleaseChanged), (again.Outcome, again.Code));
        // Taken before the restart, it is never handed to the app again.
        Assert.Equal(UpdateAck.Accepted, resent.Outcome);
        Assert.Empty(updates.Asks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unacknowledged_Update_now_is_dispatched_after_its_transport_lifetime_without_a_new_press(bool restart)
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        var request = RequestOf(press);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);

        time.Advance(UpdateProtocol.NowLife + TimeSpan.FromHours(1));
        if (restart) { Compose(); }
        Assert.Equal(request, Assert.Single(updates.Asks).Request);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        Assert.Single(updates.Asks);

        updates.Report(app, new UpdateReport(Reported, [request], true));
        Compose();
        Assert.Empty(updates.Asks);
        Assert.Equal(UpdateDepartureOutcome.Committed, (await updates.DepartAsync(request)).Outcome);
        Assert.Equal(UpdateDepartureOutcome.Committed, (await updates.DepartAsync(request)).Outcome);
        Assert.Single(log, l => l.StartsWith("restart for update", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_Update_now_waits_for_a_capable_app_instead_of_losing_its_dispatch()
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        updates.Report(app, new UpdateReport(Reported, null, false));
        Assert.Empty(updates.Asks);

        time.Advance(UpdateProtocol.NowLife + TimeSpan.FromMinutes(1));
        var changed = 0;
        updates.AsksChanged += () => changed++;
        updates.Report(app, new UpdateReport(Reported, null, true));

        Assert.Equal(RequestOf(press), Assert.Single(updates.Asks).Request);
        Assert.Equal(1, changed);
    }

    [Fact]
    public async Task An_Update_now_is_not_accepted_when_its_durable_dispatch_cannot_be_written()
    {
        var (phone, ch) = await OpenAsync();
        var previous = Press(phone);
        var request = RequestOf(previous);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, previous)).Outcome);
        updates.Report(app, new UpdateReport(Reported with
        {
            Phase = UpdatePhase.Waiting,
            Request = request,
            RequestNow = true,
        }, [request], true));
        sessions.OnSnapshot = () => BlockWrites("update-now.json");

        var result = await PressAsync(ch, Press(phone));

        Assert.Equal((UpdateAck.Refused, ManageReason.Unavailable), (result.Outcome, result.Code));
        Assert.Empty(updates.Asks);
        Assert.Contains(log, l => l.Contains("could not be written", StringComparison.Ordinal));
        UnblockWrites("update-now.json");
        Assert.Equal(UpdateDepartureOutcome.Committed, (await updates.DepartAsync(request)).Outcome);
    }

    [Fact]
    public async Task An_Update_now_acknowledgement_that_cannot_be_saved_keeps_its_dispatch_for_retry()
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        var request = RequestOf(press);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        BlockWrites("update-now.json");

        Assert.Throws<InvalidOperationException>(() => updates.Report(app, new UpdateReport(Reported, [request], true)));
        Assert.Equal(request, Assert.Single(updates.Asks).Request);
        UnblockWrites("update-now.json");
        updates.Report(app, new UpdateReport(Reported, [request], true));
        Compose();
        Assert.Empty(updates.Asks);
    }

    [Fact]
    public async Task Becoming_read_only_cancels_an_undispatched_Update_now_across_host_restart()
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        readOnly = "read-only";
        Assert.Empty(updates.Asks);

        readOnly = null;
        Compose();

        Assert.Empty(updates.Asks);
        Assert.Equal((UpdateDepartureOutcome.Refused, ManageReason.Changed), Outcome(await updates.DepartAsync(RequestOf(press))));
    }

    [Fact]
    public async Task Read_only_status_withholds_dispatch_and_retries_a_cancellation_that_cannot_be_written()
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        BlockWrites("update-now.json");
        readOnly = "read-only";

        Assert.Empty(updates.Asks);
        Assert.Contains(log, l => l.Contains("could not be written", StringComparison.Ordinal));
        UnblockWrites("update-now.json");
        Assert.Empty(updates.Asks);
        readOnly = null;
        Compose();

        Assert.Empty(updates.Asks);
        Assert.Equal((UpdateDepartureOutcome.Refused, ManageReason.Changed), Outcome(await updates.DepartAsync(RequestOf(press))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_retained_dispatch_with_a_changed_signature_or_request_is_not_handed_to_the_app(bool changedRequest)
    {
        var (phone, ch) = await OpenAsync();
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, Press(phone))).Outcome);
        var path = Path.Combine(folder, "update-now.json");
        var saved = JsonNode.Parse(File.ReadAllText(path))!;
        var entry = saved["presses"]![0]!;
        if (changedRequest) { entry["request"] = Id(3); }
        else { entry["command"]!["mac"] = "invalid"; }
        File.WriteAllText(path, saved.ToJsonString());

        Compose();

        Assert.Empty(updates.Asks);
        Assert.Contains(log, l => l == "update now: a retained dispatch did not verify and was not handed to the app");
    }

    [Fact]
    public async Task A_press_carrying_request_beside_now_is_refused_bad_args()
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);

        var result = await SendAsync(ch, new UpdateCommand(RequestOf(press)) { Now = press });

        Assert.Equal((UpdateAck.Refused, ManageReason.BadArgs), (result.Outcome, result.Code));
        Assert.Empty(updates.Asks);
    }

    [Fact]
    public async Task An_accepted_Update_now_outlives_its_15_minutes_and_a_host_restart_departing_once_without_a_new_press()
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);

        time.Advance(UpdateProtocol.NowLife + TimeSpan.FromHours(1));
        Compose();
        updates.Report(app, new UpdateReport(Reported, null, true));

        Assert.Equal((UpdateDepartureOutcome.Committed, null), Outcome(await updates.DepartAsync(RequestOf(press))));
        // Replayed, it is answered the same and does no work twice.
        Assert.Equal((UpdateDepartureOutcome.Committed, null), Outcome(await updates.DepartAsync(RequestOf(press))));
        Assert.Single(log, l => l.StartsWith("restart for update", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_accepted_Update_now_past_its_15_minutes_still_ends_on_the_owners_kill_switch()
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);

        time.Advance(UpdateProtocol.NowLife);
        Compose(new HostSettings(true) { RemoteManage = false });
        updates.Report(app, new UpdateReport(Reported, null, true));

        Assert.Equal((UpdateDepartureOutcome.Refused, ManageReason.Disabled), Outcome(await updates.DepartAsync(RequestOf(press))));
        AssertServing();
        Assert.DoesNotContain(log, l => l.StartsWith("restart for update", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_newer_accepted_press_replaces_the_one_waiting_so_only_one_departs()
    {
        var (phone, ch) = await OpenAsync();
        var first = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, first)).Outcome);
        updates.Report(app, new UpdateReport(Reported, [RequestOf(first)], true));
        var second = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, second)).Outcome);

        Assert.Equal((UpdateDepartureOutcome.Refused, ManageReason.Changed), Outcome(await updates.DepartAsync(RequestOf(first))));
        Assert.Equal((UpdateDepartureOutcome.Committed, null), Outcome(await updates.DepartAsync(RequestOf(second))));
    }

    async Task<UpdateDeparture> UpdateNowAndOutcomeAsync(Device phone, SecureChannel ch)
    {
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        return await updates.DepartAsync(RequestOf(press));
    }

    [Fact]
    public async Task A_committed_update_departure_refuses_new_deliveries_until_the_host_exits()
    {
        var (phone, ch) = await OpenAsync();

        var request = await UpdateNowAsync(phone, ch);

        Assert.Null(gate.TryEnterDelivery());
        await Assert.ThrowsAsync<InvalidOperationException>(gate.WaitToTypeAsync);
        // The same press asked again (its answer lost) is answered committed again, never leaving twice.
        var again = await updates.DepartAsync(request);
        Assert.Equal((UpdateDepartureOutcome.Committed, null), Outcome(again));
        Assert.Single(log, l => l.StartsWith("restart for update", StringComparison.Ordinal));
    }

    // The re-answer holds only while this host's departure is in progress: a host restarted since
    // (its departure fence gone) answers the same press changed, so a fresh press is needed.
    [Fact]
    public async Task A_committed_answer_is_not_repeated_by_a_restarted_host()
    {
        var (phone, ch) = await OpenAsync();
        var request = await UpdateNowAsync(phone, ch);

        Compose();
        updates.Report(app, new UpdateReport(Reported, null, true));

        Assert.Equal((UpdateDepartureOutcome.Refused, ManageReason.Changed), Outcome(await updates.DepartAsync(request)));
        Assert.Single(log, l => l.StartsWith("restart for update", StringComparison.Ordinal));
        AssertServing();
    }

    [Fact]
    public async Task An_app_too_old_for_Update_now_says_old_app_and_Install_still_works()
    {
        Compose(carries: false);
        var (phone, ch) = await OpenAsync();
        var state = await StateAsync(ch);

        var result = await PressAsync(ch, Press(phone));

        Assert.Equal((false, UpdateNowWhy.OldApp), (state.CanUpdateNow, state.UpdateNowWhy));
        Assert.Equal((UpdateAck.Refused, UpdateNowWhy.OldApp), (result.Outcome, result.Code));
        Assert.Equal(UpdateAck.Accepted, (await SendAsync(ch, new UpdateCommand(Guid.NewGuid().ToString()))).Outcome);
    }

    [Fact]
    public async Task A_departure_with_another_profiles_host_running_is_refused_other_profile()
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        otherHost = "profile work's host (pid 4120)";

        var departure = await updates.DepartAsync(RequestOf(press));

        Assert.Equal((UpdateDepartureOutcome.Refused, UpdateCode.OtherProfile), Outcome(departure));
        AssertServing();
        // Refused at the commit, it spends no slot: Update now's own one is still there for the next.
        otherHost = null;
        Compose();
        Assert.Equal(UpdateDepartureOutcome.Committed, (await UpdateNowAndOutcomeAsync(phone, ch)).Outcome);
        Compose();
        Assert.Equal(Shared, (await ManageStateAsync(ch)).Restarts.Left);
    }

    [Fact]
    public async Task A_host_that_cant_tell_whether_a_session_is_busy_counts_it_as_busy()
    {
        sessions.Held = new DiscoveryHeld("the claude processes could not be listed", [AgentKind.Claude]);
        var (phone, ch) = await OpenAsync();

        var result = await PressAsync(ch, Press(phone));

        Assert.Equal(UpdateAck.Confirm, result.Outcome);
        Assert.True(result.State!.Busy!.Unknown);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, Press(phone, result.State.Busy))).Outcome);
    }

    [Fact]
    public async Task A_second_press_is_refused_busy_when_the_app_starts_carrying_out_an_Update_now_while_it_is_checked()
    {
        var (phone, ch) = await OpenAsync();
        var first = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, first)).Outcome);
        // The app took it and waits for a quiet moment: a new press may replace that one.
        updates.Report(app, new UpdateReport(Reported with { Phase = UpdatePhase.Waiting, Request = RequestOf(first), RequestNow = true }, [RequestOf(first)], true));
        Assert.True((await StateAsync(ch)).CanUpdateNow);
        // While the second press is checked, the app starts carrying out the first after all.
        sessions.OnSnapshot = () => updates.Report(app, new UpdateReport(Reported with { Phase = UpdatePhase.Downloading, Request = RequestOf(first), RequestNow = true }, null, true));

        var second = await PressAsync(ch, Press(phone));

        Assert.Equal((UpdateAck.Refused, ManageReason.Busy), (second.Outcome, second.Code));
        Assert.Empty(updates.Asks);
    }

    static (UpdateDepartureOutcome, string?) Outcome(UpdateDeparture d) => (d.Outcome, d.Code);

    // A file's next write fails: a directory stands where it writes its temporary copy.
    void BlockWrites(string file) => Directory.CreateDirectory(Path.Combine(folder, file + ".tmp"));

    void UnblockWrites(string file) => Directory.Delete(Path.Combine(folder, file + ".tmp"));

    bool SpentOnDisk(string request) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "update-now.json"))).RootElement.GetProperty("presses").EnumerateArray()
            .Single(p => p.GetProperty("request").GetString() == request).GetProperty("done").GetBoolean();

    [Fact]
    public async Task A_departure_whose_press_cant_be_recorded_spent_is_refused_and_starts_nothing()
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        BlockWrites("update-now.json");

        var departure = await updates.DepartAsync(RequestOf(press));

        Assert.Equal((UpdateDepartureOutcome.Refused, ManageReason.Unavailable), Outcome(departure));
        AssertServing();
        Assert.DoesNotContain(log, l => l.StartsWith("restart for update", StringComparison.Ordinal));
        Assert.Equal(Shared, (await ManageStateAsync(ch)).Restarts.Left);
        // Spent on this host all the same: it is never tried again here.
        UnblockWrites("update-now.json");
        Assert.Equal((UpdateDepartureOutcome.Refused, ManageReason.Changed), Outcome(await updates.DepartAsync(RequestOf(press))));
    }

    [Fact]
    public async Task A_press_that_departed_is_refused_after_the_host_restarts_even_when_a_write_after_its_commit_failed()
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        // Every write of the record from here on fails: it must already say the press is spent.
        composedOtherHosts = () => { BlockWrites("update-now.json"); return null; };
        Assert.Equal(UpdateDepartureOutcome.Committed, (await updates.DepartAsync(RequestOf(press))).Outcome);
        composedOtherHosts = null;
        UnblockWrites("update-now.json");

        Compose();
        var again = await updates.DepartAsync(RequestOf(press));

        Assert.Equal((UpdateDepartureOutcome.Refused, ManageReason.Changed), Outcome(again));
        AssertServing();
    }

    [Fact]
    public async Task A_host_that_stops_after_spending_the_press_and_before_the_commit_never_lets_it_depart_again()
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        var crashed = new InvalidOperationException("the host stopped here");
        updates.BeforeCommit = () =>
        {
            Assert.True(SpentOnDisk(RequestOf(press)));
            throw crashed;
        };

        Assert.Same(crashed, await Assert.ThrowsAsync<InvalidOperationException>(() => updates.DepartAsync(RequestOf(press))));

        Compose();
        Assert.Equal((UpdateDepartureOutcome.Refused, ManageReason.Changed), Outcome(await updates.DepartAsync(RequestOf(press))));
        AssertServing();
    }

    [Fact]
    public void Confirmation_covers_busyness_but_oversize_accept_counts_are_still_rejected()
    {
        var busy = Many(40);
        var shown = UpdateBusyView.Of(busy, false).Shown();
        var huge = shown with { MoreApprovals = int.MaxValue, MoreOther = int.MaxValue };

        Assert.Equal(UpdateBusyView.Cover.Covered, UpdateBusyView.Of(busy, false).CoveredBy(huge));
        Assert.NotNull(UpdateNowRules.Check(huge));
        Assert.NotNull(UpdateNowRules.Check(new UpdateBusy { Working = UpdateProtocol.BusyMost + 1, Waiting = 0, Sessions = [.. shown.Sessions!], MoreOther = UpdateProtocol.BusyMost + 1 - 32 }));
    }

    [Fact]
    public async Task A_look_at_busy_that_fails_once_doesnt_stop_later_pushes_of_it()
    {
        var (_, ch) = await OpenAsync();
        var subscribed = await ch.RequestAsync(UpdateProtocol.Subscribe, new { });
        Assert.True(subscribed.GetProperty("ok").GetBoolean(), subscribed.GetRawText());
        sessions.OnSnapshot = () => throw new IOException("the sessions could not be read just now");

        sessions.Set(S(Id(1), SessionStatus.Working));
        sessions.Set(S(Id(1), SessionStatus.Working), S(Id(2), SessionStatus.Working));

        using var cts = new CancellationTokenSource(Bound);
        var pushed = await ch.Events.ReadAsync(cts.Token);
        Assert.Equal(UpdateProtocol.Event, pushed.Name);
        Assert.Equal(2, pushed.Data.Deserialize<UpdateState>(ProtocolJson.Options)!.Busy!.Working);
    }

    [Fact]
    public async Task An_Update_now_ask_is_never_handed_to_an_app_that_doesnt_say_it_carries_one()
    {
        var (phone, ch) = await OpenAsync();
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, Press(phone))).Outcome);
        Assert.NotNull(Assert.Single(updates.Asks).Now);

        // An older app reports before taking it: it would read the ask as a plain Install.
        updates.Report(app, new UpdateReport(Reported, null, CarriesUpdateNow: false));

        Assert.Empty(updates.Asks);
    }

    [Fact]
    public async Task A_turn_that_starts_while_the_departures_conditions_are_read_does_not_undo_acceptance()
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        composedOtherHosts = () => { sessions.Set(S(Id(1), SessionStatus.Working)); return null; };

        var departure = await updates.DepartAsync(RequestOf(press));

        Assert.Equal((UpdateDepartureOutcome.Committed, null), Outcome(departure));
        Assert.Equal(SessionStatus.Working, sessions.Get(Id(1))!.Status);
        Compose();
        Assert.Equal(Shared, (await ManageStateAsync(ch)).Restarts.Left);
    }

    [Fact]
    public async Task A_press_whose_15_minutes_end_while_the_departures_conditions_are_read_no_longer_covers_what_was_confirmed()
    {
        sessions.Set(S(Id(1), SessionStatus.Working));
        var (phone, ch) = await OpenAsync();
        var press = Press(phone, (await StateAsync(ch)).Busy!);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        composedOtherHosts = () => { time.Advance(UpdateProtocol.NowLife); return null; };

        var departure = await updates.DepartAsync(RequestOf(press));

        Assert.Equal((UpdateDepartureOutcome.Waiting, UpdateWaitingCode.TurnRunning), Outcome(departure));
        AssertServing();
        Assert.DoesNotContain(log, l => l.StartsWith("restart for update", StringComparison.Ordinal));
        // Kept, it goes at the next quiet moment.
        composedOtherHosts = null;
        sessions.Set(S(Id(1), SessionStatus.Idle));
        Assert.Equal((UpdateDepartureOutcome.Committed, null), Outcome(await updates.DepartAsync(RequestOf(press))));
    }

    [Fact]
    public async Task A_replay_read_while_a_press_past_its_15_minutes_is_leaving_does_not_lose_it()
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        time.Advance(UpdateProtocol.NowLife + ManageService.Skew + TimeSpan.FromMinutes(1));
        composedOtherHosts = () =>
        {
            PressAsync(ch, press).GetAwaiter().GetResult();
            sessions.Set(S(Id(1), SessionStatus.Working));
            return null;
        };

        Assert.Equal((UpdateDepartureOutcome.Waiting, UpdateWaitingCode.TurnRunning), Outcome(await updates.DepartAsync(RequestOf(press))));
        composedOtherHosts = null;
        sessions.Set(S(Id(1), SessionStatus.Idle));
        Assert.Equal((UpdateDepartureOutcome.Committed, null), Outcome(await updates.DepartAsync(RequestOf(press))));
    }

    [Fact]
    public async Task A_second_departure_for_a_press_already_leaving_is_refused_and_one_refused_never_leaves_again()
    {
        var (phone, ch) = await OpenAsync();
        var press = Press(phone);
        Assert.Equal(UpdateAck.Accepted, (await PressAsync(ch, press)).Outcome);
        UpdateDeparture? during = null;
        composedOtherHosts = () =>
        {
            during = updates.DepartAsync(RequestOf(press)).GetAwaiter().GetResult();
            return "profile work's host (pid 4120)";
        };

        var first = await updates.DepartAsync(RequestOf(press));
        composedOtherHosts = () => null;
        var after = await updates.DepartAsync(RequestOf(press));

        Assert.Equal((UpdateDepartureOutcome.Refused, ManageReason.Busy), Outcome(during!));
        Assert.Equal((UpdateDepartureOutcome.Refused, UpdateCode.OtherProfile), Outcome(first));
        Assert.Equal((UpdateDepartureOutcome.Refused, ManageReason.Changed), Outcome(after));
        AssertServing();
    }

    // The host serves on: a delivery may start, and none is left holding the gate.
    void AssertServing()
    {
        using var delivery = gate.TryEnterDelivery();
        Assert.NotNull(delivery);
    }

    // The live sessions, as the test sets them.
    sealed class FakeSessions : ISessionSource
    {
        IReadOnlyList<Session> all = [];
        long revision;
        public long Revision => Interlocked.Read(ref revision);
        public event EventHandler<SessionChange>? Changed;
        public DiscoveryHeld? Held { get; set; }
        // Runs once, at the next look at the sessions: what may happen while a press is checked.
        public Action? OnSnapshot { get; set; }

        public void Set(params Session[] sessions)
        {
            Volatile.Write(ref all, sessions);
            foreach (var s in sessions) { Changed?.Invoke(this, new SessionChange(SessionChangeKind.Upserted, s.Id, s, Interlocked.Increment(ref revision))); }
        }

        public IReadOnlyList<Session> Snapshot()
        {
            if (OnSnapshot is { } once)
            {
                OnSnapshot = null;
                once();
            }
            return Volatile.Read(ref all);
        }
        public SessionList List(string? cursor = null) => new(Snapshot(), Revision);
        public Session? Get(string id) => Snapshot().FirstOrDefault(s => s.Id == id);
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    sealed class AppChannel : IProtocolChannel
    {
        public string PeerId => "local-app";
        public string PeerName => "app";
        public string PeerKind => "local";
        public bool IsOpen => true;
        public Task Closed => Task.Delay(Timeout.Infinite);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }

    sealed class Notices(List<string> into) : IManageNotices
    {
        public Task Notify(string exceptDevice, string machineName, string body)
        {
            lock (into) { into.Add(body); }
            return Task.CompletedTask;
        }
    }
}
