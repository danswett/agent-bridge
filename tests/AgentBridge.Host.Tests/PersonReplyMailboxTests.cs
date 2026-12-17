using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;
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
    DeliveryGate gate = null!;
    LaneComposition lane;
    DeliveryJournal? journal;
    MailboxDelivery? mailbox;
    string mode = MessageDeliverySettings.All;
    bool failAppend, saved, failOpen, unavailable, laneOn = true;
    long freeDisk = 2L << 30;
    string? readOnly, g5, held;
    Action? onSave, onDisk, onJournalClock, onHeld;
    static readonly object Clear = new { body = "b", by = "d", mac = "m" };
    Exception fault = new IOException("disk full");
    public PersonReplyMailboxTests()
    {
        var started = time.GetUtcNow().AddHours(-1);
        target = new(S, 42, started.UtcTicks);
        sessions = new(new SessionProcess(42, started));
        lane = Lane();
        doors.Advertise(target);
    }
    LaneComposition Lane()
    {
        var readers = new ProvenReaderGate(doors);
        gate = new DeliveryGate(time);
        var history = appended.Select(b => JsonSerializer.Deserialize<DeliveryJournalRecord>(b, ProtocolJson.Options)!).ToArray();
        return new(() => new() { LaneDelivery = laneOn }, () => true, gate, replier,
            new((_, _) => Task.FromResult<(bool?, bool?)>((true, true)), time), folder, _ => { }, time,
            // saved: the record lands before the write throws, as a flush failure after the append would leave it.
            () => failOpen ? throw new IOException("locked") : journal = new DeliveryJournal(new byte[32], b => { if (!failAppend || saved) { appended.Add(b); } if (failAppend) { throw fault; } }, _ => { }, history, time: new JournalClock(time, () => onJournalClock?.Invoke())),
            () => new DeliveryJournal(new byte[32], _ => { }, _ => { }),
            // The typed route's durable queue needs DPAPI; elsewhere the lane queues without it.
            recovery: OperatingSystem.IsWindows() ? _ => (() => true, () => false) : null)
        {
            OpenMailbox = (j, _) =>
            {
                if (unavailable) { return null; }
                var store = new MailboxStore(Path.Combine(folder, "mail"), j, i => { var kept = blobs.TryAdd(i.Request, i) || blobs[i.Request] == i; onSave?.Invoke(); return kept; },
                    blobs.ContainsKey, id => blobs.Remove(id), () => { onDisk?.Invoke(); return freeDisk; }, _ => { }, time, null);
                return mailbox = new MailboxDelivery(() => mode, _ => AgentKind.Copilot, _ => false, readers, store,
                    new DoorbellRinger(store, j, new NoComposer(), time, _ => { }, gate), j, _ => 1, _ => null, _ => new HashSet<Guid>());
            },
        };
    }
    public void Dispose() { lane.Dispose(); if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    SessionService Service(Func<string?>? account = null, SessionDrivers? drivers = null) => new(sessions, new MachineInfo("host", "Fixture", "windows", "test"), replies: replier)
    { Drivers = drivers, PersonMailbox = new PersonReplyMailbox(lane, sessions, account ?? (() => "account"), new ReadOnlyGate(new G5(() => g5), readOnly), time, _ => { onHeld?.Invoke(); return held; }) };
    static Task<object?> Reply(SessionService service, string peer, object data, ReplyIntent intent = ReplyIntent.Steer, Func<ReplyIntent>? live = null, IProtocolChannel? channel = null) =>
        service.HandleAsync(channel ?? new Channel(peer), Ops.SessionReply, JsonSerializer.SerializeToElement(data), null, null, replyIntent: live ?? (() => intent));
    MailboxEntry[] Mail() => journal?.Mailbox(S) ?? [];
    [Fact]
    public async Task A_persons_reply_to_a_proven_reader_is_owner_mail_and_a_repeat_is_never_typed()
    {
        var (service, request) = (Service(), Guid.NewGuid().ToString("D"));
        var first = Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = S, request, text = "please rebase" }));
        Assert.Equal((AnswerOutcome.Unconfirmed, (ReplyStage?)ReplyStage.Mailboxed), (first.Outcome, first.Stage));
        Assert.Collection(Mail(), mail => Assert.Equal(("owner", "owner:phone"), (mail.Class, mail.Accepted.Header.From)));
        Assert.Equal(first, await Reply(service, "phone", new { id = S, request, text = "please rebase" }));
        Assert.Equal(AnswerOutcome.Refused, Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = S, request, text = "please rebase", attachments = new[] { new { id = Guid.NewGuid().ToString("D") } } })).Outcome);
        Assert.Equal(AnswerOutcome.Refused, Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = S, request, text = "please rebase", clear = Clear })).Outcome);
        mode = MessageDeliverySettings.Off;
        Assert.Equal(first, await Reply(service, "phone", new { id = S, request, text = "please rebase" }));
        Assert.Equal(AnswerOutcome.Refused, Assert.IsType<ReplyResult>(await Reply(service, "app", new { id = S, request, text = "please rebase" })).Outcome);
        Assert.Equal(AnswerOutcome.Refused, Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = S, request, text = "x" }, ReplyIntent.Unknown)).Outcome);
        Assert.Empty(replier.Typed); Assert.Single(Mail());
    }
    [Theory, InlineData(""), InlineData("mailbox"), InlineData("lane")]
    public async Task A_reply_mailed_before_a_restart_is_never_typed_on_its_retry(string off)
    {
        var request = Guid.NewGuid().ToString("D");
        var first = Assert.IsType<ReplyResult>(await Reply(Service(), "phone", new { id = S, request, text = "please rebase" }));
        lane.Dispose(); (lane, mode, laneOn) = (Lane(), off == "mailbox" ? MessageDeliverySettings.Off : mode, off != "lane");
        var service = Service();
        var retry = Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = S, request, text = "please rebase" }));
        if (off == "lane") { Assert.Equal(AnswerOutcome.Refused, retry.Outcome); } else { Assert.Equal(first, retry); }
        Assert.Equal(AnswerOutcome.Refused, Assert.IsType<ReplyResult>(await Reply(service, "app", new { id = S, request, text = "please rebase" })).Outcome);
        Assert.Empty(replier.Typed); Assert.Single(Mail());
    }
    [Fact]
    public async Task A_restarted_lane_that_cannot_load_its_history_types_no_retry()
    {
        var request = Guid.NewGuid().ToString("D");
        await Reply(Service(), "phone", new { id = S, request, text = "please rebase" });
        lane.Dispose(); (lane, failOpen) = (Lane(), true);
        var retry = await Reply(Service(), "phone", new { id = S, request, text = "please rebase" }, ReplyIntent.Unknown);
        Assert.Equal(AnswerOutcome.Refused, Assert.IsType<ReplyResult>(retry).Outcome);
        Assert.Empty(replier.Typed);
    }
    [Theory, InlineData(false, false), InlineData(true, false), InlineData(false, true)]
    public async Task An_uncertain_mailbox_write_stays_unconfirmed_until_a_restart_and_is_delivered_once(bool tooLarge, bool landed)
    {
        var (service, request) = (Service(), Guid.NewGuid().ToString("D"));
        if (tooLarge) { fault = new InvalidDataException("Queued payload exceeds the message byte limit."); }
        (failAppend, saved) = (true, landed);
        var first = Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = S, request, text = "hi" }));
        Assert.Equal(AnswerOutcome.Unconfirmed, first.Outcome);
        failAppend = false;
        Assert.Equal(first, await Reply(service, "phone", new { id = S, request, text = "hi" }));
        Assert.Equal(AnswerOutcome.Refused, Assert.IsType<ReplyResult>(await Reply(service, "app", new { id = S, request, text = "hi" })).Outcome);
        time.Advance(TimeSpan.FromHours(25));
        mode = MessageDeliverySettings.Off;
        await Reply(service, "phone", new { id = S, request = Guid.NewGuid().ToString("D"), text = "other" });
        Assert.Equal(first, await Reply(service, "phone", new { id = S, request, text = "hi" }));
        lane.Dispose(); (lane, mode) = (Lane(), MessageDeliverySettings.All);
        var after = Assert.IsType<ReplyResult>(await Reply(Service(), "phone", new { id = S, request, text = "hi" }));
        Assert.Equal((landed ? AnswerOutcome.Unconfirmed : AnswerOutcome.Delivered, landed ? 0 : 1), (after.Outcome, replier.Typed.Count));
        Assert.Equal(1, Mail().Count() + replier.Typed.Count);
    }
    [Theory, InlineData("other-account", false), InlineData(null, false), InlineData("other-account", true), InlineData("incarnation", false), InlineData("incarnation", true)]
    public async Task A_mailbox_retry_requires_the_original_account_and_incarnation(string? current, bool restart)
    {
        string? signedIn = "account";
        var data = new { id = S, request = Guid.NewGuid().ToString("D"), text = "please rebase" };
        var service = Service(() => signedIn);
        await Reply(service, "phone", data);
        if (restart) { lane.Dispose(); lane = Lane(); service = Service(() => signedIn); }
        if (current == "incarnation") { sessions.Process = new(42, time.GetUtcNow()); } else { signedIn = current; }
        Assert.Equal(AnswerOutcome.Refused, Assert.IsType<ReplyResult>(await Reply(service, "phone", data)).Outcome);
        Assert.Single(Mail()); Assert.Empty(replier.Typed);
    }
    [Theory, InlineData("account"), InlineData("target"), InlineData("incarnation")]
    public async Task An_uncertain_retry_keeps_the_original_account_target_and_incarnation(string changed)
    {
        var targetId = S; var signedIn = "account";
        var (service, request) = (Service(() => signedIn), Guid.NewGuid().ToString("D"));
        failAppend = true;
        Assert.Equal(AnswerOutcome.Unconfirmed, Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = targetId, request, text = "hi" })).Outcome);
        failAppend = false;
        if (changed == "account") { signedIn = "other"; }
        if (changed == "target") { targetId = "other-session"; }
        if (changed == "incarnation") { sessions.Process = new(42, time.GetUtcNow()); }
        Assert.Equal(AnswerOutcome.Refused, Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = targetId, request, text = "hi" })).Outcome);
        Assert.Empty(Mail()); Assert.Empty(replier.Typed);
    }
    [Fact]
    public async Task A_shared_store_refusal_keeps_its_reason_only_for_the_matching_retry()
    {
        var (service, request) = (Service(), Guid.NewGuid().ToString("D"));
        freeDisk = 0;
        var first = Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = S, request, text = "hi" }));
        Assert.Equal((AnswerOutcome.Refused, "lowDisk"), (first.Outcome, first.Reason));
        freeDisk = 2L << 30;
        var retry = Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = S, request, text = "hi" }));
        Assert.Equal(AnswerOutcome.Refused, retry.Outcome);
        Assert.Equal("lowDisk", retry.Reason);
        Assert.DoesNotContain("lowDisk", Assert.IsType<ReplyResult>(await Reply(service, "app", new { id = S, request, text = "hi" })).Reason!);
        Assert.DoesNotContain("lowDisk", Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = S, request, text = "different" })).Reason!);
        Assert.Empty(Mail()); Assert.Empty(replier.Typed);
    }
    [Theory, InlineData(false, "account"), InlineData(false, "process"), InlineData(false, "restart")]
    [InlineData(true, "account"), InlineData(true, "process"), InlineData(true, "restart")]
    public async Task Non_mail_receipts_require_the_original_account_and_incarnation(bool queued, string changed)
    {
        var signedIn = "account"; var service = Service(() => signedIn);
        var data = new { id = S, request = Guid.NewGuid().ToString("D"), text = "hi" };
        if (queued) { onDisk = () => mode = MessageDeliverySettings.Off; } else { freeDisk = 0; }
        await Reply(service, "phone", data);
        if (changed == "account") { signedIn = "other"; }
        if (changed == "process") { sessions.Process = new(42, time.GetUtcNow()); }
        if (changed == "restart") { lane.Dispose(); lane = Lane(); service = Service(() => signedIn); }
        var retry = Assert.IsType<ReplyResult>(await Reply(service, "phone", data));
        Assert.Equal(AnswerOutcome.Refused, retry.Outcome);
        Assert.DoesNotContain("lowDisk", retry.Reason!); Assert.Empty(Mail()); Assert.Empty(replier.Typed);
    }
    [Theory, InlineData(false), InlineData(true)]
    public async Task A_pin_revoked_during_receipt_lookup_discloses_no_outcome(bool uncertain)
    {
        var intent = ReplyIntent.Steer; var revoke = false;
        var service = Service(() => { if (revoke) { intent = ReplyIntent.Unknown; } return "account"; });
        var data = new { id = S, request = Guid.NewGuid().ToString("D"), text = "hi" };
        failAppend = uncertain;
        Assert.Equal(AnswerOutcome.Unconfirmed, Assert.IsType<ReplyResult>(await Reply(service, "phone", data, live: () => intent)).Outcome);
        revoke = true; failAppend = false;
        Assert.Equal(AnswerOutcome.Refused, Assert.IsType<ReplyResult>(await Reply(service, "phone", data, live: () => intent)).Outcome);
        Assert.Empty(replier.Typed);
    }
    [Fact]
    public async Task A_pin_revoked_during_the_launch_hold_read_cannot_file_mail()
    {
        var intent = ReplyIntent.Steer;
        onSave = () => onHeld = () => intent = ReplyIntent.Unknown;
        var result = await Reply(Service(), "phone", new { id = S, request = Guid.NewGuid().ToString("D"), text = "hi" }, live: () => intent);
        Assert.Equal(AnswerOutcome.Refused, Assert.IsType<ReplyResult>(result).Outcome);
        Assert.Empty(Mail()); Assert.Empty(blobs); Assert.Empty(replier.Typed);
    }
    [Fact]
    public async Task A_failed_second_choice_typed_append_never_claims_a_mailbox_write()
    {
        onDisk = () => mode = MessageDeliverySettings.Off; failAppend = true;
        var service = Service(); var data = new { id = S, request = Guid.NewGuid().ToString("D"), text = "hi" };
        var first = Assert.IsType<ReplyResult>(await Reply(service, "phone", data));
        Assert.Equal(AnswerOutcome.Refused, first.Outcome);
        Assert.Contains("not queued for typing", first.Reason!);
        failAppend = false;
        Assert.Equal(first, await Reply(service, "phone", data));
        Assert.Empty(Mail()); Assert.Empty(replier.Typed);
    }
    [Theory, InlineData("open"), InlineData("stopped"), InlineData("uncertain"), InlineData("uncertain off"), InlineData("stopped late")]
    [InlineData("stopped off"), InlineData("stopped attachments"), InlineData("read-only"), InlineData("g5"), InlineData("quiet")]
    public async Task A_lane_that_cannot_choose_a_route_refuses_and_types_nothing(string why)
    {
        (readOnly, g5) = (why == "read-only" ? "read-only" : null, why == "g5" ? "agent-ha-bridge is running" : null);
        var service = Service();
        using var quiet = why == "quiet" ? await gate.PrepareStopAsync(TimeSpan.FromSeconds(1)) : null;
        if (why == "quiet") { Assert.NotNull(quiet); }
        if (why == "open") { failOpen = true; } else if (why == "stopped") { lane.ObservePump(() => false); }
        if (why.StartsWith("stopped ", StringComparison.Ordinal)) { Assert.Equal(LaneStatus.Ready, lane.Resolve().Status); doors.Close(target); lane.ObservePump(() => false); }
        if (why.StartsWith("uncertain", StringComparison.Ordinal))
        { failAppend = true; await Reply(service, "phone", new { id = S, request = Guid.NewGuid().ToString("D"), text = "first" }); failAppend = false; }
        if (why.EndsWith(" off", StringComparison.Ordinal)) { mode = MessageDeliverySettings.Off; }
        object data = why.EndsWith("attachments", StringComparison.Ordinal)
            ? new { id = S, request = Guid.NewGuid().ToString("D"), text = "hi", attachments = new[] { new { id = Guid.NewGuid().ToString("D") } } }
            : new { id = S, request = Guid.NewGuid().ToString("D"), text = "hi" };
        Assert.Equal(AnswerOutcome.Refused, Assert.IsType<ReplyResult>(await Reply(service, "phone", data)).Outcome);
        Assert.Empty(replier.Typed); Assert.Empty(Mail());
    }
    [Theory, InlineData(false), InlineData(true)]
    public async Task Mail_filed_before_the_host_turns_read_only_is_held_until_it_may_type_again(bool early)
    {
        var channel = new Channel("phone"); var authorized = false;
        if (early) { lane.Offered += _ => { channel.Open = false; authorized = mailbox!.Authorized(S); }; }
        await Reply(Service(), "phone", new { id = S, request = Guid.NewGuid().ToString("D"), text = "hi" }, channel: channel);
        if (early) { Assert.True(authorized); }
        Assert.True(mailbox!.Authorized(S));
        g5 = "agent-ha-bridge is running"; Assert.False(mailbox.Authorized(S));
        g5 = null; Assert.True(mailbox.Authorized(S));
    }
    [Theory, InlineData("lookup"), InlineData("pin"), InlineData("question"), InlineData("hold"), InlineData("journal"), InlineData("throw"), InlineData("ending")]
    public async Task Admission_stays_current_until_filing_without_latching_journal_uncertainty(string changed)
    {
        var (intent, asks) = (ReplyIntent.Steer, 0);
        onSave = () =>
        {
            if (changed == "pin") { intent = ReplyIntent.Unknown; }
            if (changed == "question") { sessions.Asking = new() { Id = "q", Kind = QuestionKind.Form, Message = "which?", AskedAt = time.GetUtcNow() }; }
            if (changed == "hold") { held = "starting"; }
            if (changed == "ending") { sessions.Status = SessionStatus.Ending; }
            if (changed == "journal") { onJournalClock = () => { intent = ReplyIntent.Unknown; onJournalClock = null; }; }
        };
        var service = Service();
        var data = new { id = S, request = Guid.NewGuid().ToString("D"), text = "hi" };
        var result = await Reply(service, "phone", data,
            live: () => changed == "throw" && blobs.Count > 0 && asks++ == 0 ? throw new IOException("authority unavailable") : changed == "lookup" && asks++ > 0 ? ReplyIntent.Unknown : intent);
        Assert.Equal(AnswerOutcome.Refused, Assert.IsType<ReplyResult>(result).Outcome);
        Assert.Empty(Mail()); Assert.Empty(replier.Typed); Assert.Empty(blobs);
        Assert.False(journal!.Uncertain);
        Assert.Empty((System.Collections.IEnumerable)typeof(MailboxDelivery).GetField("authority",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(mailbox!)!);
        (intent, sessions.Asking, held, onSave) = (ReplyIntent.Steer, null, null, null);
        sessions.Status = SessionStatus.Idle;
        if (changed == "throw") { Assert.Equal(result, await Reply(service, "phone", data, live: () => intent)); }
        Assert.Equal(ReplyStage.Mailboxed, Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = S, request = Guid.NewGuid().ToString("D"), text = "again" }, live: () => intent)).Stage);
        intent = ReplyIntent.Unknown; held = "starting"; sessions.Asking = new() { Id = "q", Kind = QuestionKind.Form, Message = "which?", AskedAt = time.GetUtcNow() };
        Assert.True(mailbox!.Authorized(S));
    }
    [Theory, InlineData("agent"), InlineData("off"), InlineData("unproven"), InlineData("attachments"), InlineData("slash"), InlineData("process")]
    [InlineData("unavailable"), InlineData("clear"), InlineData("question"), InlineData("held"), InlineData("ending")]
    public async Task Anything_the_lane_would_type_keeps_todays_typed_path_and_files_nothing(string why)
    {
        var intent = why == "agent" ? ReplyIntent.Unknown : ReplyIntent.Steer;
        if (why == "off") { mode = MessageDeliverySettings.Off; } else if (why == "unproven") { doors.Close(target); }
        if (why == "process") { sessions.Process = null; }
        if (why == "ending") { sessions.Status = SessionStatus.Ending; }
        if (why == "question") { sessions.Asking = new() { Id = "q", Kind = QuestionKind.Form, Message = "which?", AskedAt = time.GetUtcNow() }; }
        (unavailable, held) = (why == "unavailable", why == "held" ? "the session is still starting" : null);
        var request = Guid.NewGuid().ToString("D");
        object data = why switch
        {
            "attachments" => new { id = S, request, text = "hi", attachments = new[] { new { id = Guid.NewGuid().ToString("D") } } },
            "slash" => new { id = S, request, text = "/clear" },
            "clear" => new { id = S, request, text = "hi", clear = Clear },
            _ => new { id = S, request, text = "hi" },
        };
        var service = Service();
        var refused = why is "question" or "held";
        Assert.Equal(refused ? AnswerOutcome.Refused : AnswerOutcome.Delivered, Assert.IsType<ReplyResult>(await Reply(service, "phone", data, intent)).Outcome);
        Assert.Equal(refused ? 0 : 1, replier.Typed.Count); Assert.Empty(Mail());
        (mode, sessions.Process) = (MessageDeliverySettings.All, new SessionProcess(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)));
        doors.Advertise(target);
        time.Advance(TimeSpan.FromMinutes(30));
        await Reply(service, "phone", data, intent);
        Assert.Equal(refused ? 0 : 2, replier.Typed.Count); Assert.Empty(Mail());
    }
    [Theory, InlineData("pin"), InlineData("restart"), InlineData("closed")]
    public async Task TypedDelivery_a_second_choice_typed_route_keeps_its_original_person_authority(string changed)
    {
        var (intent, channel) = (ReplyIntent.Steer, new Channel("phone"));
        onDisk = () => mode = MessageDeliverySettings.Off; // The probe chose mail; the scheduler chooses again.
        var result = Assert.IsType<ReplyResult>(await Reply(Service(), "phone", new { id = S, request = Guid.NewGuid().ToString("D"), text = "hi" }, live: () => intent, channel: channel));
        Assert.Equal((AnswerOutcome.Unconfirmed, (ReplyStage?)null), (result.Outcome, result.Stage));
        Assert.Empty(Mail());
        if (changed == "restart") { lane.Dispose(); lane = Lane(); }
        var scheduler = lane.Resolve().Scheduler!;
        await lane.Screens.RefreshAsync(S);
        if (changed == "pin") { intent = ReplyIntent.Unknown; } else if (changed == "closed") { channel.Open = false; intent = ReplyIntent.Unknown; }
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(S));
        Assert.Empty(replier.Typed);
        if (changed != "pin") { Assert.Empty(scheduler.PendingTargets()); return; }
        intent = ReplyIntent.Steer;
        Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync(S));
        Assert.Single(replier.Typed);
    }
    [Theory, InlineData("question"), InlineData("held")]
    public async Task A_typed_route_retry_keeps_todays_typed_path_during_a_question_or_launch_hold(string changed)
    {
        mode = MessageDeliverySettings.Off;
        var service = Service(); var data = new { id = S, request = Guid.NewGuid().ToString("D"), text = "hi" };
        var first = Assert.IsType<ReplyResult>(await Reply(service, "phone", data));
        Assert.Equal(AnswerOutcome.Delivered, first.Outcome);
        if (changed == "question") { sessions.Asking = new() { Id = "q", Kind = QuestionKind.Form, Message = "which?", AskedAt = time.GetUtcNow() }; }
        else { held = "the session is still starting"; }
        Assert.Equal(first, await Reply(service, "phone", data));
        Assert.Equal(2, replier.Typed.Count); Assert.Empty(Mail());
    }
    sealed class G5(Func<string?> reason) : IAgentHaBridgeProbe { public string? Active() => reason(); }
    sealed class Replier : ISessionReplier
    {
        public readonly List<string> Typed = []; public bool Available => true;
        public Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer = null, CancellationToken cancellationToken = default, DeliveryWatch? watch = null)
        {
            Typed.Add(peer is null ? request.HandoffText!() : request.Request);
            return Task.FromResult(new ReplyResult(AnswerOutcome.Delivered));
        }
    }
    sealed class Sessions(SessionProcess? process) : ISessionSource
    {
        public SessionProcess? Process = process; public Question? Asking; public SessionStatus Status = SessionStatus.Idle;
        public long Revision => 0; public IReadOnlyList<Session> Snapshot() => []; public event EventHandler<SessionChange>? Changed { add { } remove { } }
        public Session? Get(string id) => id == S ? new() { Id = S, Agent = AgentKind.Copilot, Status = Status,
            StatusSince = DateTimeOffset.UnixEpoch, UpdatedAt = DateTimeOffset.UnixEpoch, ProcessId = 42, Activity = new(), Question = Asking } : null;
        public SessionProcess? ProcessOf(string id) => id == S ? Process : null;
        public SessionList List(string? cursor = null) => throw new NotSupportedException(); public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask; public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    sealed class FakeDoors : IInboxReaderAdverts
    {
        public event Action<InboxReaderAdvert>? Advertised; public event Action<DoorbellTarget>? Closed; public void Close(DoorbellTarget t) => Closed?.Invoke(t);
        public void Advertise(DoorbellTarget t) => Advertised?.Invoke(new(t, ProvenReaderGate.Capability, ["read"]));
    }
    sealed class NoComposer : IDoorbellComposer
    {
        public DoorbellKeys Type(string session, string text, Func<bool> paste, Func<bool> enter) => throw new InvalidOperationException("rang");
        public bool? SubmitOwnPrefix(string session, string text, Func<bool> enter) => false;
    }
    sealed class Channel(string peer) : IProtocolChannel
    {
        public bool Open = true;
        public string PeerId => peer; public string PeerName => peer; public string PeerKind => "app"; public bool IsOpen => Open; public Task Closed => Task.CompletedTask;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(1L);
    }
    sealed class JournalClock(TimeProvider inner, Action read) : TimeProvider { public override DateTimeOffset GetUtcNow() { read(); return inner.GetUtcNow(); } }
}
