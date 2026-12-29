using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// update.* (#51): another of the person's devices sees this machine's updates and asks for one,
// through the in-process relay over a Noise channel; the app beside the host is a channel that
// reports through host.update.report, as LocalApi lets only the app do (LocalApiTests).
[Trait("Category", "Network")]
public sealed class UpdateFlowTests : IAsyncLifetime
{
    const string Id = "66666666-6666-4666-8666-666666666666";
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    static readonly DateTimeOffset Now = new(2026, 11, 2, 18, 0, 0, TimeSpan.Zero);

    readonly Fixture f = new();
    readonly FakeTimeProvider time = new(Now);
    readonly List<string> log = [];
    readonly AppChannel app = new();
    string? readOnly;
    // Whether the status pushed to the app is a few seconds behind (agent-ha-bridge is looked for
    // at most every few seconds); host.status asks afresh.
    bool cacheBehind;
    int asksChanged;
    TestRelay relay = null!;
    SessionSource source = null!;
    UpdateService updates = null!;
    HostControl control = null!;
    Device host = null!;
    string token = "";

    static readonly UpdateState Reported = new()
    {
        Current = "0.4.0",
        Installer = true,
        Available = "0.5.0",
        Notes = "What 0.5.0 changes",
        CheckedAt = Now,
        Automatic = true,
    };

    public async Task InitializeAsync()
    {
        var events = f.CopilotSession(Id, 100);
        Fixture.Append(events, Copilot.User("go", 1));
        f.Processes.Run(AgentKind.Copilot, 100);
        source = new SessionSource(f.Options(), f.Processes, TimeProvider.System);
        await source.RefreshAsync();
        var machine = new MachineInfo("host-id", "Test host", "windows", "0.4.0");
        updates = new UpdateService("0.4.0", m => { lock (log) { log.Add(m); } }, time) { ReadOnly = () => readOnly };
        updates.AsksChanged += () => Interlocked.Increment(ref asksChanged);
        control = new HostControl(new HostControlOptions
        {
            Profile = "test",
            Folder = f.Root,
            Version = "0.4.0",
            Machine = machine,
            Running = new HostSettingsView(RemoteApproval: true),
            SignIn = (_, _, _) => Task.FromException<SignInResult>(new InvalidOperationException("no sign-in here")),
            SignedIn = (_, _) => { },
            Stop = () => { },
            Restart = () => { },
            Updates = updates,
            ReadOnly = () => cacheBehind ? null : readOnly,
            ReadOnlyNow = () => readOnly,
        });
        var service = new SessionService(source, machine) { ReadOnly = () => readOnly, Updates = updates };

        relay = await TestRelay.StartAsync();
        token = relay.TokenFor(1, "octo");
        host = await relay.ConnectAsync(token, "Test host", "host");
        host.Hub.JsonOptions = ProtocolJson.Options;
        host.Hub.Handler = service.HandleAsync;
        updates.Attach(host.Relay);
    }

    public async Task DisposeAsync()
    {
        await relay.DisposeAsync();
        await source.DisposeAsync();
        f.Dispose();
    }

    async Task<SecureChannel> OpenAsync(string name = "Phone", string kind = "pwa")
    {
        var device = await relay.ConnectAsync(token, name, kind);
        await device.Relay.WaitForPeerAsync(p => p.Id == host.Id, Patience);
        await host.Relay.WaitForPeerAsync(p => p.Id == device.Relay.DeviceId, Patience);
        return await device.Hub.OpenAsync(host.Id);
    }

    static JsonElement Result(JsonElement response)
    {
        Assert.True(response.GetProperty("ok").GetBoolean(), response.GetRawText());
        return response.GetProperty("result");
    }

    static string Error(JsonElement response)
    {
        Assert.False(response.GetProperty("ok").GetBoolean(), response.GetRawText());
        return response.GetProperty("error").GetString()!;
    }

    static T Read<T>(JsonElement e) => e.Deserialize<T>(ProtocolJson.Options)!;

    static async Task<ChannelEvent> NextAsync(SecureChannel ch)
    {
        using var cts = new CancellationTokenSource(Patience);
        return await ch.Events.ReadAsync(cts.Token);
    }

    Task<object?> ReportAsync(UpdateState state, params string[] taken) =>
        control.HandleAsync(app, HostOps.UpdateReport, JsonSerializer.SerializeToElement(new UpdateReport(state, taken.Length > 0 ? taken : null), ProtocolJson.Options));

    static Task<JsonElement> AskAsync(SecureChannel ch, string op, string? request = null) =>
        ch.RequestAsync(op, new { request = request ?? Guid.NewGuid().ToString() });

    [Fact]
    public async Task A_phone_through_the_relay_is_offered_updates_and_sees_what_the_app_reported()
    {
        var ch = await OpenAsync();
        var hello = Result(await ch.RequestAsync(Ops.Hello, new { }));
        Assert.Contains(UpdateProtocol.Capability, hello.GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()));

        // Before the app has said anything: this host's version, and that nothing can install.
        var before = Read<UpdateState>(Result(await ch.RequestAsync(UpdateProtocol.Get, new { })));
        Assert.False(before.Installer);
        Assert.Equal("0.4.0", before.Current);
        Assert.Equal(UpdateService.NoApp, before.Unavailable);

        await ReportAsync(Reported);
        var now = Read<UpdateState>(Result(await ch.RequestAsync(UpdateProtocol.Get, new { })));
        Assert.Equal(Reported, now with { Status = null });
    }

    // #8408: the host words the status once, so every device shows the same line, and logs it on change.
    [Fact]
    public async Task Every_state_carries_the_hosts_status_line_and_each_change_is_logged_once()
    {
        var ch = await OpenAsync();
        var before = Read<UpdateState>(Result(await ch.RequestAsync(UpdateProtocol.Get, new { })));
        Assert.Equal(new UpdateStatusLine(UpdateStatusKind.Current, "Up to date (0.4.0)."), before.Status);

        await ReportAsync(Reported);
        await ReportAsync(Reported);
        var now = Read<UpdateState>(Result(await ch.RequestAsync(UpdateProtocol.Get, new { })));
        Assert.Equal("Running 0.4.0; 0.5.0 is available.", now.Status!.Text);

        lock (log)
        {
            Assert.Equal(
                ["[update-status] Current phase=Idle running=0.4.0", "[update-status] Current phase=Idle running=0.4.0 next=0.5.0"],
                log.Where(l => l.StartsWith("[update-status]", StringComparison.Ordinal)));
        }
    }

    // The log is never content (GPT on #8730): a held install's wait names sessions, whose titles can be a first
    // prompt. Devices still get the full line; host.log gets its kind, versions, phase and outcome code only.
    [Fact]
    public async Task A_held_installs_status_is_logged_without_the_session_names_it_waits_for()
    {
        const string Title = "Fix the secret payroll bug";
        await ReportAsync(Reported with { Phase = UpdatePhase.Waiting, Waiting = $"{Title} and 2 more finish their turns" });
        var now = updates.State();
        Assert.Contains(Title, now.Status!.Text);
        lock (log)
        {
            var said = log.Where(l => l.StartsWith("[update-status]", StringComparison.Ordinal)).ToList();
            Assert.Contains("[update-status] Ready phase=Waiting running=0.4.0 next=0.5.0", said);
            Assert.DoesNotContain(said, l => l.Contains("secret", StringComparison.OrdinalIgnoreCase) || l.Contains("turn", StringComparison.OrdinalIgnoreCase));
        }
    }

    // Copilot on #8730: the log follows the line devices see, so a download going from 40% to 50% is logged again.
    [Fact]
    public async Task A_status_line_whose_text_changes_is_logged_again_even_when_its_tokens_do_not()
    {
        await ReportAsync(Reported with { Phase = UpdatePhase.Downloading, Progress = 40 });
        Assert.Contains("(40%)", updates.State().Status!.Text);
        await ReportAsync(Reported with { Phase = UpdatePhase.Downloading, Progress = 50 });
        Assert.Contains("(50%)", updates.State().Status!.Text);
        lock (log)
        {
            Assert.Equal(
                ["[update-status] Downloading phase=Downloading running=0.4.0 next=0.5.0 progress=40",
                    "[update-status] Downloading phase=Downloading running=0.4.0 next=0.5.0 progress=50"],
                log.Where(l => l.StartsWith("[update-status] Downloading", StringComparison.Ordinal)));
        }
    }

    // A failure reason that changes under the same code changes the line, so the same record is logged again.
    [Fact]
    public void A_changed_line_with_the_same_logged_record_is_logged_again()
    {
        var said = new UpdateService.StatusSaid();
        var logged = new List<string>();
        said.Say(1, () => ("Couldn't update: the disk is full.", "Failed code=io"), logged.Add);
        said.Say(2, () => ("Couldn't update: the file is locked.", "Failed code=io"), logged.Add);
        said.Say(3, () => ("Couldn't update: the file is locked.", "Failed code=io"), logged.Add);
        Assert.Equal(["[update-status] Failed code=io", "[update-status] Failed code=io"], logged);
    }

    // The same line coming back after a gap with no line is a change and is logged again (Copilot on #8730).
    [Fact]
    public void A_status_line_that_comes_back_after_none_is_logged_again()
    {
        var said = new UpdateService.StatusSaid();
        var logged = new List<string>();
        said.Say(1, "a", logged.Add);
        said.Say(2, "a", logged.Add);
        said.Say(3, (string?)null, logged.Add);
        said.Say(4, "a", logged.Add);
        Assert.Equal(["[update-status] a", "[update-status] a"], logged);
    }

    // A read worded from an older state than one already logged is not logged (Copilot on #8730): no A → B → A for one change.
    [Fact]
    public void A_stale_read_never_steps_the_status_log_back()
    {
        var said = new UpdateService.StatusSaid();
        var logged = new List<string>();
        said.Say(1, "A", logged.Add);
        said.Say(2, "B", logged.Add);
        said.Say(1, "A", logged.Add);
        said.Say(2, "B", logged.Add);
        Assert.Equal(["[update-status] A", "[update-status] B"], logged);
    }

    // Two reads of one version straddling a deadline (Copilot on #8730): the line is worded under the log's lock, so the
    // read that words "switching now" first cannot log it after the later "back" line, even if it reaches the log last.
    [Fact]
    public async Task Two_reads_of_one_version_across_a_deadline_log_in_the_order_they_were_worded()
    {
        var said = new UpdateService.StatusSaid();
        var logged = new List<string>();
        using var inside = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var early = Task.Run(() => said.Say(5, () => { inside.Set(); release.Wait(TimeSpan.FromSeconds(10)); return "switching now"; }, logged.Add));
        Assert.True(inside.Wait(TimeSpan.FromSeconds(10)));
        var late = Task.Run(() => said.Say(5, () => "back", logged.Add));
        await Task.Delay(100);
        release.Set();
        await Task.WhenAll(early, late);
        Assert.Equal(["[update-status] switching now", "[update-status] back"], logged);
    }

    [Fact]
    public async Task A_subscriber_hears_each_change_the_app_reports_and_the_app_going_away()
    {
        var ch = await OpenAsync();
        var first = Read<UpdateState>(Result(await ch.RequestAsync(UpdateProtocol.Subscribe, new { })));
        Assert.False(first.Installer);

        await ReportAsync(Reported with { Phase = UpdatePhase.Downloading, Progress = 40 });
        var ev = await NextAsync(ch);
        Assert.Equal(UpdateProtocol.Event, ev.Name);
        Assert.Equal(40, Read<UpdateState>(ev.Data).Progress);

        // The app quitting (or restarting into the new release) leaves nothing to act on.
        app.Close();
        var gone = Read<UpdateState>((await NextAsync(ch)).Data);
        Assert.False(gone.Installer);
        Assert.Equal(UpdateService.NoApp, gone.Unavailable);
    }

    [Fact]
    public async Task A_return_is_forwarded_only_when_the_host_itself_is_on_the_reported_target()
    {
        var ch = await OpenAsync();
        foreach (var (current, target, returned) in new[]
        {
            ("0.4.0", "0.4.0", true),
            ("0.5.0", "0.5.0", false),
            ("0.4.0", "0.5.0", false),
        })
        {
            var back = new UpdateBack("0.3.0", target, Id, Now);
            await ReportAsync(Reported with { Current = current, Back = back });
            var state = Read<UpdateState>(Result(await ch.RequestAsync(UpdateProtocol.Get, new { })));
            Assert.Equal(returned ? back : null, state.Back);
        }
    }

    [Fact]
    public async Task Download_facts_reach_a_phone_without_becoming_ready_before_the_checksum_passes()
    {
        var ch = await OpenAsync();
        Result(await ch.RequestAsync(UpdateProtocol.Subscribe, new { }));
        foreach (var bytes in new long[] { 3, 10 })
        {
            await ReportAsync(Reported with { Phase = UpdatePhase.Downloading, Bytes = bytes, Total = 10, Downloaded = false });
            var state = Read<UpdateState>((await NextAsync(ch)).Data);
            Assert.Equal(bytes, state.Bytes);
            Assert.Equal(10, state.Total);
            Assert.Equal(false, state.Downloaded);
        }
        await ReportAsync(Reported with { Downloaded = true });
        var ready = Read<UpdateState>((await NextAsync(ch)).Data);
        Assert.Equal(true, ready.Downloaded);
        Assert.Null(ready.Bytes);
        Assert.Null(ready.Total);
    }

    [Fact]
    public async Task A_subscriber_hears_nothing_more_once_the_machine_becomes_read_only()
    {
        var ch = await OpenAsync();
        Result(await ch.RequestAsync(UpdateProtocol.Subscribe, new { }));

        readOnly = "agent-ha-bridge is running for this user";
        await ReportAsync(Reported);

        using var quiet = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await ch.Events.ReadAsync(quiet.Token));
    }

    [Fact]
    public async Task A_phones_press_of_Install_reaches_the_app_in_the_hosts_status_until_the_app_takes_it()
    {
        await ReportAsync(Reported);
        var ch = await OpenAsync();
        var request = Guid.NewGuid().ToString();

        var result = Read<UpdateCommandResult>(Result(await AskAsync(ch, UpdateProtocol.Install, request)));

        Assert.Equal(UpdateAck.Accepted, result.Outcome);
        var ask = Assert.Single(control.Status().UpdateAsks!);
        Assert.Equal((request, UpdateAskKind.Install), (ask.Request, ask.Kind));
        Assert.StartsWith("pwa ", ask.By);
        Assert.Equal(1, Volatile.Read(ref asksChanged));
        // The same press sent again is the same ask.
        Assert.Equal(UpdateAck.Accepted, Read<UpdateCommandResult>(Result(await AskAsync(ch, UpdateProtocol.Install, request))).Outcome);
        Assert.Single(control.Status().UpdateAsks!);

        await ReportAsync(Reported with { Phase = UpdatePhase.Waiting, Request = request }, request);
        Assert.Null(control.Status().UpdateAsks);
        Assert.Equal(2, Volatile.Read(ref asksChanged));
    }

    [Fact]
    public async Task A_device_pressing_over_and_over_is_refused_after_a_few_and_may_press_again_later()
    {
        await ReportAsync(Reported);
        var ch = await OpenAsync();
        for (var i = 0; i < UpdateService.RateLimit; i++)
        {
            Assert.Equal(UpdateAck.Accepted, Read<UpdateCommandResult>(Result(await AskAsync(ch, UpdateProtocol.Install))).Outcome);
        }

        var refused = Read<UpdateCommandResult>(Result(await AskAsync(ch, UpdateProtocol.Install)));
        Assert.Equal((UpdateAck.Refused, "too many presses of Install from this device just now; try again in 10 minutes"), (refused.Outcome, refused.Reason));
        Assert.Equal(ManageReason.RateLimited, refused.Code);
        Assert.Equal(Now + TimeSpan.FromMinutes(10), refused.RetryAt);
        // Each kind has its own count.
        Assert.Equal(UpdateAck.Accepted, Read<UpdateCommandResult>(Result(await AskAsync(ch, UpdateProtocol.Check))).Outcome);
        Assert.Equal(UpdateService.RateLimit + 1, control.Status().UpdateAsks!.Count);
        // Pressing on is refused without a log line each time.
        for (var i = 0; i < 5; i++) { await AskAsync(ch, UpdateProtocol.Install); }
        lock (log) { Assert.Single(log, l => l.Contains("refused")); }

        time.Advance(UpdateService.RateWindow);
        Assert.Equal(UpdateAck.Accepted, Read<UpdateCommandResult>(Result(await AskAsync(ch, UpdateProtocol.Install))).Outcome);
    }

    [Fact]
    public async Task With_presses_waiting_for_the_app_as_far_as_they_go_a_new_one_is_refused_and_none_accepted_is_dropped()
    {
        await ReportAsync(Reported);
        var phone = await OpenAsync("Phone", "pwa");
        var browser = await OpenAsync("Browser", "pwa");
        List<string> accepted = [];
        async Task PressAsync(SecureChannel ch, string op)
        {
            var request = Guid.NewGuid().ToString();
            Assert.Equal(UpdateAck.Accepted, Read<UpdateCommandResult>(Result(await AskAsync(ch, op, request))).Outcome);
            accepted.Add(request);
        }
        // The app not taking them (hung, say): 8 waiting.
        for (var i = 0; i < 3; i++) { await PressAsync(phone, UpdateProtocol.Install); await PressAsync(phone, UpdateProtocol.Check); }
        for (var i = 0; i < 2; i++) { await PressAsync(browser, UpdateProtocol.Install); }

        var refused = Read<UpdateCommandResult>(Result(await AskAsync(browser, UpdateProtocol.Install)));

        Assert.Equal((UpdateAck.Refused, UpdateService.Full), (refused.Outcome, refused.Reason));
        Assert.Equal(accepted, control.Status().UpdateAsks!.Select(a => a.Request));
        var cached = Read<UpdateCommandResult>(Result(await AskAsync(phone, UpdateProtocol.Check)));
        Assert.Equal(UpdateAck.Accepted, cached.Outcome);
        Assert.Equal(Reported, cached.State! with { Status = null });
        Assert.Equal(accepted, control.Status().UpdateAsks!.Select(a => a.Request));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Check_past_three_presses_returns_the_last_check_without_asking_again_or_extending_the_guard(bool failed)
    {
        var lastCheck = Reported with
        {
            Last = failed ? new UpdateResult { Outcome = UpdateOutcome.Failed, Reason = "the feed did not answer", At = Now } : null,
        };
        await ReportAsync(lastCheck);
        var ch = await OpenAsync();
        for (var i = 0; i < 3; i++)
        {
            var request = Guid.NewGuid().ToString();
            Assert.Equal(UpdateAck.Accepted, Read<UpdateCommandResult>(Result(await AskAsync(ch, UpdateProtocol.Check, request))).Outcome);
            await ReportAsync(lastCheck, request);
            time.Advance(TimeSpan.FromMinutes(2));
        }
        var changes = Volatile.Read(ref asksChanged);

        for (var i = 0; i < 2; i++)
        {
            var cached = Read<UpdateCommandResult>(Result(await AskAsync(ch, UpdateProtocol.Check)));
            Assert.Equal(UpdateAck.Accepted, cached.Outcome);
            Assert.Equal(lastCheck, cached.State! with { Status = null });
            Assert.Null(cached.Reason);
            Assert.Empty(updates.Asks);
        }
        Assert.Equal(changes, Volatile.Read(ref asksChanged));
        time.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(UpdateAck.Accepted, Read<UpdateCommandResult>(Result(await AskAsync(ch, UpdateProtocol.Check))).Outcome);
        Assert.Equal(UpdateAskKind.Check, Assert.Single(updates.Asks).Kind);
    }

    [Fact]
    public async Task A_device_new_to_a_full_table_of_devices_is_counted_and_its_press_taken()
    {
        // Room for one device: the second makes room by letting go of the first.
        var small = new UpdateService("0.4.0", time: time) { DevicesKept = 1 };
        var changed = 0;
        small.AsksChanged += () => Interlocked.Increment(ref changed);
        small.Attach(host.Relay);
        host.Hub.Handler = new SessionService(source, new MachineInfo("host-id", "Test host", "windows", "0.4.0")) { Updates = small }.HandleAsync;
        small.Report(app, new UpdateReport(Reported));
        var phone = await OpenAsync("Phone", "pwa");
        var browser = await OpenAsync("Browser", "pwa");
        await AskAsync(phone, UpdateProtocol.Install);

        var second = Read<UpdateCommandResult>(Result(await AskAsync(browser, UpdateProtocol.Install)));

        Assert.Equal(UpdateAck.Accepted, second.Outcome);
        Assert.Equal(2, small.Asks.Count);
        Assert.Equal(2, Volatile.Read(ref changed));
    }

    [Fact]
    public async Task Presses_waiting_when_the_machine_becomes_read_only_are_let_go_and_the_app_is_told_it_is()
    {
        await ReportAsync(Reported);
        var ch = await OpenAsync();
        await AskAsync(ch, UpdateProtocol.Install);
        Assert.Single(control.Status().UpdateAsks!);
        Assert.Null(control.Status().ReadOnly);

        readOnly = "agent-ha-bridge is running for this user";

        var status = control.Status();
        Assert.Null(status.UpdateAsks);
        Assert.Equal(readOnly, status.ReadOnly);
        // And not handed over when it stops being read-only.
        readOnly = null;
        Assert.Null(control.Status().UpdateAsks);
    }

    [Fact]
    public void With_no_press_waiting_the_presses_are_listed_without_scanning_for_agent_ha_bridge()
    {
        var scans = 0;
        var idle = new UpdateService("0.4.0", time: time) { ReadOnly = () => { scans++; return null; } };

        Assert.Empty(idle.Asks);
        Assert.Equal(0, scans);
    }

    [Fact]
    public async Task Host_status_asked_for_says_afresh_whether_the_machine_is_read_only()
    {
        // agent-ha-bridge has just started: the status pushed to subscribers has not caught up.
        cacheBehind = true;
        readOnly = "agent-ha-bridge is running for this user";

        var asked = (HostStatus)(await control.HandleAsync(app, HostOps.Status, default))!;

        Assert.Equal(readOnly, asked.ReadOnly);
        Assert.Null(control.Status().ReadOnly);
    }

    [Fact]
    public async Task A_press_sent_again_after_the_app_took_it_is_the_same_press_not_a_new_one()
    {
        await ReportAsync(Reported);
        var ch = await OpenAsync();
        var request = Guid.NewGuid().ToString();
        await AskAsync(ch, UpdateProtocol.Install, request);
        await ReportAsync(Reported, request);
        var changes = Volatile.Read(ref asksChanged);

        Assert.Equal(UpdateAck.Accepted, Read<UpdateCommandResult>(Result(await AskAsync(ch, UpdateProtocol.Install, request))).Outcome);

        Assert.Null(control.Status().UpdateAsks);
        Assert.Equal(changes, Volatile.Read(ref asksChanged));
    }

    [Fact]
    public async Task The_Windows_app_on_another_machine_may_ask_too_but_a_machine_may_not()
    {
        await ReportAsync(Reported);
        var fromApp = await OpenAsync("Desk app", "app");
        Assert.Equal(UpdateAck.Accepted, Read<UpdateCommandResult>(Result(await AskAsync(fromApp, UpdateProtocol.Check))).Outcome);

        // Another machine is where agents act: its host may read, never press.
        var fromMachine = await OpenAsync("Other host", "host");
        Assert.Equal(Reported, Read<UpdateState>(Result(await fromMachine.RequestAsync(UpdateProtocol.Get, new { }))) with { Status = null });
        var refused = Read<UpdateCommandResult>(Result(await AskAsync(fromMachine, UpdateProtocol.Install)));

        Assert.Equal(UpdateAck.Refused, refused.Outcome);
        Assert.Contains("only a person's", refused.Reason);
        Assert.Equal([UpdateAskKind.Check], control.Status().UpdateAsks!.Select(a => a.Kind));
    }

    [Fact]
    public async Task With_no_app_running_or_an_app_that_cannot_update_a_press_is_refused_and_nothing_is_asked()
    {
        var ch = await OpenAsync();
        var none = Read<UpdateCommandResult>(Result(await AskAsync(ch, UpdateProtocol.Install)));
        Assert.Equal((UpdateAck.Refused, UpdateService.NoApp), (none.Outcome, none.Reason));

        await ReportAsync(new UpdateState { Installer = false, Unavailable = "this copy of the app was not installed by its updater, so it cannot update" });
        var dev = Read<UpdateCommandResult>(Result(await AskAsync(ch, UpdateProtocol.Install)));
        Assert.Equal(UpdateAck.Refused, dev.Outcome);
        Assert.Contains("not installed by its updater", dev.Reason);
        Assert.Null(control.Status().UpdateAsks);
    }

    [Fact]
    public async Task A_read_only_machine_offers_no_updates_and_serves_none_even_to_read()
    {
        await ReportAsync(Reported);
        readOnly = "delivery.readOnly is set in config.json";
        var ch = await OpenAsync();

        var hello = Result(await ch.RequestAsync(Ops.Hello, new { }));
        Assert.DoesNotContain(UpdateProtocol.Capability, hello.GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()));
        Assert.Contains("read-only", Error(await ch.RequestAsync(UpdateProtocol.Get, new { })));
        Assert.Contains("read-only", Error(await AskAsync(ch, UpdateProtocol.Install)));
        Assert.Null(control.Status().UpdateAsks);
    }

    [Fact]
    public async Task Nothing_but_the_relay_may_ask_this_machines_pipe_is_where_agents_are()
    {
        await ReportAsync(Reported);
        var service = new SessionService(source, new MachineInfo("host-id", "Test host", "windows", "0.4.0")) { Updates = updates };

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => service.HandleAsync(new AppChannel(), UpdateProtocol.Install,
            JsonSerializer.SerializeToElement(new UpdateCommand(Guid.NewGuid().ToString()), ProtocolJson.Options)));

        Assert.Equal(UpdateService.ThroughTheRelay, refused.Message);
        Assert.Null(control.Status().UpdateAsks);
        var hello = (HelloResult)(await service.HandleAsync(new AppChannel(), Ops.Hello, default))!;
        Assert.DoesNotContain(UpdateProtocol.Capability, hello.Capabilities);
    }

    [Fact]
    public async Task A_press_needs_a_request_and_one_the_app_never_takes_lapses()
    {
        await ReportAsync(Reported);
        var ch = await OpenAsync();
        Assert.Contains("needs a request", Error(await ch.RequestAsync(UpdateProtocol.Install, new { request = "not-a-uuid" })));

        await AskAsync(ch, UpdateProtocol.Install);
        Assert.Single(control.Status().UpdateAsks!);
        time.Advance(UpdateService.AskKept + TimeSpan.FromSeconds(1));
        Assert.Null(control.Status().UpdateAsks);
    }

    // The app's end of the pipe, which a test closes.
    sealed class AppChannel : IProtocolChannel
    {
        readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string PeerId => "local-app";
        public string PeerName => "app";
        public string PeerKind => "local";
        public bool IsOpen => !closed.Task.IsCompleted;
        public Task Closed => closed.Task;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
        public void Close() => closed.TrySetResult();
    }
}
