using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #5874 (docs/design/doorbell-mailbox-delivery.md, Q1): a person's session.reply is owner mail wherever the lane would
// leave it untyped; everything else keeps today's typed path.
public sealed partial class PersonReplyMailboxTests : IDisposable
{
    const string S = "0f8e2c1a-3b4d-4e5f-8a9b-1c2d3e4f5a6b";
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-person-mail-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 7, 20, 0, 0, TimeSpan.Zero));
    readonly FakeDoors doors = new();
    readonly Replier replier = new();
    readonly Sessions sessions;
    readonly DoorbellTarget target;
    readonly Dictionary<Guid, DeliveryQueueItem> blobs = [];
    readonly List<byte[]> appended = [];
    LaneComposition lane;
    DeliveryJournal? journal;
    MailboxDelivery? mailbox;
    string mode = MessageDeliverySettings.All;
    bool failAppend, failOpen, unavailable;
    long freeDisk = 2L << 30;
    string? readOnly, g5;
    Exception fault = new IOException("disk full");

    public PersonReplyMailboxTests()
    {
        var started = time.GetUtcNow().AddHours(-1);
        target = new(S, 42, started.UtcTicks);
        sessions = new(new SessionProcess(42, started));
        lane = Lane();
        doors.Advertise(target);
    }

    // A new lane is a host restart: it replays what earlier runs appended, over the same mail store, and no reader is proven yet.
    LaneComposition Lane()
    {
        var readers = new ProvenReaderGate(doors);
        var gate = new DeliveryGate(time);
        var history = appended.Select(b => JsonSerializer.Deserialize<DeliveryJournalRecord>(b, ProtocolJson.Options)!).ToArray();
        return new(() => new() { LaneDelivery = true }, () => true, gate, replier,
            new((_, _) => Task.FromResult<(bool?, bool?)>((true, true)), time), folder, _ => { }, time,
            () => failOpen ? throw new IOException("locked") : journal = new DeliveryJournal(new byte[32], b => { if (failAppend) { throw fault; } appended.Add(b); }, _ => { }, history, time: time),
            () => new DeliveryJournal(new byte[32], _ => { }, _ => { }),
            // The typed route's durable queue needs DPAPI; elsewhere the lane queues without it.
            recovery: OperatingSystem.IsWindows() ? _ => (() => true, () => false) : null)
        {
            // Main's factory answers null when the mailbox cannot open, and delivery then stays typed.
            OpenMailbox = (j, _) =>
            {
                if (unavailable) { return null; }
                var store = new MailboxStore(Path.Combine(folder, "mail"), j, i => blobs.TryAdd(i.Request, i) || blobs[i.Request] == i,
                    blobs.ContainsKey, id => blobs.Remove(id), () => freeDisk, _ => { }, time, null);
                return mailbox = new MailboxDelivery(() => mode, _ => AgentKind.Copilot, _ => false, readers, store,
                    new DoorbellRinger(store, j, new NoComposer(), time, _ => { }, gate), j, _ => 1, _ => null, _ => new HashSet<Guid>());
            },
        };
    }

    public void Dispose() { lane.Dispose(); if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }

    SessionService Service(Func<string?>? account = null, SessionDrivers? drivers = null) => new(sessions, new MachineInfo("host", "Fixture", "windows", "test"), replies: replier)
    { Drivers = drivers, PersonMailbox = new PersonReplyMailbox(lane, sessions, account ?? (() => "account"), new ReadOnlyGate(new G5(() => g5), readOnly), time) };

    static Task<object?> Reply(SessionService service, string peer, object data, ReplyIntent intent = ReplyIntent.Steer) =>
        service.HandleAsync(new Channel(peer), Ops.SessionReply, JsonSerializer.SerializeToElement(data), null, null, replyIntent: () => intent);

    MailboxEntry[] Mail() => journal?.Mailbox(S) ?? [];

    [Fact]
    public async Task A_persons_reply_to_a_proven_reader_is_owner_mail_and_a_repeat_is_never_typed()
    {
        var service = Service();
        var request = Guid.NewGuid().ToString("D");
        var first = Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = S, request, text = "please rebase" }));

        Assert.Equal((AnswerOutcome.Unconfirmed, (ReplyStage?)ReplyStage.Mailboxed), (first.Outcome, first.Stage));
        Assert.Equal("owner", Assert.Single(Mail()).Class);
        Assert.Equal("owner:phone", Mail()[0].Accepted.Header.From);
        // The same device asks again: answered from the mailbox. Another caller, or the route since turned typed: refused, never typed.
        Assert.Equal(first, await Reply(service, "phone", new { id = S, request, text = "please rebase" }));
        mode = MessageDeliverySettings.Off;
        Assert.Equal(first, await Reply(service, "phone", new { id = S, request, text = "please rebase" }));
        Assert.Equal(AnswerOutcome.Refused, Assert.IsType<ReplyResult>(await Reply(service, "app", new { id = S, request, text = "please rebase" })).Outcome);
        Assert.Equal(AnswerOutcome.Refused, Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = S, request, text = "x" }, ReplyIntent.Unknown)).Outcome);
        Assert.Empty(replier.Typed);
        Assert.Single(Mail());
    }

    // After a restart the lane is cold and this run has no routes: persisted mail still keeps its UUID off the typed path,
    // whether the mailbox has since been turned off or no reader is proven yet.
    [Theory, InlineData(false), InlineData(true)]
    public async Task A_reply_mailed_before_a_restart_is_never_typed_on_its_retry(bool mailboxOff)
    {
        var request = Guid.NewGuid().ToString("D");
        var first = Assert.IsType<ReplyResult>(await Reply(Service(), "phone", new { id = S, request, text = "please rebase" }));
        lane.Dispose();
        lane = Lane();
        if (mailboxOff) { mode = MessageDeliverySettings.Off; }
        var service = Service();

        Assert.Equal(first, await Reply(service, "phone", new { id = S, request, text = "please rebase" }));
        Assert.Equal(AnswerOutcome.Refused, Assert.IsType<ReplyResult>(await Reply(service, "app", new { id = S, request, text = "please rebase" })).Outcome);
        Assert.Empty(replier.Typed);
        Assert.Single(Mail());
    }

    // A restarted lane that cannot load its history cannot tell whether a UUID was mailed: no retry is typed, whatever its kind.
    [Fact]
    public async Task A_restarted_lane_that_cannot_load_its_history_types_no_retry()
    {
        var request = Guid.NewGuid().ToString("D");
        await Reply(Service(), "phone", new { id = S, request, text = "please rebase" });
        lane.Dispose();
        lane = Lane();
        failOpen = true;

        var retry = await Reply(Service(), "phone", new { id = S, request, text = "please rebase" }, ReplyIntent.Unknown);
        Assert.Equal(AnswerOutcome.Refused, Assert.IsType<ReplyResult>(retry).Outcome);
        Assert.Empty(replier.Typed);
    }

    // A write that may have landed, or a store that refuses its bytes, leaves the UUID on the mailbox route: its retry is refused, never typed.
    [Theory, InlineData(false), InlineData(true)]
    public async Task An_uncertain_mailbox_write_is_never_retried_as_typing(bool tooLarge)
    {
        var service = Service();
        var request = Guid.NewGuid().ToString("D");
        if (tooLarge) { fault = new InvalidDataException("Queued payload exceeds the message byte limit."); }
        failAppend = true;
        Assert.Equal(AnswerOutcome.Refused, Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = S, request, text = "hi" })).Outcome);
        failAppend = false;
        Assert.Equal(AnswerOutcome.Refused, Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = S, request, text = "hi" })).Outcome);
        // A day later another request prunes typed routes, but uncertainty still refuses every new route.
        time.Advance(TimeSpan.FromHours(25));
        mode = MessageDeliverySettings.Off;
        await Reply(service, "phone", new { id = S, request = Guid.NewGuid().ToString("D"), text = "other" });
        Assert.Equal(AnswerOutcome.Refused, Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = S, request, text = "hi" })).Outcome);
        Assert.Empty(replier.Typed);
    }

    [Theory]
    [InlineData("other-account", false)]
    [InlineData(null, false)]
    [InlineData("other-account", true)]
    public async Task A_mailbox_retry_requires_the_original_signed_in_account(string? current, bool restart)
    {
        string? signedIn = "account";
        var data = new { id = S, request = Guid.NewGuid().ToString("D"), text = "please rebase" };
        var service = Service(() => signedIn);
        await Reply(service, "phone", data);
        if (restart) { lane.Dispose(); lane = Lane(); service = Service(() => signedIn); }
        signedIn = current;

        Assert.Equal(AnswerOutcome.Refused, Assert.IsType<ReplyResult>(await Reply(service, "phone", data)).Outcome);
        Assert.Single(Mail());
        Assert.Empty(replier.Typed);
    }

    [Fact]
    public async Task A_shared_store_refusal_keeps_its_reason_only_for_the_matching_retry()
    {
        var service = Service();
        var request = Guid.NewGuid().ToString("D");
        freeDisk = 0;
        var first = Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = S, request, text = "hi" }));
        Assert.Equal((AnswerOutcome.Refused, "lowDisk"), (first.Outcome, first.Reason));
        freeDisk = 2L << 30;

        var retry = Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = S, request, text = "hi" }));
        Assert.Equal(AnswerOutcome.Refused, retry.Outcome);
        Assert.Equal("lowDisk", retry.Reason);
        Assert.DoesNotContain("lowDisk", Assert.IsType<ReplyResult>(await Reply(service, "app", new { id = S, request, text = "hi" })).Reason!);
        Assert.DoesNotContain("lowDisk", Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = S, request, text = "different" })).Reason!);
        Assert.Empty(Mail());
        Assert.Empty(replier.Typed);
    }

    // A retry answered from mail filed before a restart sent nothing new: an agent that drove the session since keeps it.
    [Fact]
    public async Task A_mailbox_retry_after_a_restart_does_not_take_the_session_back_from_an_agent()
    {
        var data = new { id = S, request = Guid.NewGuid().ToString("D"), text = "please rebase" };
        var first = Assert.IsType<ReplyResult>(await Reply(Service(), "phone", data));
        lane.Dispose();
        lane = Lane();
        var drivers = new SessionDrivers();
        drivers.For(S).ArmDriver(SessionDrivers.Agent, time.GetUtcNow(), "agent:other/x");

        Assert.Equal(first, await Reply(Service(drivers: drivers), "phone", data));
        Assert.Equal(DriverKind.Agent, drivers.Shown(S).Kind);
    }

    [Fact]
    public async Task A_repeat_with_other_words_is_refused_not_answered_from_the_first()
    {
        var service = Service();
        var request = Guid.NewGuid().ToString("D");
        await Reply(service, "phone", new { id = S, request, text = "please rebase" });

        Assert.Equal(AnswerOutcome.Refused, Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = S, request, text = "please merge" })).Outcome);
        Assert.Single(Mail());
        Assert.True(journal!.MailboxBody(Guid.Parse(request), "please rebase"));
        Assert.Empty(replier.Typed);
    }

    // Wired but undecidable (journal not opened, pump stopped, journal in doubt), or read-only (delivery.readOnly, G5): refused, nothing typed.
    [Theory]
    [InlineData("open")]
    [InlineData("stopped")]
    [InlineData("uncertain")]
    [InlineData("uncertain off")]
    [InlineData("stopped late")]
    [InlineData("stopped off")]
    [InlineData("read-only")]
    [InlineData("g5")]
    public async Task A_lane_that_cannot_choose_a_route_refuses_and_types_nothing(string why)
    {
        (readOnly, g5) = (why == "read-only" ? "read-only" : null, why == "g5" ? "agent-ha-bridge is running" : null);
        var service = Service();
        if (why == "open") { failOpen = true; }
        if (why == "stopped") { lane.ObservePump(() => false); }
        if (why is "stopped late" or "stopped off") { Assert.Equal(LaneStatus.Ready, lane.Resolve().Status); doors.Close(target); lane.ObservePump(() => false); }
        if (why.StartsWith("uncertain", StringComparison.Ordinal))
        {
            failAppend = true;
            await Reply(service, "phone", new { id = S, request = Guid.NewGuid().ToString("D"), text = "first" });
            failAppend = false;
        }
        if (why.EndsWith(" off", StringComparison.Ordinal)) { mode = MessageDeliverySettings.Off; }

        Assert.Equal(AnswerOutcome.Refused, Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = S, request = Guid.NewGuid().ToString("D"), text = "hi" })).Outcome);
        Assert.Empty(replier.Typed);
        Assert.Empty(Mail());
    }

    // Mail filed while the host may type is not announced while it is read-only (G5), and is again once it may type.
    [Fact]
    public async Task Mail_filed_before_the_host_turns_read_only_is_held_until_it_may_type_again()
    {
        await Reply(Service(), "phone", new { id = S, request = Guid.NewGuid().ToString("D"), text = "hi" });
        Assert.True(mailbox!.Authorized(S));
        g5 = "agent-ha-bridge is running";
        Assert.False(mailbox.Authorized(S));
        g5 = null;
        Assert.True(mailbox.Authorized(S));
    }

    // The reader's proof ends between the look and the offer: the lane queues the words to type, never reported as mail.
    [Fact]
    public async Task A_route_that_turns_typed_before_the_offer_is_not_reported_mailboxed()
    {
        var calls = 0;
        var service = Service(() => { if (++calls == 2) { doors.Close(target); } return "account"; });
        var result = Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = S, request = Guid.NewGuid().ToString("D"), text = "hi" }));

        Assert.Equal((AnswerOutcome.Unconfirmed, (ReplyStage?)null), (result.Outcome, result.Stage));
        Assert.Empty(Mail());
    }

    [Theory]
    [InlineData("agent")]
    [InlineData("off")]
    [InlineData("unproven")]
    [InlineData("attachments")]
    [InlineData("slash")]
    [InlineData("process")]
    [InlineData("unavailable")]
    public async Task Anything_the_lane_would_type_keeps_todays_typed_path_and_files_nothing(string why)
    {
        var intent = why == "agent" ? ReplyIntent.Unknown : ReplyIntent.Steer;
        if (why == "off") { mode = MessageDeliverySettings.Off; }
        if (why == "unproven") { doors.Close(target); }
        if (why == "process") { sessions.Process = null; }
        unavailable = why == "unavailable";
        var request = Guid.NewGuid().ToString("D");
        object data = why switch
        {
            "attachments" => new { id = S, request, text = "hi", attachments = new[] { new { id = Guid.NewGuid().ToString("D") } } },
            "slash" => new { id = S, request, text = "/clear" },
            _ => new { id = S, request, text = "hi" },
        };
        var service = Service();

        Assert.Equal(AnswerOutcome.Delivered, Assert.IsType<ReplyResult>(await Reply(service, "phone", data, intent)).Outcome);
        Assert.Single(replier.Typed);
        Assert.Empty(Mail());
        // A repeat of a typed request stays typed even once the mailbox would take it, while ReplyService may still remember it.
        (mode, sessions.Process) = (MessageDeliverySettings.All, new SessionProcess(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)));
        doors.Advertise(target);
        time.Advance(TimeSpan.FromMinutes(30));
        await Reply(service, "phone", data, intent);
        Assert.Equal(2, replier.Typed.Count);
        Assert.Empty(Mail());
    }

    sealed class G5(Func<string?> reason) : IAgentHaBridgeProbe { public string? Active() => reason(); }

    sealed class Replier : ISessionReplier
    {
        public readonly List<string> Typed = [];
        public bool Available => true;
        public Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer = null, CancellationToken cancellationToken = default, DeliveryWatch? watch = null)
        {
            if (peer is null) { throw new InvalidOperationException("the lane typed a person's reply"); }
            Typed.Add(request.Request);
            return Task.FromResult(new ReplyResult(AnswerOutcome.Delivered));
        }
    }

    sealed class Sessions(SessionProcess? process) : ISessionSource
    {
        public SessionProcess? Process = process;
        public long Revision => 0;
        public event EventHandler<SessionChange>? Changed { add { } remove { } }
        public IReadOnlyList<Session> Snapshot() => [];
        public Session? Get(string id) => id == S ? new() { Id = S, Agent = AgentKind.Copilot, Status = SessionStatus.Idle,
            StatusSince = DateTimeOffset.UnixEpoch, UpdatedAt = DateTimeOffset.UnixEpoch, ProcessId = 42, Activity = new() } : null;
        public SessionProcess? ProcessOf(string id) => id == S ? Process : null;
        public SessionList List(string? cursor = null) => throw new NotSupportedException();
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    sealed class FakeDoors : IInboxReaderAdverts
    {
        public event Action<InboxReaderAdvert>? Advertised;
        public event Action<DoorbellTarget>? Closed;
        public void Advertise(DoorbellTarget t) => Advertised?.Invoke(new(t, ProvenReaderGate.Capability, ["read"]));
        public void Close(DoorbellTarget t) => Closed?.Invoke(t);
    }

    sealed class NoComposer : IDoorbellComposer
    {
        public DoorbellKeys Type(string session, string text, Func<bool> paste, Func<bool> enter) => throw new InvalidOperationException("rang");
        public bool? SubmitOwnPrefix(string session, string text, Func<bool> enter) => false;
    }

    sealed class Channel(string peer) : IProtocolChannel
    {
        public string PeerId => peer;
        public string PeerName => peer;
        public string PeerKind => "app";
        public bool IsOpen => true;
        public Task Closed => Task.CompletedTask;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(1L);
    }
}
