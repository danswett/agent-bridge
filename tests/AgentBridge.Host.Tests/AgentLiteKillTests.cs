using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Lite;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed class AgentLiteKillTests : IDisposable
{
    // "Pinned" is historical: no pin exists; it is a present same-account host whose static key hashes to its id.
    static readonly byte[] Key = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];
    static readonly LiteChannel Pinned = new(AgentBridge.Transport.Wire.DeviceId(Key), "host", Key, "self", "account", true);
    static readonly LiteChannel Stranger = Pinned with { InPresence = false };
    readonly string root = Path.Combine(Path.GetTempPath(), "ablite-" + Guid.NewGuid().ToString("N")[..8]);

    sealed class WatchClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        volatile bool armed;
        public bool Armed => armed;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            armed = true;
            return timer;
        }
    }

    public AgentLiteKillTests() { Directory.CreateDirectory(root); }
    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    string NewHost(string name)
    {
        var folder = Path.Combine(root, name);
        Directory.CreateDirectory(folder);
        TurnOn(folder);
        return folder;
    }

    static void TurnOn(string folder) =>
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "agentMessaging.remote", "own-account"], folder, TextWriter.Null, TextWriter.Null));

    LiteKill Host(string folder) => new(folder);

    static JsonElement Epoch(long n) => JsonDocument.Parse($"{{\"epoch\":{n}}}").RootElement;

    sealed class ExchangeClock() : FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000))
    {
        public Action? Reading;
        public override DateTimeOffset GetUtcNow()
        {
            var action = Reading;
            Reading = null;
            action?.Invoke();
            return base.GetUtcNow();
        }
    }

    sealed class RecordingContext : SynchronizationContext
    {
        public int Posts;
        public override void Post(SendOrPostCallback callback, object? state)
        {
            Interlocked.Increment(ref Posts);
            ThreadPool.QueueUserWorkItem(_ => callback(state));
        }
    }

    sealed class FakeHost(string folder, byte id) : ILiteLink, ILiteDeliver, IDisposable
    {
        readonly byte[] staticKey = Enumerable.Repeat(id, 32).ToArray();
        readonly ECDsa signing = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        public readonly ExchangeClock Clock = new();
        public readonly List<string> Log = [];
        public readonly string Folder = folder;
        public LiteKill Mode { get; private set; } = null!;
        public FakeHost Peer = null!;
        public Action? BeforeReceive, BeforeAck;
        public Func<LiteChannel, LiteChannel> Channel = c => c;
        public Func<Task>? Delivering;
        public int Deliveries;
        public JsonElement LastMessage;
        public LiteAck? LastAck;
        public Task<LiteAck>? Receiving;
        public string Self => Wire.DeviceId(staticKey);
        public string Account => "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        public IReadOnlyList<PresenceEntry> Presence => [new(Peer.Self, "peer", "host", Clock.GetUtcNow())];
        public LiteReceiver Receiver { get; private set; } = null!;
        public void Start()
        {
            Mode = new(Folder, Log.Add, Clock);
            Receiver = new(Mode, this, Clock, Log.Add);
        }
        public Task<LiteOutcome> Send()
        {
            var q = signing.ExportParameters(false).Q;
            var sender = new AgentLiteSender(Mode, this, _ => true,
                () => (new EcdsaEnvelopeSigner(signing), [0x04, .. q.X!, .. q.Y!]), staticKey, Clock,
                TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(1));
            return sender.SendAsync(AgentCredential.Script("fixture", Self, "exchange", Clock.GetUtcNow()),
                new(Peer.Self, "target", "hello"), default);
        }
        public async Task<LiteAck> SendAsync(string peerId, string account, object request, CancellationToken ct)
        {
            LastMessage = JsonSerializer.SerializeToElement(request);
            BeforeReceive?.Invoke();
            Receiving = Peer.Receiver.ReceiveAsync(Channel(new(Self, "host", staticKey, peerId, account, true)), LastMessage, ct);
            LastAck = await Receiving.WaitAsync(ct);
            BeforeAck?.Invoke();
            return LastAck;
        }
        public async Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct)
        {
            Deliveries++;
            if (Delivering is not null) { await Delivering(); }
            return new(true, null);
        }
        public void Dispose() => signing.Dispose();
    }

    (FakeHost A, FakeHost B) Exchange()
    {
        var a = new FakeHost(NewHost("a"), 1);
        var b = new FakeHost(NewHost("b"), 2);
        a.Peer = b; b.Peer = a;
        a.Start(); b.Start();
        return (a, b);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_message_teaches_a_higher_epoch_even_to_an_already_off_host(bool alreadyOff)
    {
        var (a, b) = Exchange();
        using var source = a; using var target = b;
        if (alreadyOff) { b.Mode.TurnOff("fixture"); }
        var epoch = a.Mode.Kill();
        TurnOn(a.Folder);
        var result = await a.Send();
        Assert.Equal(epoch, a.LastMessage.GetProperty("killEpoch").GetInt64());
        Assert.Equal(epoch, b.Mode.KillEpoch);
        Assert.Equal(epoch, new LiteKill(b.Folder, time: b.Clock).KillEpoch);
        Assert.False(b.Mode.On);
        Assert.Equal(0, b.Deliveries);
        Assert.Equal((LiteKind.Refused, "off"), (result.Kind, result.Code));
        Assert.True(a.Mode.On);
    }

    [Fact]
    public async Task An_off_peers_ack_kills_the_sender_before_interpreting_its_empty_request_id()
    {
        var (a, b) = Exchange();
        using var source = a; using var target = b;
        var epoch = b.Mode.Kill();
        var result = await a.Send();
        Assert.Equal(epoch, a.LastAck!.KillEpoch);
        Assert.Equal(epoch, new LiteKill(a.Folder, time: a.Clock).KillEpoch);
        Assert.False(a.Mode.On);
        Assert.Equal((LiteKind.Unconfirmed, AgentLiteSender.ModeSwitchedOff), (result.Kind, result.Code));
        Assert.Equal(LiteKind.Off, (await a.Send()).Kind);
        Assert.Equal(0, b.Deliveries);
    }

    [Fact]
    public async Task A_lower_ack_epoch_never_reenables_or_overwrites_a_newer_local_kill()
    {
        var (a, b) = Exchange();
        using var source = a; using var target = b;
        b.Mode.Kill();
        a.Clock.Advance(TimeSpan.FromSeconds(1));
        var epoch = a.Mode.Kill();
        TurnOn(a.Folder);
        a.BeforeAck = () =>
        {
            a.LastAck = a.LastAck! with { KillEpoch = epoch - 1 };
            a.Mode.TurnOff("fixture");
        };
        var result = await a.Send();
        Assert.True(a.LastAck!.KillEpoch < epoch);
        Assert.False(a.Mode.On);
        Assert.Equal(epoch, a.Mode.KillEpoch);
        Assert.Equal((LiteKind.Unconfirmed, AgentLiteSender.ModeSwitchedOff), (result.Kind, result.Code));
    }

    [Theory]
    [InlineData("phone")]
    [InlineData("absent")]
    [InlineData("account")]
    [InlineData("key")]
    public async Task An_untrusted_message_cannot_spread_a_kill_and_is_logged_even_while_off(string invalid)
    {
        var (a, b) = Exchange();
        using var source = a; using var target = b;
        a.Mode.Kill(); TurnOn(a.Folder);
        b.Mode.TurnOff("fixture");
        a.Channel = c => invalid switch
        {
            "phone" => c with { PeerKind = "phone" },
            "absent" => c with { InPresence = false },
            "account" => c with { Account = "" },
            _ => c with { PeerStatic = Key },
        };
        await a.Send();
        Assert.Equal(0, b.Mode.KillEpoch);
        Assert.False(b.Mode.On);
        Assert.Contains(b.Log, l => l.EndsWith("cause=Trust", StringComparison.Ordinal));
        Assert.Equal(0, b.Deliveries);
    }

    [Fact]
    public async Task A_kill_before_verification_refuses_off_without_a_delivery()
    {
        var (a, b) = Exchange();
        using var source = a; using var target = b;
        a.BeforeReceive = () => b.Clock.Reading = () => b.Mode.Kill();
        await a.Send();
        Assert.Equal(("refused", "off"), (a.LastAck!.Status, a.LastAck.Code));
        Assert.Equal(0, b.Deliveries);
        Assert.Equal(0, b.Receiver.Replays.Count);
    }

    [Fact]
    public async Task A_verified_delivery_finishes_but_its_waiting_sender_gets_a_named_kill_outcome()
    {
        var (a, b) = Exchange();
        using var source = a; using var target = b;
        b.Delivering = () => { b.Mode.Kill(); return Task.CompletedTask; };
        var result = await a.Send();
        Assert.Equal("delivered", a.LastAck!.Status);
        Assert.Equal(1, b.Deliveries);
        Assert.Equal((LiteKind.Unconfirmed, AgentLiteSender.ModeSwitchedOff), (result.Kind, result.Code));
        Assert.False(a.Mode.On);
    }

    [Fact]
    public async Task A_local_kill_while_waiting_uses_fake_time_and_does_not_drop_the_verified_delivery()
    {
        var (a, b) = Exchange();
        using var source = a; using var target = b;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        b.Delivering = async () => { entered.SetResult(); await finish.Task; };
        var previous = SynchronizationContext.Current;
        var context = new RecordingContext();
        a.BeforeReceive = () => SynchronizationContext.SetSynchronizationContext(previous);
        Task<LiteOutcome> send;
        try { SynchronizationContext.SetSynchronizationContext(context); send = a.Send(); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            a.Mode.Kill();
            a.Clock.Advance(TimeSpan.FromMinutes(1));
            var result = await send.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal((LiteKind.Unconfirmed, AgentLiteSender.ModeSwitchedOff), (result.Kind, result.Code));
            Assert.Equal(0, context.Posts);
        }
        finally
        {
            finish.TrySetResult();
            Assert.Equal("delivered", (await a.Receiving!).Status);
            await send.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(1, b.Deliveries);
    }

    [Theory]
    [InlineData("offline")]
    [InlineData("timeout")]
    [InlineData("cancelled")]
    [InlineData("channel")]
    public async Task A_waiting_sender_reports_off_even_when_the_link_fails_before_the_watch_tick(string failure)
    {
        var (a, b) = Exchange();
        using var source = a; using var target = b;
        a.BeforeReceive = () =>
        {
            a.Mode.TurnOff("fixture");
            throw failure switch
            {
                "offline" => new LitePeerOfflineException("fixture"),
                "timeout" => new TimeoutException(),
                "cancelled" => new OperationCanceledException(),
                _ => new IOException(),
            };
        };
        var result = await a.Send();
        Assert.Equal((LiteKind.Unconfirmed, AgentLiteSender.ModeSwitchedOff), (result.Kind, result.Code));
        Assert.Equal(0, b.Deliveries);
    }

    [Fact]
    public async Task A_waiting_senders_ack_deadline_uses_the_same_fake_clock()
    {
        var (a, b) = Exchange();
        using var source = a; using var target = b;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        b.Delivering = async () => { entered.SetResult(); await finish.Task; };
        var send = a.Send();
        Task<LiteAck>? delivering = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // The delivery itself, not the receipt lookup that follows the timeout.
            delivering = a.Receiving;
            a.Clock.Advance(TimeSpan.FromMinutes(2));
            // The receipt lookups that follow are on the same clock: it is advanced through them, and an in-flight answer stays uncertain.
            for (var i = 0; i < 100 && !send.IsCompleted; i++) { await Task.Delay(20); a.Clock.Advance(TimeSpan.FromSeconds(5)); }
            var result = await send.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal((LiteKind.Unconfirmed, AgentLiteSender.TimedOut), (result.Kind, result.Code));
            Assert.True(a.Mode.On);
        }
        finally
        {
            finish.TrySetResult();
            Assert.Equal("delivered", (await delivering!).Status);
            await send.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void Kill_turns_the_mode_off_with_no_restart()
    {
        var folder = NewHost("a");
        var lite = Host(folder);
        Assert.True(lite.On);
        var epoch = lite.Kill();
        Assert.False(lite.On);
        Assert.Equal(epoch, lite.KillEpoch);
        Assert.False(Host(folder).On);
    }

    [Fact]
    public void A_higher_epoch_from_a_pinned_peer_turns_it_off()
    {
        var lite = Host(NewHost("a"));
        Assert.True(lite.Observe(Pinned, 5));
        Assert.False(lite.On);
        Assert.Equal(5, lite.KillEpoch);
    }

    [Fact]
    public void An_absent_other_account_or_wrong_key_sender_does_nothing()
    {
        var logged = new List<string>();
        var lite = new LiteKill(NewHost("a"), logged.Add);
        Assert.False(lite.Observe(Stranger, 99));
        Assert.False(lite.Observe(Pinned with { Account = "" }, 99));
        Assert.False(lite.Observe(Pinned with { PeerStatic = [.. Key.Reverse()] }, 99));
        Assert.True(lite.On);
        Assert.Equal(0, lite.KillEpoch);
        Assert.Contains(logged, l => l.Contains(LiteReceiver.NotPeer));
        var refused = JsonSerializer.Serialize(lite.HandleKill(Stranger, Epoch(99)));
        Assert.Contains("false", refused);
        Assert.Contains("false", JsonSerializer.Serialize(lite.HandleKill(Pinned with { PeerKind = "person" }, Epoch(99))));
        Assert.True(lite.On);
    }

    [Fact]
    public void A_lower_or_equal_epoch_does_nothing()
    {
        var folder = NewHost("a");
        var lite = Host(folder);
        lite.RaiseEpoch(10);
        TurnOn(folder);
        Assert.False(lite.Observe(Pinned, 10));
        Assert.False(lite.Observe(Pinned, 3));
        Assert.True(lite.On);
        Assert.Equal(10, lite.KillEpoch);
    }

    [Fact]
    public void Nothing_a_peer_sends_can_turn_the_mode_on()
    {
        var folder = NewHost("a");
        var lite = Host(folder);
        lite.Kill();
        lite.HandleKill(Pinned, Epoch(0));
        lite.HandleKill(Pinned, Epoch(-1));
        lite.Observe(Pinned, long.MaxValue);
        Assert.False(lite.On);
        // Only a person at the machine, with the setting, brings it back.
        TurnOn(folder);
        Assert.True(lite.On);
    }

    [Fact]
    public void An_epoch_far_ahead_of_the_clock_is_not_believed()
    {
        var lite = Host(NewHost("a"));
        Assert.False(lite.Observe(Pinned, long.MaxValue));
        Assert.True(lite.On);
        Assert.Equal(0, lite.KillEpoch);
    }

    [Fact]
    public async Task An_in_flight_send_resolves_as_unconfirmed_when_killed()
    {
        var lite = Host(NewHost("a"));
        var started = new TaskCompletionSource();
        var send = lite.GuardAsync("r1", async ct => { started.SetResult(); await Task.Delay(Timeout.Infinite, ct); return new LiteOutcome(LiteKind.Delivered, null, "r1"); }, default);
        await started.Task;
        lite.Kill();
        var outcome = await send.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(LiteKind.Unconfirmed, outcome.Kind);
        Assert.Equal(LiteKind.Off, (await lite.GuardAsync("r2", _ => throw new InvalidOperationException("must not send"), default)).Kind);
    }

    [Fact]
    public async Task A_caller_cancelling_is_not_reported_as_a_kill()
    {
        var lite = Host(NewHost("a"));
        using var cts = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lite.GuardAsync("r", async ct => { await Task.Delay(Timeout.Infinite, ct); return null!; }, cts.Token));
    }

    [Fact]
    public void The_epoch_survives_a_restart_and_only_rises()
    {
        var folder = NewHost("a");
        var first = Host(folder);
        first.RaiseEpoch(42);
        first.RaiseEpoch(7);
        Assert.Equal(42, Host(folder).KillEpoch);
        var again = Host(folder).Kill();
        Assert.True(again > 42);
    }

    [Fact]
    public void A_kill_on_one_host_reaches_another_present_host_with_no_pin()
    {
        var a = Host(NewHost("a"));
        var b = Host(NewHost("b"));
        var epoch = a.Kill();
        b.HandleKill(Pinned, Epoch(epoch));
        Assert.False(b.On);
        Assert.Equal(epoch, b.KillEpoch);
    }

    [Fact]
    public void A_failed_epoch_write_still_turns_the_mode_off()
    {
        var folder = NewHost("a");
        Directory.CreateDirectory(Path.Combine(folder, LiteKill.FileName));
        var lite = Host(folder);
        Assert.True(lite.Observe(Pinned, 5));
        Assert.False(lite.On);
        lite.Kill();
        Assert.False(lite.On);
    }

    [Fact]
    public void A_rejected_epoch_is_not_applied_and_does_not_silence_the_next_push()
    {
        var lite = Host(NewHost("a"));
        var far = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 10 * 86400;
        Assert.Equal(false, ((dynamic)lite.HandleKill(Pinned, Epoch(far))).applied);
        Assert.True(lite.On);
        Assert.Equal(true, ((dynamic)lite.HandleKill(Pinned, Epoch(5))).applied);
    }

    [Fact]
    public void HandleKill_ignores_a_peer_that_is_not_a_present_same_account_host()
    {
        var lite = Host(NewHost("a"));
        Assert.Equal(false, ((dynamic)lite.HandleKill(Pinned with { PeerKind = "phone" }, Epoch(5))).applied);
        Assert.Equal(false, ((dynamic)lite.HandleKill(Stranger, Epoch(5))).applied);
        Assert.True(lite.On);
    }

    [Fact]
    public void An_unreadable_epoch_file_stays_off_and_does_not_replay_a_lower_kill()
    {
        var folder = NewHost("a");
        var lite = Host(folder);
        lite.RaiseEpoch(50);
        TurnOn(folder);
        File.WriteAllText(Path.Combine(folder, LiteKill.FileName), "garbage");
        Assert.False(lite.On);
        Assert.False(lite.Observe(Pinned, 40));
        Assert.Equal(50, lite.KillEpoch);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("5")]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("{\"epoch\":0}")]
    [InlineData("{\"epoch\":-1}")]
    [InlineData("{\"epoch\":\"7\"}")]
    public void A_malformed_epoch_file_fails_closed_and_keeps_the_high_water_mark(string content)
    {
        var folder = NewHost("a");
        var lite = Host(folder);
        lite.RaiseEpoch(50);
        TurnOn(folder);
        File.WriteAllText(Path.Combine(folder, LiteKill.FileName), content);
        Assert.False(lite.On);
        Assert.Equal(50, lite.KillEpoch);
        Assert.False(lite.Observe(Pinned, 40));
        Assert.False(Host(folder).On);
    }

    [Fact]
    public void A_missing_epoch_file_after_a_kill_keeps_the_mark_and_stays_off()
    {
        var folder = NewHost("a");
        var lite = Host(folder);
        lite.RaiseEpoch(50);
        TurnOn(folder);
        File.Delete(Path.Combine(folder, LiteKill.FileName));
        Assert.False(lite.On);
        Assert.Equal(50, lite.KillEpoch);
        Assert.False(lite.Observe(Pinned, 40));
    }

    [Fact]
    public async Task A_kill_by_another_process_cancels_the_sends_in_flight()
    {
        var folder = NewHost("a");
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var host = new LiteKill(folder, time: time);
        var started = new TaskCompletionSource();
        var send = host.GuardAsync("r1", async ct => { started.SetResult(); await Task.Delay(Timeout.Infinite, ct); return new LiteOutcome(LiteKind.Delivered, null, "r1"); }, default);
        await started.Task;
        Host(folder).Kill();
        time.Advance(TimeSpan.FromSeconds(1));
        var outcome = await send.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(LiteKind.Unconfirmed, outcome.Kind);
    }

    [Fact]
    public async Task A_kill_is_watched_before_the_send_can_advance_the_clock()
    {
        var folder = NewHost("a");
        var time = new WatchClock(DateTimeOffset.UtcNow);
        var host = new LiteKill(folder, time: time);
        var outcome = await host.GuardAsync("r1", async ct =>
        {
            Assert.True(time.Armed, "The kill watcher must be armed on its clock before the send starts.");
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = ct.Register(() => cancelled.TrySetResult());
            Host(folder).Kill();
            time.Advance(TimeSpan.FromSeconds(1));
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(ct.IsCancellationRequested, "The first kill-watch tick must cancel the send without a queued watcher startup.");
            return await Task.FromCanceled<LiteOutcome>(ct);
        }, default);
        Assert.Equal(LiteKind.Unconfirmed, outcome.Kind);
    }

    [Fact]
    public void A_non_numeric_epoch_is_rejected()
    {
        var lite = Host(NewHost("a"));
        Assert.Throws<ArgumentException>(() => lite.HandleKill(Pinned, JsonDocument.Parse("{\"epoch\":\"x\"}").RootElement));
        Assert.True(lite.On);
    }

    [Fact]
    public async Task A_kill_by_another_process_does_not_block_turning_the_mode_on_again()
    {
        var folder = NewHost("a");
        var host = Host(folder);
        Host(folder).Kill();
        Assert.False(host.On);
        TurnOn(folder);
        Assert.True(host.On);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task The_watcher_of_a_finished_send_leaves_no_unobserved_exception()
    {
        var unobserved = new List<Exception>();
        // Host.Tests share one process, and a collection here finalizes other tests' abandoned tasks too:
        // keep only what the watcher itself leaked, which the lite kill's frames in its stack name.
        void Handler(object? s, UnobservedTaskExceptionEventArgs e)
        {
            var mine = e.Exception.Flatten().InnerExceptions.Any(x => x is OperationCanceledException or ObjectDisposedException
                && (x.StackTrace?.Contains(nameof(LiteKill), StringComparison.Ordinal) ?? false));
            if (mine) { lock (unobserved) { unobserved.Add(e.Exception); } }
        }
        TaskScheduler.UnobservedTaskException += Handler;
        try
        {
            var lite = Host(NewHost("a"));
            await lite.GuardAsync("r", _ => Task.FromResult(new LiteOutcome(LiteKind.Delivered, null, "r")), default);
            await Task.Delay(1500);
            GC.Collect(); GC.WaitForPendingFinalizers();
            Assert.Empty(unobserved);
        }
        finally { TaskScheduler.UnobservedTaskException -= Handler; }
    }

    [Fact]
    public async Task A_send_that_fails_on_its_own_is_not_reported_as_killed()
    {
        var lite = Host(NewHost("a"));
        await Assert.ThrowsAsync<OperationCanceledException>(() => lite.GuardAsync("r", _ => throw new OperationCanceledException(), CancellationToken.None));
    }

    [Fact]
    public async Task Agents_lite_kill_turns_this_machine_off_and_is_refused_inside_an_agent_session()
    {
        var folder = NewHost("a");
        Assert.Equal(4, await AgentCommands.RunAsync(["agents", "lite", "kill"], folder, () => true, TextWriter.Null, TextWriter.Null));
        Assert.True(Host(folder).On);
        var output = new StringWriter();
        Assert.Equal(0, await AgentCommands.RunAsync(["agents", "lite", "kill"], folder, () => false, output, TextWriter.Null));
        var killed = Host(folder);
        Assert.False(killed.On);
        Assert.Contains($"epoch {killed.KillEpoch}", output.ToString());
        Assert.True(killed.KillEpoch > 0);
    }

    [Fact]
    public void The_host_runs_the_kill_switch_on_both_sides_and_pushes_it()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        var program = File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "Program.cs"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(program, @"new AgentBridge\.Host\.Lite\.LiteKill\("));
        Assert.Contains("new AgentBridge.Host.Lite.LiteKill(identity.Folder, Log);", program);
        Assert.Contains("new AgentBridge.Host.Lite.FleetMode(liteKill, fleetFlags);", program);
        Assert.Contains("LiteReceiver(liteMode, liteDeliver, log: Log)", program);
        Assert.Contains("LiteKill = liteKill,", program);
        // The sender gets the kill switch and the fleet flags (liteMode, #6873) through the relay-messages seam (#5671), which is exactly ForHost while relayMessages is off.
        Assert.Contains("RelayMessageComposition.LiteSender(relayMessages, identity.Folder, liteMode, liteLink,", program);
        Assert.Contains("? AgentLiteSender.ForHost(folder, mode, link, credentials, staticPublic, outbox, files",
            File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "Lite", "RelayMessageComposition.cs")));
        // Kill and fleet flags pushes run on separate loops, so a slow flag peer never delays a kill (#6873).
        Assert.Contains("PushLoop.RunAsync(TimeSpan.FromSeconds(5), t => liteKill.PushAsync(relay, hub, t),", program);
        Assert.Contains("PushLoop.RunAsync(TimeSpan.FromSeconds(5), t => fleetFlags.PushAsync(relay, hub, t),", program);
        // The kill op is a host role's under trusted-peer enforcement, like agent.lite.send, and judged by the same channel rule.
        Assert.Contains("Lite.LiteReceiver.Op, Lite.LiteKill.Op,",File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "RemoteAuthorization.cs")));
        Assert.Contains("LiteKill.HandleKill(Lite.LiteChannel.Of(secure), data)", File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "SessionService.cs")));
        // G9: fleet.launch is a host role's op only (never a person's or service's), served from a SecureChannel by the same channel rule.
        var authorization = File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "RemoteAuthorization.cs"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(authorization, @"FleetRemoteLaunch\.Op"));
        // #7172: fleet.end from another host is a host role's op the same way, served from a SecureChannel only.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(authorization, @"FleetRemoteEnd\.Op"));
        Assert.Contains("FleetRemoteLaunch.Op, FleetRemoteEnd.Op,", authorization);
        // An agent's remote headless conversion is a host role's op the same way.
        Assert.Contains("FleetRemoteHeadless.Op];", authorization);
        var service = File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "SessionService.cs"));
        Assert.Contains("FleetRemoteLaunch.ReceiveAsync(Lite.LiteChannel.Of(secure), data, secure.Closed)", service);
        Assert.Contains("case FleetRemoteEnd.Op when FleetRemoteEnd is not null && channel is SecureChannel secure:", service);
    }

    [Fact]
    public void A_kill_the_setting_did_not_take_holds_across_a_restart()
    {
        var folder = NewHost("a");
        var config = Path.Combine(folder, HostSettings.FileName);
        var broken = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(config))!;
        broken["devBox"] = new System.Text.Json.Nodes.JsonObject { ["keepAwake"] = "yes" };
        File.WriteAllText(config, broken.ToJsonString());
        Assert.True(HostSettings.CurrentAgentMessaging(folder).RemoteEnabled);
        Host(folder).Kill();
        Assert.True(HostSettings.CurrentAgentMessaging(folder).RemoteEnabled);
        Assert.False(Host(folder).On);
        // Once the setting can be written, the next start writes it off and lets the record go.
        broken["devBox"] = new System.Text.Json.Nodes.JsonObject { ["keepAwake"] = false };
        File.WriteAllText(config, broken.ToJsonString());
        Assert.False(Host(folder).On);
        Assert.False(HostSettings.CurrentAgentMessaging(folder).RemoteEnabled);
        Assert.DoesNotContain("held", File.ReadAllText(Path.Combine(folder, LiteKill.FileName)));
        TurnOn(folder);
        Assert.True(Host(folder).On);
    }
}
